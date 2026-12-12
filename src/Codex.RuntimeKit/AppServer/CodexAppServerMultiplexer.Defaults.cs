using System.Text.Json;
using Codex.RuntimeKit.Configuration;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

/// <summary>One verified profile and source revision for an explicit defaults save.</summary>
public sealed record CodexManagedDefaultsView(Guid ProfileId, Guid? ThreadId, long AdmissionRevision, string SourceVersion,
    CodexProfileModelSettings Settings, IReadOnlyList<CodexNativeModel> Models);

public sealed partial class CodexAppServerMultiplexer
{
    private readonly Dictionary<string, DefaultsTicket> _defaultsTickets = new(StringComparer.Ordinal);

    public async Task<CodexManagedDefaultsView> ReadManagedDefaultsAsync(Guid profileId, Guid? threadId, long admissionRevision,
        CancellationToken cancellationToken = default)
        => await ReadManagedDefaultsAsync(profileId, threadId, admissionRevision, desktop: null, cancellationToken)
            .ConfigureAwait(false);

    private async Task<CodexManagedDefaultsView> ReadManagedDefaultsAsync(Guid profileId, Guid? threadId, long admissionRevision,
        DesktopDefaultsScope? desktop, CancellationToken cancellationToken)
    {
        using var admission = EnterShutdownAdmission();
        var entry = GetProfile(profileId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(35));
        await entry.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            CheckDefaultsScope(profileId, threadId, admissionRevision, desktop);
            var (revision, worker) = await OpenDefaultsProfileAsync(entry, lifetime.Token).ConfigureAwait(false);
            var models = await ReadDefaultsCatalogAsync(worker, lifetime.Token).ConfigureAwait(false);
            CheckDefaultsScope(profileId, threadId, admissionRevision, desktop);
            return new(profileId, threadId, admissionRevision, revision.SourceHash,
                CodexProfileConfiguration.ReadModelSettings(_store.ReadEffectiveConfiguration(revision)), models);
        }
        finally { entry.Gate.Release(); }
    }

    /// <summary>Applies the installed config/batchWrite shape to a separately verified connection scope.</summary>
    public async Task<JsonElement> WriteManagedDefaultsAsync(Guid profileId, Guid? threadId, long admissionRevision,
        JsonElement parameters, CancellationToken cancellationToken = default)
        => await WriteManagedDefaultsAsync(profileId, threadId, admissionRevision, parameters, desktop: null, cancellationToken)
            .ConfigureAwait(false);

    private async Task<JsonElement> WriteManagedDefaultsAsync(Guid profileId, Guid? threadId, long admissionRevision,
        JsonElement parameters, DesktopDefaultsScope? desktop, CancellationToken cancellationToken)
    {
        using var admission = EnterShutdownAdmission();
        var (sourceVersion, changes) = ParseDefaultsWrite(parameters);
        var entry = GetProfile(profileId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(35));
        await entry.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            CheckDefaultsScope(profileId, threadId, admissionRevision, desktop);
            var (revision, worker) = await OpenDefaultsProfileAsync(entry, lifetime.Token).ConfigureAwait(false);
            if (revision.SourceHash != sourceVersion)
                throw new CodexMultiplexerException("The profile defaults changed. Reload them before saving.");

            var settings = CodexProfileConfiguration.ReadModelSettings(_store.ReadEffectiveConfiguration(revision));
            var model = changes.GetValueOrDefault("model") ?? settings.Model;
            var effort = changes.GetValueOrDefault("model_reasoning_effort") ?? settings.ReasoningEffort;
            var models = await ReadDefaultsCatalogAsync(worker, lifetime.Token).ConfigureAwait(false);
            var found = model is null
                ? models.SingleOrDefault(candidate => candidate.IsDefault && !candidate.Hidden)
                : models.FirstOrDefault(candidate => candidate.Model == model && !candidate.Hidden);
            if (found is null || effort is not null && !found.Efforts.Any(option => option.Effort == effort))
                throw new CodexMultiplexerException("The selected model and reasoning effort are unavailable for this connection.");

            var files = entry.Files ?? throw new CodexMultiplexerException("The selected connection has no canonical settings.");
            string version;
            lock (_selection)
            {
                CheckDefaultsScope(profileId, threadId, admissionRevision, desktop);
                lifetime.Token.ThrowIfCancellationRequested();
                version = CodexProfileDefaults.Write(files, sourceVersion, changes);
            }
            entry.Watcher?.RequestRead();
            return JsonSerializer.SerializeToElement(new { status = "ok", version, filePath = files.ConfigurationPath });
        }
        finally { entry.Gate.Release(); }
    }

    internal async Task<(string Ticket, CodexManagedDefaultsView View)> OpenDesktopDefaultsAsync(Guid connection,
        long admissionRevision, Guid profileId, Guid? threadId, string? draftId, bool composer, CancellationToken cancellationToken)
    {
        DesktopDefaultsScope scope;
        lock (_selection)
        {
            if (composer && _desktopDraftId != draftId || !composer && (threadId is not null || draftId is not null))
                throw new CodexMultiplexerException("The profile view is no longer active.");
            scope = new(connection, composer ? _desktopViewRevision : null);
            CheckDefaultsScope(profileId, threadId, admissionRevision, scope);
        }

        var view = await ReadManagedDefaultsAsync(profileId, threadId, admissionRevision, scope, cancellationToken)
            .ConfigureAwait(false);
        lock (_selection)
        {
            CheckDefaultsScope(profileId, threadId, admissionRevision, scope);
            cancellationToken.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow;
            foreach (var key in _defaultsTickets.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray())
                _defaultsTickets.Remove(key);
            if (_defaultsTickets.Count >= 12) _defaultsTickets.Remove(_defaultsTickets.Keys.First());
            var ticket = Guid.NewGuid().ToString("N");
            _defaultsTickets.Add(ticket, new(scope, view, now.AddMinutes(2)));
            return (ticket, view);
        }
    }

    internal void DiscardDesktopDefaultsTicket(Guid connection, string ticket)
    {
        lock (_selection)
            if (_defaultsTickets.TryGetValue(ticket, out var issued) && issued.Scope.Connection == connection)
                _defaultsTickets.Remove(ticket);
    }

    private async Task<JsonElement> ApplyDesktopDefaultsAsync(Guid connection, JsonElement parameters, CancellationToken token)
    {
        DefaultsTicket saved;
        lock (_selection)
        {
            if (ReadString(parameters, "expectedVersion") is not { Length: 32 } ticket ||
                !_defaultsTickets.TryGetValue(ticket, out var issued) || issued.Expires <= DateTimeOffset.UtcNow ||
                issued.Scope.Connection != connection)
                throw new CodexMultiplexerException("Open the scoped profile defaults control to save these settings.");
            _defaultsTickets.Remove(ticket);
            saved = issued;
        }
        var request = PrepareParameters("config/batchWrite", parameters);
        request["expectedVersion"] = saved.View.SourceVersion;
        var view = saved.View;
        var result = await WriteManagedDefaultsAsync(view.ProfileId, view.ThreadId, view.AdmissionRevision,
            JsonSerializer.SerializeToElement(request), saved.Scope, token).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(new { result });
    }

    private async Task<(CodexProfileRevision Revision, Worker Worker)> OpenDefaultsProfileAsync(ProfileEntry entry,
        CancellationToken cancellationToken)
    {
        await entry.PrepareAsync(cancellationToken).ConfigureAwait(false);
        await entry.Revisions.ObserveAsync(cancellationToken).ConfigureAwait(false);
        if (entry.Revisions.Status is not
            { State: CodexProfileRevisionState.Current or CodexProfileRevisionState.Pending, Desired: { } revision })
            throw new CodexMultiplexerException("The profile configuration or authorization could not be verified.");
        return (revision, await GetWorkerAsync(entry, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IReadOnlyList<CodexNativeModel>> ReadDefaultsCatalogAsync(Worker worker, CancellationToken token)
    {
        if (worker.AuthorizationRejected)
            throw new CodexMultiplexerException("The selected connection requires reauthentication.");
        using var control = await CodexVerifiedNativeWorker.OpenControlAsync(worker.Native, token).ConfigureAwait(false);
        return await CodexNativeModelView.ReadAsync(control, worker.ProviderId, includeHidden: false, token,
            maximumPages: 8).ConfigureAwait(false);
    }

    private void CheckPresentationScope(Guid profileId, Guid? threadId, long admissionRevision, bool composer, bool allowDisabled = false)
    {
        lock (_selection)
        {
            VerifyMembershipRevision(admissionRevision);
            if (!allowDisabled) RequireEnabled(profileId);
            if (composer && _desktopThread != threadId)
                throw new CodexMultiplexerException("The active composer changed.");
            var owner = threadId is { } id ? FindThreadOwner(id)?.ProfileId : composer ? _desktopDraftProfile ?? _defaultProfile : _defaultProfile;
            if (owner != profileId)
                throw new CodexMultiplexerException("The selected chat or default no longer owns this profile view.");
        }
    }

    private void CheckDefaultsScope(Guid profileId, Guid? threadId, long admissionRevision, DesktopDefaultsScope? desktop)
    {
        lock (_selection)
        {
            if (desktop is { } scope && (!OwnsDesktopConnection(scope.Connection) ||
                scope.ComposerRevision is { } revision && revision != _desktopViewRevision))
                throw new CodexMultiplexerException("The profile view is no longer active.");
            CheckPresentationScope(profileId, threadId, admissionRevision, desktop?.ComposerRevision is not null);
        }
    }

    private readonly record struct DesktopDefaultsScope(Guid Connection, long? ComposerRevision);
    private sealed record DefaultsTicket(DesktopDefaultsScope Scope, CodexManagedDefaultsView View,
        DateTimeOffset Expires);

    private static (string Version, Dictionary<string, string> Changes) ParseDefaultsWrite(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            parameters.EnumerateObject().Any(field => field.Name is not ("edits" or "expectedVersion" or "filePath" or "reloadUserConfig")) ||
            parameters.EnumerateObject().Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != parameters.EnumerateObject().Count() ||
            Property(parameters, "filePath").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            Property(parameters, "reloadUserConfig").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False) ||
            ReadString(parameters, "expectedVersion") is not { Length: 64 } version || !version.All(char.IsAsciiHexDigit) ||
            Property(parameters, "edits") is not { ValueKind: JsonValueKind.Array } edits || edits.GetArrayLength() is < 1 or > 2)
            throw new CodexMultiplexerException("The save requires a verified profile revision and supported model defaults.");

        var changes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var edit in edits.EnumerateArray())
        {
            var key = ReadString(edit, "keyPath");
            var value = ReadString(edit, "value");
            if (edit.ValueKind != JsonValueKind.Object || edit.EnumerateObject().Count() != 3 ||
                key is not ("model" or "model_reasoning_effort") ||
                ReadString(edit, "mergeStrategy") is not ("upsert" or "replace") ||
                value is not { Length: > 0 and <= 160 } || string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) ||
                !changes.TryAdd(key, value))
                throw new CodexMultiplexerException("Only a model and its verified reasoning effort may be saved here.");
        }
        return (version, changes);
    }
}

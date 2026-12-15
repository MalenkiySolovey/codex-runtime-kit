using System.Text.Json;
using Codex.RuntimeKit.Configuration;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    private const string SandboxSetupStart = "windowsSandbox/setupStart";
    private const string SandboxSetupCompleted = "windowsSandbox/setupCompleted";
    private const string SandboxReadiness = "windowsSandbox/readiness";
    private SandboxSetup? _sandboxSetup;
    private CompletedSandboxSetup? _completedSandboxSetup;
    private SandboxModeReload? _sandboxModeNeedsReload;
    private bool SupportsDesktopSandboxSetup => _protocolVersion is "0.177.1" or "0.177.4";

    private sealed record SandboxSetup(DesktopClient Desktop, Worker Worker, string Mode, long AccountRevision);
    private sealed record CompletedSandboxSetup(SandboxSetup Setup, long CompletedAt);
    private sealed record SandboxModeReload(Guid DesktopConnection, Guid Profile, Guid Worker);

    private bool HasSandboxSetup(Worker? worker = null) => Volatile.Read(ref _sandboxSetup) is { } setup &&
        (worker is null || ReferenceEquals(worker, setup.Worker)) && !setup.Worker.Native.HasExited;

    private async Task<JsonElement> StartDesktopSandboxSetupAsync(JsonElement parameters, Guid? connection,
        CancellationToken cancellationToken)
    {
        if (!SupportsDesktopSandboxSetup || connection is not { } id ||
            Volatile.Read(ref _desktop) is not { IsClosing: false, Initialized: true } desktop || desktop.Id != id)
            throw new CodexMultiplexerException("Windows setup requires the supported Managed Desktop connection.");
        if (parameters.ValueKind != JsonValueKind.Object ||
            parameters.EnumerateObject().Any(field => field.Name is not ("mode" or "cwd")) ||
            ReadString(parameters, "mode") is not ("elevated" or "unelevated"))
            throw new CodexMultiplexerException("The Windows setup request is invalid.");
        var mode = ReadString(parameters, "mode")!;
        if (Property(parameters, "cwd").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (ReadString(parameters, "cwd") is not { Length: > 0 } cwd || !Path.IsPathFullyQualified(cwd) || !Directory.Exists(cwd))
                throw new CodexMultiplexerException("Windows setup requires an existing local working directory.");
            CodexProfileFiles.ValidateLocalPath(cwd);
        }

        // Just like windowsSandbox/readiness, use the startup connection's configuration,
        // never the active editor's transient draft choice. Sandbox resources live in the shared managed home.
        var view = GetDesktopView();
        var entry = GetProfile(view.DefaultProfile);
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<JsonElement> result;
        SandboxSetup setup;
        try
        {
            _workspace.ValidateCredentialStorage();
            RequireEnabled(entry.Id);
            await entry.PrepareAsync(cancellationToken).ConfigureAwait(false);
            var worker = await GetWorkerAsync(entry, cancellationToken).ConfigureAwait(false);
            if (GetDesktopView().AccountRevision != view.AccountRevision || desktop.IsClosing ||
                !ReferenceEquals(Volatile.Read(ref _desktop), desktop))
                throw new CodexMultiplexerException("The Desktop startup connection changed before Windows setup.");
            setup = new(desktop, worker, mode, view.AccountRevision);
            var previous = Volatile.Read(ref _sandboxSetup);
            if (previous is not null && !previous.Worker.Native.HasExited ||
                Interlocked.CompareExchange(ref _sandboxSetup, setup, previous) != previous)
                throw new CodexMultiplexerException("Windows setup is already in progress or has no confirmed result.");
            Volatile.Write(ref _completedSandboxSetup, null);
            // If the transport fails after admission, do not retry while the owning worker may still be provisioning.
            result = await worker.SendRequestAsync(SandboxSetupStart, PrepareParameters(SandboxSetupStart, parameters),
                null, CodexRpcScope.Workspace, null, cancellationToken).ConfigureAwait(false);
        }
        finally { entry.Gate.Release(); }

        var response = await AwaitResponseAsync(result, cancellationToken).ConfigureAwait(false);
        if (Property(response, "error").ValueKind == JsonValueKind.Object ||
            Property(Property(response, "result"), "started").ValueKind == JsonValueKind.False)
            Interlocked.CompareExchange(ref _sandboxSetup, null, setup);
        return response;
    }

    private void CompleteDesktopSandboxSetup(Worker worker, JsonElement parameters)
    {
        if (Volatile.Read(ref _sandboxSetup) is not { } setup || !ReferenceEquals(setup.Worker, worker) ||
            ReadString(parameters, "mode") != setup.Mode ||
            Property(parameters, "success").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            Property(parameters, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String) ||
            parameters.EnumerateObject().Any(field => field.Name is not ("mode" or "success" or "error")) ||
            Interlocked.CompareExchange(ref _sandboxSetup, null, setup) != setup) return;
        if (ReferenceEquals(Volatile.Read(ref _desktop), setup.Desktop))
        {
            if (Property(parameters, "success").ValueKind == JsonValueKind.True)
                Volatile.Write(ref _completedSandboxSetup, new(setup, TimeProvider.System.GetTimestamp()));
            setup.Desktop.Publish(JsonSerializer.SerializeToElement(new { method = SandboxSetupCompleted, @params = parameters }), null);
        }
        SignalIdleBoundary(worker.Revision.ProfileId);
    }

    private static bool TryReadSandboxSetupEdit(JsonElement parameters, out DesktopPreferenceEdit edit)
    {
        edit = default;
        if (parameters.ValueKind != JsonValueKind.Object ||
            parameters.EnumerateObject().Any(field => field.Name != "edits" &&
                (field.Name is not ("filePath" or "expectedVersion") || field.Value.ValueKind != JsonValueKind.Null)) ||
            Property(parameters, "edits") is not { ValueKind: JsonValueKind.Array } edits || edits.GetArrayLength() != 1)
            return false;
        var requested = edits[0];
        if (requested.ValueKind != JsonValueKind.Object || requested.EnumerateObject().Count() != 3 ||
            ReadString(requested, "keyPath") != "windows.sandbox" || ReadString(requested, "mergeStrategy") != "upsert" ||
            ReadString(requested, "value") is not ("elevated" or "unelevated")) return false;
        edit = new("windows.sandbox", "upsert", requested.GetProperty("value"));
        return true;
    }

    private async Task<JsonElement> WriteDesktopSandboxModeAsync(Guid connection, DesktopPreferenceEdit edit,
        CancellationToken cancellationToken)
    {
        var completion = Volatile.Read(ref _completedSandboxSetup);
        if (completion is null || completion.Setup.Desktop.Id != connection || !edit.Value.ValueEquals(completion.Setup.Mode))
            throw new CodexMultiplexerException("Run Windows setup successfully before saving its mode.");

        var setup = completion.Setup;
        var profile = setup.Worker.Revision.ProfileId;
        var entry = GetProfile(profile);
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var saved = await WriteDesktopPreferencesAsync(connection, [edit], cancellationToken, () =>
            {
                var view = GetDesktopView();
                if (view.DefaultProfile != profile || view.AccountRevision != setup.AccountRevision || HasSandboxSetup() ||
                    TimeProvider.System.GetElapsedTime(completion.CompletedAt) > TimeSpan.FromMinutes(5) ||
                    !ReferenceEquals(entry.Worker, setup.Worker) || !setup.Worker.IsConnected ||
                    Interlocked.CompareExchange(ref _completedSandboxSetup, null, completion) != completion)
                    throw new CodexMultiplexerException("The Windows setup result is no longer current. Run setup before retrying.");
            }).ConfigureAwait(false);
            Volatile.Write(ref _sandboxModeNeedsReload, new(connection, profile, setup.Worker.Id));
            return saved;
        }
        finally { entry.Gate.Release(); }
    }

    // Called under the profile gate. A Desktop WS reconnect does not reload the worker's startup config.
    private async Task RefreshSandboxReadinessWorkerAsync(ProfileEntry entry, Guid connection, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _sandboxModeNeedsReload) is not { } saved || saved.DesktopConnection == connection ||
            saved.Profile != entry.Id)
            return;

        if (entry.Worker is { } worker && worker.Id == saved.Worker)
        {
            if (!OwnsDesktopConnection(connection) || DefaultProfileId != entry.Id)
                throw new CodexMultiplexerException("The Desktop startup connection changed before checking Windows setup.");
            var result = await ApplyAsync(entry, worker.Revision, worker.Revision, cancellationToken).ConfigureAwait(false);
            if (result == CodexProfileRevisionState.Pending)
                throw new CodexMultiplexerException("Windows setup mode is saved, but the owning worker could not safely reload. Finish active work before retrying.");
            if (result != CodexProfileRevisionState.Current)
                throw new CodexMultiplexerException("Windows setup mode is saved, but the worker reload could not be verified.", true);
        }
        Interlocked.CompareExchange(ref _sandboxModeNeedsReload, null, saved);
    }
}

using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Usage;

namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    /// <summary>Reads the usage binding for the admitted API default of the current Desktop, without opening a worker.</summary>
    public CodexDesktopApiUsageBinding? ReadDefaultApiUsageBinding()
    {
        Guid connection;
        long generation;
        ProfileEntry entry;
        CodexProfileRevisionStatus status;
        Worker? worker;
        lock (_selection)
        {
            if (Volatile.Read(ref _desktop) is not { Initialized: true } desktop ||
                FindDefaultApiUsageTarget(desktop.Id, _membershipRevision, _defaultProfile) is not { } target ||
                target.RevisionStatus is not { State: CodexProfileRevisionState.Current or CodexProfileRevisionState.Pending } current ||
                current.Applied.CatalogPath is null || target.Profile.BindAuthorizationAsync is not null)
                return null;

            (connection, generation, entry, status, worker) = (desktop.Id, _membershipRevision, target, current,
                Volatile.Read(ref target.Worker));
        }

        var revision = status.Applied;
        if (worker is not null &&
            (!worker.IsConnected || worker.AuthorizationRejected || worker.Revision.RevisionId != revision.RevisionId))
            return null;

        lock (_selection)
        {
            if (FindDefaultApiUsageTarget(connection, generation, entry.Id) != entry || entry.RevisionStatus != status ||
                Volatile.Read(ref entry.Worker) != worker)
                return null;

            return new(new(connection, generation, entry.Id, revision.RevisionId),
                revision.CredentialReference, revision.CredentialRevision);
        }
    }

    /// <summary>Validates the selected API's local configuration for usage presentation without starting a process or watcher.</summary>
    public async Task RefreshDefaultApiUsageAsync(Guid connectionId, long admissionRevision, Guid profileId,
        CancellationToken cancellationToken = default)
    {
        ProfileEntry? entry;
        lock (_selection) entry = FindDefaultApiUsageTarget(connectionId, admissionRevision, profileId);
        if (entry is null || Volatile.Read(ref entry.Worker) is not null) return;

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        if (!await entry.Gate.WaitAsync(0, lifetime.Token).ConfigureAwait(false)) return;
        try
        {
            lock (_selection)
                if (FindDefaultApiUsageTarget(connectionId, admissionRevision, profileId) != entry) return;
            if (entry.Worker is not null || entry.WarmProcess is not null) return;

            if (entry.RevisionStatus is null)
                await entry.PrepareAsync(lifetime.Token).ConfigureAwait(false);
            else if (entry.Profile.BindAuthorizationAsync is null)
                await entry.Revisions.ObserveAsync(lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsManagedFailure(exception))
        {
            // The scope stays unavailable if its canonical configuration cannot be prepared.
        }
        finally { entry.Gate.Release(); }
    }

    private ProfileEntry? FindDefaultApiUsageTarget(Guid connectionId, long admissionRevision, Guid profileId) =>
        Volatile.Read(ref _disposed) == 0 && _membershipRevision == admissionRevision && _defaultProfile == profileId &&
        _enabledProfiles.Contains(profileId) && OwnsDesktopConnection(connectionId) &&
        _profiles.TryGetValue(profileId, out var entry) && entry.Files?.CatalogPath is not null ? entry : null;
}

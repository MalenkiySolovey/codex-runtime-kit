using System.Threading.Channels;
using Codex.RuntimeKit.Configuration;

namespace Codex.RuntimeKit.AppServer;

/// <summary>Secret-free membership metadata. Preparation is invoked only when this connection is used.</summary>
public sealed record CodexMultiplexerRegistration(Guid ProfileId, bool Enabled,
    Func<CancellationToken, Task<CodexMultiplexerProfile>> PrepareAsync)
{
    public CodexProfileFiles? Files { get; init; }
    internal CodexMultiplexerProfile? Prepared { get; init; }

    internal static CodexMultiplexerRegistration FromPrepared(CodexMultiplexerProfile profile) =>
        new(profile.ProfileId, true, _ => Task.FromResult(profile)) { Files = profile.Files, Prepared = profile };
}

public enum CodexMultiplexerAvailability
{
    Enabled,
    Disabled,
    Draining,
}

public sealed record CodexMultiplexerAdmission(long Revision, Guid? DefaultProfileId,
    IReadOnlyDictionary<Guid, CodexMultiplexerAvailability> Profiles);

public sealed partial class CodexAppServerMultiplexer
{
    private const int MaximumProfiles = 2048;
    private readonly SemaphoreSlim _membershipGate = new(1, 1);
    private readonly Channel<bool> _drainSignals = Channel.CreateBounded<bool>(1);
    private readonly Task _drainTask;
    private long _membershipRevision = 1;

    public CodexMultiplexerAdmission ReadAdmission()
    {
        lock (_selection)
        {
            return new(_membershipRevision, _defaultProfile == Guid.Empty ? null : _defaultProfile,
                _profiles.ToDictionary(pair => pair.Key, pair => _enabledProfiles.Contains(pair.Key)
                    ? CodexMultiplexerAvailability.Enabled
                    : Volatile.Read(ref pair.Value.Worker) is not null || pair.Value.WarmProcess is not null
                        ? CodexMultiplexerAvailability.Draining : CodexMultiplexerAvailability.Disabled));
        }
    }

    public void SetDefaultProfile(Guid profileId, long? expectedRevision, Action<Guid?>? persist)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var admission = EnterShutdownAdmission();
        lock (_selection)
        {
            VerifyMembershipRevision(expectedRevision);
            if (!_enabledProfiles.Contains(profileId))
                throw new CodexMultiplexerException("The selected default connection is unavailable.");
            persist?.Invoke(profileId);
            if (_defaultProfile == profileId) return;
            _defaultProfile = profileId;
            Interlocked.Increment(ref _accountViewRevision);
            _membershipRevision++;
        }
    }

    /// <summary>Atomically publishes the registry's latest eligibility snapshot without opening connections.</summary>
    public async Task<CodexMultiplexerAdmission> UpdateAdmissionAsync(long expectedRevision,
        IEnumerable<CodexMultiplexerRegistration> registrations, Action<Guid?>? persistDefault = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var admission = EnterShutdownAdmission();
        var index = IndexRegistrations(registrations);
        var enabled = index.Values.Where(entry => entry.Enabled).Select(entry => entry.ProfileId).ToHashSet();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        await _membershipGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        var locked = new List<ProfileEntry>();
        try
        {
            ProfileEntry[] changed;
            lock (_selection)
            {
                VerifyMembershipRevision(expectedRevision);
                var additions = index.Keys.Count(id => !_profiles.ContainsKey(id));
                if (_profiles.Count + additions > MaximumProfiles)
                    throw new CodexMultiplexerException("The managed connection registry is full.");
                if (additions == 0 && enabled.SetEquals(_enabledProfiles)) return ReadAdmission();
                changed = _profiles.Values.Where(entry => _enabledProfiles.Contains(entry.Id) != enabled.Contains(entry.Id))
                    .OrderBy(entry => entry.Id).ToArray();
            }

            // Same order as migration. A turn admitted before this snapshot keeps its worker and writer.
            foreach (var entry in changed)
            {
                await entry.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
                locked.Add(entry);
            }

            lock (_selection)
            {
                VerifyMembershipRevision(expectedRevision);
                lifetime.Token.ThrowIfCancellationRequested();
                var newEntries = index.Values.Where(candidate => !_profiles.ContainsKey(candidate.ProfileId))
                    .Select(candidate => new ProfileEntry(this, candidate)).ToArray();
                if (_defaultProfile != Guid.Empty && !enabled.Contains(_defaultProfile))
                {
                    persistDefault?.Invoke(null);
                    _defaultProfile = Guid.Empty;
                    Interlocked.Increment(ref _accountViewRevision);
                }
                foreach (var entry in newEntries) _profiles.TryAdd(entry.Id, entry);
                _enabledProfiles = enabled;
                _membershipRevision++;
                _drainSignals.Writer.TryWrite(true);
                return ReadAdmission();
            }
        }
        finally
        {
            foreach (var entry in locked) entry.Gate.Release();
            _membershipGate.Release();
        }
    }

    private static Dictionary<Guid, CodexMultiplexerRegistration> IndexRegistrations(
        IEnumerable<CodexMultiplexerRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        var result = new Dictionary<Guid, CodexMultiplexerRegistration>();
        foreach (var registration in registrations)
        {
            if (registration is null || registration.ProfileId == Guid.Empty || registration.PrepareAsync is null ||
                registration.Files is { } files && files.ProfileId != registration.ProfileId ||
                !result.TryAdd(registration.ProfileId, registration))
                throw new ArgumentException("Expected unique concrete connections and their local preparation callbacks.", nameof(registrations));
            if (result.Count > MaximumProfiles)
                throw new ArgumentException("Too many stored connections for one managed workspace.", nameof(registrations));
        }
        return result;
    }

    private void VerifyMembershipRevision(long? expectedRevision)
    {
        if (expectedRevision is { } revision && revision != _membershipRevision)
            throw new CodexMultiplexerException("The connection list changed. Reload selection and try again.");
    }

    private bool IsProfileEnabled(Guid profileId)
    {
        lock (_selection) return _enabledProfiles.Contains(profileId);
    }

    private void RequireEnabled(Guid profileId)
    {
        if (!IsProfileEnabled(profileId))
            throw new CodexMultiplexerException("Select an enabled connection before starting new work.");
    }

    private async Task ReserveWorkerSlotAsync(ProfileEntry entry, CancellationToken cancellationToken)
    {
        if (_capacity.Wait(0)) return;
        var view = GetDesktopView();
        var currentOwner = view.Thread is { } thread ? FindThreadOwner(thread)?.ProfileId : view.DraftProfile;
        var candidates = _profiles.Values.Where(candidate => candidate != entry && candidate.Id != view.DefaultProfile &&
                candidate.Id != currentOwner && Volatile.Read(ref candidate.Worker)?.CanRetire == true)
            .OrderBy(candidate => Interlocked.Read(ref candidate.LastUsed)).Take(3).ToArray();
        foreach (var candidate in candidates)
        {
            if (!candidate.Gate.Wait(0)) continue;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                if (candidate.Worker is not { } worker || !await VerifyIdleAsync(worker, timeout.Token, allowStoredGoals: true)
                    .ConfigureAwait(false)) continue;
                await RetireWorkerAsync(candidate, recordIdleRetirement: true).ConfigureAwait(false);
                candidate.Revisions.PermitRevalidationAfterOwnedExit();
                if (_capacity.Wait(0)) return;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                (IsManagedFailure(exception) || exception is OperationCanceledException))
            { }
            finally { candidate.Gate.Release(); }
        }
        throw new CodexMultiplexerException("The managed worker pool has no verified idle slot.");
    }

    private async Task DrainProfilesAsync()
    {
        var stop = _stop.Token;
        try
        {
            while (await _drainSignals.Reader.ReadAsync(stop).ConfigureAwait(false))
            {
                foreach (var entry in _profiles.Values.Where(entry =>
                    (Volatile.Read(ref entry.Worker) is not null || entry.WarmProcess is not null) && !IsProfileEnabled(entry.Id)))
                {
                    using var admission = TryEnterShutdownAdmission();
                    if (admission is null) break;
                    await entry.Gate.WaitAsync(stop).ConfigureAwait(false);
                    try
                    {
                        if (IsProfileEnabled(entry.Id)) continue;
                        var worker = entry.Worker;
                        var exited = worker is null || worker.Native.HasExited;
                        if (exited || await VerifyIdleAsync(worker!, stop, allowStoredGoals: true).ConfigureAwait(false))
                        {
                            await RetireWorkerAsync(entry, recordIdleRetirement: !exited).ConfigureAwait(false);
                            await ReleaseWarmProcessAsync(entry).ConfigureAwait(false);
                            entry.Revisions.PermitRevalidationAfterOwnedExit();
                        }
                    }
                    catch (Exception exception) when (IsManagedFailure(exception)) { }
                    finally { entry.Gate.Release(); }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}

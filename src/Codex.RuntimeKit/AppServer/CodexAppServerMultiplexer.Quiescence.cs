namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    private readonly object _shutdownAdmission = new();
    private int _admittedOperations;
    private bool _shutdownReserved;

    /// <summary>
    /// Reserves a verified idle boundary for graceful shutdown of the owned Desktop.
    /// The caller must hold the returned reservation until Desktop has exited or shutdown is abandoned.
    /// This neither terminates a process nor fences external clients of the same native workspace.
    /// </summary>
    public async Task<IDisposable> ReserveDesktopShutdownAsync(Guid connectionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_shutdownAdmission)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_shutdownReserved || _admittedOperations != 0 || HasSandboxSetup())
                throw new CodexMultiplexerException("The managed Desktop has a request in progress, or is already closing.");
            _shutdownReserved = true;
        }

        var reservation = new ShutdownAdmission(this, isReservation: true);
        try
        {
            var desktop = VerifyShutdownDesktop(connectionId);
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(desktop.Disconnected, cancellationToken);
            probe.CancelAfter(TimeSpan.FromSeconds(10));
            _bindings.RequireResolvedReplacementsForShutdown();

            foreach (var entry in _profiles.Values)
            {
                if (!await entry.Gate.WaitAsync(0, probe.Token).ConfigureAwait(false))
                    throw UnverifiedShutdown();
                try
                {
                    if (entry.WarmProcess is not null || entry.Worker is { } worker &&
                        !await VerifyIdleAsync(worker, probe.Token, allowStoredGoals: true).ConfigureAwait(false))
                        throw UnverifiedShutdown();
                }
                finally { entry.Gate.Release(); }
            }

            _bindings.RequireResolvedReplacementsForShutdown();
            probe.Token.ThrowIfCancellationRequested();
            VerifyShutdownDesktop(connectionId);
            return reservation;
        }
        catch
        {
            reservation.Dispose();
            throw;
        }
    }

    private DesktopClient VerifyShutdownDesktop(Guid connectionId)
    {
        if (connectionId == Guid.Empty || Volatile.Read(ref _desktop) is not { Initialized: true, IsClosing: false } desktop || desktop.Id != connectionId)
            throw new CodexMultiplexerException("The Desktop connection to close could not be verified.");
        return desktop;
    }

    private static CodexMultiplexerException UnverifiedShutdown() => new(
        "The managed Desktop still has work, pending approvals, or unverified worker state. Finish active turns and pause active Goals before retrying.");

    private IDisposable EnterShutdownAdmission() => TryEnterShutdownAdmission() ??
        throw new CodexMultiplexerException("The managed Desktop is closing. No new work was admitted.");

    private IDisposable? TryEnterShutdownAdmission()
    {
        lock (_shutdownAdmission)
        {
            if (_shutdownReserved || Volatile.Read(ref _disposed) != 0) return null;
            _admittedOperations++;
            return new ShutdownAdmission(this, isReservation: false);
        }
    }

    private void ReleaseShutdownAdmission(bool isReservation)
    {
        lock (_shutdownAdmission)
        {
            if (!isReservation)
            {
                _admittedOperations--;
                return;
            }
            _shutdownReserved = false;
        }
        // Refresh/retirement callbacks may have deferred while admission was closed.
        if (Volatile.Read(ref _disposed) != 0) return;
        foreach (var entry in _profiles.Values) entry.Watcher?.RequestRead();
        _drainSignals.Writer.TryWrite(true);
    }

    private sealed class ShutdownAdmission(CodexAppServerMultiplexer owner, bool isReservation) : IDisposable
    {
        private CodexAppServerMultiplexer? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseShutdownAdmission(isReservation);
    }
}

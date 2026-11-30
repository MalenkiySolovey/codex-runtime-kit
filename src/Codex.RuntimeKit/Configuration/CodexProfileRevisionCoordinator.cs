namespace Codex.RuntimeKit.Configuration;

public enum CodexProfileRevisionState
{
    Current,
    Pending,
    InvalidSource,
    BindingChanged,
    RuntimeUnverified,
    RequiresNewDesktopSession,
}

public sealed record CodexProfileRevisionStatus(
    CodexProfileRevision Applied,
    CodexProfileRevision? Desired,
    CodexProfileRevisionState State);

/// <summary>Serializes revision validation and admission for one managed worker.</summary>
public sealed class CodexProfileRevisionCoordinator
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<CodexProfileRevision> _prepare;
    private readonly Func<CodexProfileRevision, CodexProfileRevision, CancellationToken, Task<CodexProfileRevisionState>>? _apply;
    private CodexProfileRevisionStatus _status;
    private int _executions;

    public CodexProfileRevisionCoordinator(
        CodexProfileRevision initial,
        Func<CodexProfileRevision> prepare,
        Func<CodexProfileRevision, CodexProfileRevision, CancellationToken, Task<CodexProfileRevisionState>>? apply = null)
    {
        ArgumentNullException.ThrowIfNull(initial);
        _prepare = prepare ?? throw new ArgumentNullException(nameof(prepare));
        _apply = apply;
        _status = new(initial, initial, CodexProfileRevisionState.Current);
    }

    public CodexProfileRevisionStatus Status => Volatile.Read(ref _status);

    public event EventHandler? StatusChanged;

    internal void PermitRevalidationAfterOwnedExit()
    {
        var old = Status;
        if (old.State == CodexProfileRevisionState.RuntimeUnverified)
            Volatile.Write(ref _status, old with { State = CodexProfileRevisionState.Pending });
    }

    public async Task ObserveAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var before = Status;
        try
        {
            await ReconcileAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException &&
            Status.State == CodexProfileRevisionState.RuntimeUnverified)
        {
            // The watcher can observe further source changes while execution stays closed pending recovery.
        }
        finally
        {
            _gate.Release();
            NotifyIfChanged(before);
        }
    }

    /// <summary>
    /// Revalidates the source at the execution boundary. The owner releases the lease after native execution
    /// and all of its approvals and queued work are terminal.
    /// </summary>
    public async Task<CodexRevisionExecutionLease> AcquireExecutionAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var before = Status;
        try
        {
            await ReconcileAsync(cancellationToken).ConfigureAwait(false);
            var status = Status;
            if (status.State == CodexProfileRevisionState.BindingChanged)
            {
                throw new UnauthorizedAccessException("The bound Codex credential or connection has changed.");
            }

            if (status.State is CodexProfileRevisionState.Pending or CodexProfileRevisionState.RuntimeUnverified or
                CodexProfileRevisionState.RequiresNewDesktopSession)
            {
                throw new InvalidOperationException("The desired Codex revision has not been verified by the owned runtime.");
            }

            Interlocked.Increment(ref _executions);
            return new(status.Applied, () => Interlocked.Decrement(ref _executions));
        }
        finally
        {
            _gate.Release();
            NotifyIfChanged(before);
        }
    }

    private async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var applied = Status.Applied;
        if (Status.State == CodexProfileRevisionState.RuntimeUnverified) return;

        CodexProfileRevision candidate;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            candidate = _prepare();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Volatile.Write(ref _status, new(applied, null, CodexProfileRevisionState.BindingChanged));
            return;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.DecoderFallbackException)
        {
            Volatile.Write(ref _status, new(applied, null, CodexProfileRevisionState.InvalidSource));
            return;
        }

        if (candidate.ProfileId != applied.ProfileId || candidate.CredentialReference != applied.CredentialReference ||
            candidate.CredentialRevision != applied.CredentialRevision || candidate.RouteRevision != applied.RouteRevision ||
            candidate.RuntimeIdentity != applied.RuntimeIdentity)
        {
            Volatile.Write(ref _status, new(applied, candidate, CodexProfileRevisionState.BindingChanged));
            return;
        }

        if (candidate.RevisionId == applied.RevisionId)
        {
            Volatile.Write(ref _status, new(applied, candidate, CodexProfileRevisionState.Current));
            return;
        }

        Volatile.Write(ref _status, new(applied, candidate, CodexProfileRevisionState.Pending));
        if (_apply is null || Volatile.Read(ref _executions) != 0) return;

        try
        {
            var outcome = await _apply(applied, candidate, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _status, new(outcome == CodexProfileRevisionState.Current ? candidate : applied, candidate, outcome));
        }
        catch
        {
            // A failed or canceled native transaction may already have started. The owner must re-verify the
            // runtime before admitting additional requests.
            Volatile.Write(ref _status, new(applied, candidate, CodexProfileRevisionState.RuntimeUnverified));
            throw;
        }
    }

    private void NotifyIfChanged(CodexProfileRevisionStatus previous)
    {
        if (previous == Status) return;
        try { StatusChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception) { /* Host presentation cannot affect execution admission. */ }
    }
}

public sealed class CodexRevisionExecutionLease : IDisposable
{
    private Action? _release;

    internal CodexRevisionExecutionLease(CodexProfileRevision revision, Action release)
    {
        Revision = revision;
        _release = release;
    }

    public CodexProfileRevision Revision { get; }

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

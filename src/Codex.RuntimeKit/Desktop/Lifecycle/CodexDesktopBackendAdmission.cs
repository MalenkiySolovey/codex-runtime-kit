using System.Text.Json;
using Codex.RuntimeKit.AppServer;

namespace Codex.RuntimeKit.Desktop.Lifecycle;

/// <summary>Coordinates dispatch and idle replacement for one owned Desktop backend connection.</summary>
public sealed class CodexDesktopBackendAdmission
{
    private readonly SemaphoreSlim _dispatch = new(1, 1);
    private readonly object _requests = new();
    private readonly HashSet<(Guid Connection, string Id)> _desktopRequests = [];
    private readonly HashSet<(Guid Connection, string Id)> _nativeRequests = [];
    private bool _verified = true;

    /// <summary>Hold the returned lease until the frame has been forwarded to this backend.</summary>
    public async ValueTask<IDisposable> AcquireDispatchAsync(CancellationToken cancellationToken = default)
    {
        await _dispatch.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(_dispatch);
    }

    public void ObserveDesktopFrame(JsonElement frame) => ObserveDesktopFrame(frame, Guid.Empty);

    public void ObserveNativeFrame(JsonElement frame) => ObserveNativeFrame(frame, Guid.Empty);

    internal void ObserveDesktopFrame(JsonElement frame, Guid connection) => Observe(frame, connection, _desktopRequests, _nativeRequests);

    internal void ObserveNativeFrame(JsonElement frame, Guid connection) => Observe(frame, connection, _nativeRequests, _desktopRequests);

    /// <summary>
    /// Prevents further Desktop requests during the actual native idle readback and the caller's replacement.
    /// A null result means the existing backend must keep running.
    /// </summary>
    public async Task<IDisposable?> TryAcquireReplacementAsync(
        Func<CancellationToken, Task<CodexNativeWorkerReadiness>> readWorker,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readWorker);
        var lease = await AcquireDispatchAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!CanReplace() || await readWorker(cancellationToken).ConfigureAwait(false) != CodexNativeWorkerReadiness.Idle ||
                !CanReplace())
            {
                lease.Dispose();
                return null;
            }

            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>A failed or dropped transport cannot prove the outcome of outstanding work.</summary>
    public void MarkTransportUnverified()
    {
        lock (_requests) _verified = false;
    }

    internal void MarkTransportUnverifiedIfOutstanding(Guid connection)
    {
        lock (_requests)
        {
            if (_desktopRequests.Any(request => request.Connection == connection) ||
                _nativeRequests.Any(request => request.Connection == connection)) _verified = false;
        }
    }

    private bool CanReplace()
    {
        lock (_requests) return _verified && _desktopRequests.Count == 0 && _nativeRequests.Count == 0;
    }

    private void Observe(JsonElement frame, Guid connection,
        HashSet<(Guid Connection, string Id)> outbound, HashSet<(Guid Connection, string Id)> inbound)
    {
        lock (_requests)
        {
            if (frame.ValueKind != JsonValueKind.Object)
            {
                _verified = false;
                return;
            }

            if (!frame.TryGetProperty("id", out var id)) return;
            var key = id.ValueKind switch
            {
                JsonValueKind.String => "s:" + id.GetString(),
                JsonValueKind.Number when id.TryGetInt64(out var number) =>
                    "n:" + number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => null,
            };
            if (key is null)
            {
                _verified = false;
                return;
            }

            if (frame.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String)
            {
                if (!outbound.Add((connection, key))) _verified = false;
            }
            else if (frame.TryGetProperty("result", out _) || frame.TryGetProperty("error", out _))
            {
                if (!inbound.Remove((connection, key))) _verified = false;
            }
            else
            {
                _verified = false;
            }
        }
    }

    private sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        private SemaphoreSlim? _semaphore = semaphore;
        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }
}

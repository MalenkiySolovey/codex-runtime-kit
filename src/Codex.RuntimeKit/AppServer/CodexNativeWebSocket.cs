using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.DebugTransport;
using Codex.RuntimeKit.Lifecycle;
using Microsoft.Win32.SafeHandles;

namespace Codex.RuntimeKit.AppServer;

/// <summary>One caller-owned native worker and its capability-authenticated loopback transport.</summary>
internal sealed class CodexNativeWebSocket : ICodexMultiplexerProcess
{
    private readonly Process _process;
    private readonly DateTimeOffset _startedAt;
    private readonly string _executable;
    private readonly string _token;
    private readonly int _port;
    private readonly IAppServerProcessLifecycleObserver? _observer;
    private readonly WindowsCodexDesktopListenerOwnerResolver _identity = new();
    private SafeFileHandle? _job;
    private bool _exitConfirmed;

    private CodexNativeWebSocket(Process process, DateTimeOffset startedAt, string executable, string token, int port,
        IAppServerProcessLifecycleObserver? observer)
    {
        _process = process;
        _startedAt = startedAt;
        _executable = executable;
        _token = token;
        _port = port;
        _observer = observer;
    }

    private bool IsOwned => !_process.HasExited && CodexProcessLifecycle.TryGetStartTime(_process) == _startedAt &&
        CodexProfileRevisionStore.PathEquals(CodexProcessLifecycle.TryGetExecutablePath(_process), _executable);

    internal int ProcessId => _process.Id;
    internal DateTimeOffset StartedAt => _startedAt;
    internal bool HasExited => Volatile.Read(ref _exitConfirmed) || _process.HasExited;

    int ICodexMultiplexerProcess.ProcessId => ProcessId;
    DateTimeOffset ICodexMultiplexerProcess.StartedAt => StartedAt;
    string ICodexMultiplexerProcess.ExecutablePath => _executable;
    bool ICodexMultiplexerProcess.HasExited => HasExited;
    async Task<WebSocket> ICodexMultiplexerProcess.ConnectAsync(CancellationToken cancellationToken) =>
        await ConnectAsync(cancellationToken).ConfigureAwait(false);

    public static async Task<CodexNativeWebSocket> StartAsync(AppServerClientOptions options, CancellationToken cancellationToken)
    {
        CodexProfileFiles.ValidateLocalPath(options.ExecutablePath);
        CodexProfileFiles.ValidateLocalPath(options.CodexHome);
        var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var start = CodexAppServerClient.CreateStartInfo(options, $"ws://127.0.0.1:{port}");
        start.ArgumentList.Add("--ws-auth");
        start.ArgumentList.Add("capability-token");
        start.ArgumentList.Add("--ws-token-sha256");
        start.ArgumentList.Add(CodexProfileRevisionStore.Hash(Encoding.UTF8.GetBytes(token)));
        start.Environment.Remove("CODEX_SWITCHBOARD_API_KEY");
        start.Environment.Remove("OPENAI_BASE_URL");
        // The native client derives its origin from the new session, including during initialize.
        start.Environment.Remove("CODEX_INTERNAL_ORIGINATOR_OVERRIDE");
        start.Environment.Remove("CODEX_SQLITE_HOME");
        if (options.SqliteHome is { } sqliteHome) start.Environment["CODEX_SQLITE_HOME"] = sqliteHome;

        CodexNativeWebSocket? owned = null;
        try
        {
            using (options.ProcessLifecycleObserver is { } observer
                ? await observer.AcquireStartLeaseAsync(cancellationToken).ConfigureAwait(false)
                : null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var process = Process.Start(start) ?? throw new IOException("Windows did not start the Codex App Server.");
                try
                {
                    if (CodexProcessLifecycle.TryGetStartTime(process) is not { } startedAt ||
                        !CodexProfileRevisionStore.PathEquals(CodexProcessLifecycle.TryGetExecutablePath(process), options.ExecutablePath))
                    {
                        throw new IOException("The started Codex worker identity could not be verified.");
                    }

                    owned = new(process, startedAt, options.ExecutablePath, token, port, options.ProcessLifecycleObserver);
                    owned._job = CodexNativeWorkerJob.Attach(process);
                    options.ProcessLifecycleObserver?.RegisterStartedProcess(process);
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                }
                finally
                {
                    if (owned is null) process.Dispose();
                }
            }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(options.ProcessStartTimeout);
            try
            {
                await WaitForOwnedListenerAsync(owned._process.Id,
                    () => owned._process.HasExited ? owned._process.ExitCode : null,
                    () => owned.IsOwned,
                    () => owned._identity.GetLoopbackListenerOwnerProcessId(port), wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && wait.IsCancellationRequested)
            {
                throw new TimeoutException("The owned Codex App Server did not open its loopback listener in time.", exception);
            }

            return owned;
        }
        catch
        {
            if (owned is not null) await owned.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task WaitForOwnedListenerAsync(int workerProcessId, Func<int?> readExitCode,
        Func<bool> verifyWorkerIdentity, Func<int?> readListenerOwner, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            VerifyWorker();
            var listener = readListenerOwner();
            if (listener == workerProcessId)
            {
                VerifyWorker();
                return;
            }
            if (listener is not null)
                throw new IOException("The loopback App Server port is owned by another process.");
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }

        void VerifyWorker()
        {
            if (verifyWorkerIdentity()) return;
            if (readExitCode() is { } code)
                throw new IOException($"The owned Codex App Server exited before listener verification (exit code {code}).");
            throw new IOException("The started Codex App Server identity could not be reverified.");
        }
    }

    public async Task<ClientWebSocket> ConnectAsync(CancellationToken cancellationToken)
    {
        VerifyListener();
        var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + _token);
        try
        {
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{_port}"), cancellationToken).ConfigureAwait(false);
            VerifyListener();
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private void VerifyListener()
    {
        if (!IsOwned || _identity.GetLoopbackListenerOwnerProcessId(_port) != _process.Id)
            throw new IOException("The owned Codex worker listener could not be verified.");
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _exitConfirmed)) return;
        if (!_process.HasExited)
        {
            if (!IsOwned)
                throw new IOException("Could not verify the App Server being stopped.");
            _process.StandardInput.Close();
            try
            {
                // There is no shutdown RPC for the standalone WebSocket listener.
                _process.Kill(entireProcessTree: false);
            }
            catch (InvalidOperationException) when (_process.HasExited) { }
        }

        // This job belongs solely to the worker. Close it before checking exit so helper
        // processes cannot hold inherited output pipes open after the worker has terminated.
        Interlocked.Exchange(ref _job, null)?.Dispose();
        var deadline = Stopwatch.StartNew();
        while (!_process.HasExited && deadline.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
        if (!_process.HasExited) throw new IOException("Could not confirm that the owned Codex worker exited.");

        try { _observer?.UnregisterExitedProcess(_process.Id); }
        finally
        {
            Volatile.Write(ref _exitConfirmed, true);
            _process.Dispose();
        }
    }
}

internal interface ICodexMultiplexerProcess : IAsyncDisposable
{
    int ProcessId { get; }
    DateTimeOffset StartedAt { get; }
    string ExecutablePath { get; }
    bool HasExited { get; }
    Task<WebSocket> ConnectAsync(CancellationToken cancellationToken);
}

internal sealed class CodexNativeWebSocketRequests(WebSocket socket, bool leaveOpen = false) : ICodexAppServerRequests, IDisposable
{
    private int _requestId;
    internal JsonElement Handshake { get; private set; }
    internal Action<JsonElement>? ProjectNotification { get; set; }
    internal Action<JsonElement>? WorkspaceRoutingReadyNotification { get; set; }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(JsonSerializer.SerializeToElement(new
        {
            clientInfo = new { name = "codex_runtime_kit_control", version = "1.0.0" },
            capabilities = new { experimentalApi = true },
        }), cancellationToken).ConfigureAwait(false);
    }

    internal async Task<JsonElement> InitializeAsync(JsonElement parameters, CancellationToken cancellationToken, bool sendInitialized = true)
    {
        var result = await RequestAsync("initialize", parameters, cancellationToken: cancellationToken).ConfigureAwait(false);
        Handshake = result;
        if (sendInitialized)
            await socket.SendAsync("{\"method\":\"initialized\"}"u8.ToArray(), WebSocketMessageType.Text, true,
                cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<JsonElement> RequestAsync(string method, object? parameters = null, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        var id = checked(++_requestId);
        var message = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters });
        await socket.SendAsync(message, WebSocketMessageType.Text, true, deadline.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        while (await CodexNativeSocketMessage.ReadAsync(socket, buffer, deadline.Token).ConfigureAwait(false) is { } payload)
        {
            using var response = JsonDocument.Parse(payload);
            var data = response.RootElement;
            if (data.TryGetProperty("method", out var refresh) && refresh.ValueEquals(CodexNativeChatGptAccount.RefreshMethod) &&
                data.TryGetProperty("id", out var refreshId))
            {
                await socket.SendAsync(CodexNativeChatGptAccount.RejectRefresh(refreshId), WebSocketMessageType.Text, true,
                    deadline.Token).ConfigureAwait(false);
                throw new UnauthorizedAccessException(CodexNativeChatGptAccount.RejectedMessage);
            }

            if (data.TryGetProperty("method", out var notification))
            {
                if (!data.TryGetProperty("id", out _) && notification.ValueKind == JsonValueKind.String)
                {
                    if (notification.GetString() is "project/changed" or "thread/project/updated")
                        ProjectNotification?.Invoke(data);
                    else if (notification.ValueEquals("account/updated") && WorkspaceRoutingReadyNotification is { } observe &&
                        CodexMultiplexerProtocol.ReadString(CodexMultiplexerProtocol.Property(data, "params"), "reason") == "workspaceRoutingReady")
                        observe(data);
                }
                continue;
            }
            if (!data.TryGetProperty("id", out var responseId) || responseId.ValueKind != JsonValueKind.Number ||
                !responseId.TryGetInt32(out var number) || number != id)
                continue;
            if (data.TryGetProperty("result", out var result)) return result.Clone();
            if (method is "project/import" or "project/create" &&
                CodexMultiplexerProtocol.ReadString(CodexMultiplexerProtocol.Property(data, "error"), "message")
                    ?.StartsWith("idempotency key refers to deleted project:", StringComparison.Ordinal) == true)
                throw new CodexAppServerRpcException("idempotency key refers to deleted project: unavailable", -32602, null);
            if (method == "thread/goal/get" &&
                CodexMultiplexerProtocol.ReadString(CodexMultiplexerProtocol.Property(data, "error"), "message") == "goals feature is disabled")
                throw new CodexAppServerRpcException("goals feature is disabled", null, null);
            if (method == "thread/fork" && CodexMultiplexerProtocol.Property(CodexMultiplexerProtocol.Property(data, "error"), "code") is
                { ValueKind: JsonValueKind.Number } forkError && forkError.TryGetInt32(out var code))
                throw new CodexAppServerRpcException("The native App Server rejected the continuation.", code, null);
            throw new IOException("The native worker could not confirm the requested operation.");
        }

        throw new EndOfStreamException("The owned App Server closed its control connection.");
    }

    public void Dispose()
    {
        if (!leaveOpen) socket.Dispose();
    }
}

internal static class CodexNativeSocketMessage
{
    public static async Task<ReadOnlyMemory<byte>?> ReadAsync(WebSocket source, MemoryStream body, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        body.SetLength(0);
        ValueWebSocketReceiveResult fragment;
        do
        {
            fragment = await source.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (fragment.MessageType == WebSocketMessageType.Close) return null;
            if (fragment.MessageType != WebSocketMessageType.Text || body.Length + fragment.Count > 32 * 1024 * 1024)
                throw new IOException("Unexpected native App Server frame.");
            body.Write(buffer, 0, fragment.Count);
        }
        while (!fragment.EndOfMessage);

        return body.GetBuffer().AsMemory(0, checked((int)body.Length));
    }
}

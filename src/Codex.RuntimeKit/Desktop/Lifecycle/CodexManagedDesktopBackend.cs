using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.DebugTransport;
using Codex.RuntimeKit.Desktop.Discovery;
using Codex.RuntimeKit.Lifecycle;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Codex.RuntimeKit.Desktop.Lifecycle;

/// <summary>Hosts a managed Desktop's single bound App Server against the common native workspace.</summary>
public sealed class CodexManagedDesktopBackend : IAsyncDisposable
{
    private readonly CodexDesktopInstallation _installation;
    private readonly CodexManagedWorkspace _workspace;
    private readonly CodexThreadBindings _bindings;
    private readonly CodexProfileRevisionStore _store;
    private readonly string _project;
    private readonly string _workerDirectory;
    private readonly IAppServerProcessLifecycleObserver? _observer;
    private readonly Func<CodexProfileRevision, ICodexAppServerRequests, CancellationToken, Task>? _bindAuthorization;
    private readonly string _path = "/" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly WindowsCodexDesktopListenerOwnerResolver _identity = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly WebApplication _server;
    private Worker? _worker;
    private Process? _desktop;
    private DateTimeOffset? _desktopStarted;
    private readonly HashSet<Connection> _connections = [];
    private int _disposed;
    private int _authorizationRejected;

    private CodexManagedDesktopBackend(CodexDesktopInstallation installation, CodexManagedWorkspace workspace,
        CodexProfileRevisionStore store, string project, string workerDirectory, IAppServerProcessLifecycleObserver? observer,
        Func<CodexProfileRevision, ICodexAppServerRequests, CancellationToken, Task>? bindAuthorization)
    {
        _installation = installation;
        _workspace = workspace;
        _bindings = new(workspace);
        _store = store;
        _project = project;
        _workerDirectory = workerDirectory;
        _observer = observer;
        _bindAuthorization = bindAuthorization;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        _server = builder.Build();
        _server.UseWebSockets();
        _server.Run(AcceptAsync);
    }

    public static bool Supports(CodexDesktopInstallation? installation) =>
        OperatingSystem.IsWindows() && installation?.Version == new Version(26, 1120, 6357, 0);

    public Uri DesktopEndpoint =>
        new UriBuilder(_server.Urls.Single()) { Scheme = "ws", Path = _path }.Uri;

    public CodexProfileRevisionCoordinator? Revisions { get; set; }
    public bool IsBoundAuthorizationRejected => Volatile.Read(ref _authorizationRejected) != 0;

    public event EventHandler? NativeIdleBoundary;

    public Task WaitForDesktopAsync(CancellationToken cancellationToken = default) =>
        (Volatile.Read(ref _worker)?.DesktopReady.Task ?? Task.FromException(
            new InvalidOperationException("There is no verified App Server for this Desktop."))).WaitAsync(cancellationToken);

    public static Task<CodexManagedDesktopBackend> StartAsync(CodexDesktopInstallation installation,
        CodexManagedWorkspace workspace, CodexProfileRevisionStore store, CodexProfileRevision initial,
        string project, string workerDirectory, IAppServerProcessLifecycleObserver? observer = null,
        CancellationToken cancellationToken = default) =>
        StartCoreAsync(installation, workspace, store, initial, project, workerDirectory, observer, null, cancellationToken);

    public static Task<CodexManagedDesktopBackend> StartOfficialAsync(CodexDesktopInstallation installation,
        CodexManagedWorkspace workspace, CodexProfileRevisionStore store, CodexProfileRevision initial,
        string project, string workerDirectory,
        Func<CodexProfileRevision, ICodexAppServerRequests, CancellationToken, Task> bindAuthorization,
        IAppServerProcessLifecycleObserver? observer = null, CancellationToken cancellationToken = default) =>
        StartCoreAsync(installation, workspace, store, initial, project, workerDirectory, observer,
            bindAuthorization ?? throw new ArgumentNullException(nameof(bindAuthorization)), cancellationToken);

    private static async Task<CodexManagedDesktopBackend> StartCoreAsync(CodexDesktopInstallation installation,
        CodexManagedWorkspace workspace, CodexProfileRevisionStore store, CodexProfileRevision initial,
        string project, string workerDirectory, IAppServerProcessLifecycleObserver? observer,
        Func<CodexProfileRevision, ICodexAppServerRequests, CancellationToken, Task>? bindAuthorization,
        CancellationToken cancellationToken)
    {
        if (!Supports(installation)) throw new NotSupportedException("This Desktop App Server contract has not been qualified.");
        if ((initial.CatalogPath is null) != (bindAuthorization is not null))
            throw new InvalidDataException("The native authorization does not match the selected profile kind.");
        var backend = new CodexManagedDesktopBackend(installation, workspace, store, project, workerDirectory, observer, bindAuthorization);
        try
        {
            backend._worker = await backend.StartWorkerAsync(initial, cancellationToken).ConfigureAwait(false);
            await backend._server.StartAsync(cancellationToken).ConfigureAwait(false);
            return backend;
        }
        catch
        {
            await backend.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public void BindDesktop(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (_desktop is not null || CodexProcessLifecycle.TryGetStartTime(process) is not { } started ||
            !CodexProfileRevisionStore.PathEquals(CodexProcessLifecycle.TryGetExecutablePath(process), _installation.ExecutablePath))
        {
            throw new InvalidOperationException("Could not bind the transport to the owned Desktop process.");
        }

        _desktopStarted = started;
        Volatile.Write(ref _desktop, process);
    }

    public async Task<CodexProfileRevisionState> ApplyAsync(CodexProfileRevision applied, CodexProfileRevision desired,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) return CodexProfileRevisionState.RuntimeUnverified;
        if (IsBoundAuthorizationRejected) return CodexProfileRevisionState.BindingChanged;
        if (applied.ProfileId != desired.ProfileId || applied.CredentialReference != desired.CredentialReference ||
            applied.CredentialRevision != desired.CredentialRevision || applied.RouteRevision != desired.RouteRevision ||
            applied.RuntimeIdentity != desired.RuntimeIdentity)
            return CodexProfileRevisionState.BindingChanged;

        Worker replacement;
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_worker is not { } old || old.Revision.ProfileId != applied.ProfileId)
                return CodexProfileRevisionState.RuntimeUnverified;
            if (old.Revision.RevisionId == desired.RevisionId)
                return old.DesktopReady.Task.IsCompletedSuccessfully
                    ? CodexProfileRevisionState.Current
                    : CodexProfileRevisionState.Pending;
            // This Desktop build recreates its primary window after a bound ChatGPT backend disconnects.
            if (_bindAuthorization is not null) return CodexProfileRevisionState.RequiresNewDesktopSession;
            using var freeze = await old.Admission.TryAcquireReplacementAsync(
                async token =>
                {
                    using var control = await OpenControlAsync(old.Native, token).ConfigureAwait(false);
                    return await CodexNativeWorkerIdleProbe.ProbeAsync(control, _bindings, applied.ProfileId, token).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
            if (freeze is null) return CodexProfileRevisionState.Pending;

            // A successor may only open the native workspace after the previous writer has released it.
            using var transaction = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            transaction.CancelAfter(TimeSpan.FromMinutes(2));
            CancelConnections();
            _worker = null;
            await old.DisposeAsync().ConfigureAwait(false);
            try
            {
                replacement = await StartWorkerAsync(desired, transaction.Token).ConfigureAwait(false);
                _worker = replacement;
            }
            catch (Exception exception) when (!transaction.IsCancellationRequested &&
                exception is IOException or InvalidDataException or InvalidOperationException or TimeoutException or WebSocketException)
            {
                _worker = await StartWorkerAsync(applied, transaction.Token).ConfigureAwait(false);
                return CodexProfileRevisionState.RuntimeUnverified;
            }
        }
        finally
        {
            _lifecycle.Release();
        }

        try
        {
            await replacement.DesktopReady.Task.WaitAsync(TimeSpan.FromSeconds(35), _stopping.Token).ConfigureAwait(false);
            return CodexProfileRevisionState.Current;
        }
        catch (TimeoutException)
        {
            return CodexProfileRevisionState.Pending;
        }
    }

    private async Task<Worker> StartWorkerAsync(CodexProfileRevision revision, CancellationToken cancellationToken)
    {
        var executable = Path.Combine(Path.GetDirectoryName(_installation.ExecutablePath)!, "resources", "codex.exe");
        using (var source = File.OpenRead(executable))
        {
            if (Convert.ToHexStringLower(SHA256.HashData(source)) != revision.RuntimeIdentity)
                throw new InvalidDataException("The installed Codex runtime no longer matches the profile revision.");
        }

        var options = _workspace.PrepareWorker(executable, _project, _workerDirectory, _store, revision) with
        {
            ProcessLifecycleObserver = _observer,
            ProcessStartTimeout = TimeSpan.FromSeconds(45),
        };
        using var startup = await _workspace.AcquireStartupLeaseAsync(cancellationToken).ConfigureAwait(false);
        var native = await CodexNativeWebSocket.StartAsync(options, cancellationToken).ConfigureAwait(false);
        try
        {
            using var control = await OpenControlAsync(native, cancellationToken).ConfigureAwait(false);
            if (_bindAuthorization is not null)
                await _bindAuthorization(revision, control, cancellationToken).ConfigureAwait(false);
            if (!await CodexNativeProfileRefresh.VerifyWorkerAsync(control, _store, revision, _project, cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("The owned App Server did not confirm the connection's effective settings and model view.");
            var configuration = _store.ReadEffectiveConfiguration(revision);
            var model = CodexProfileConfiguration.ReadModelSettings(configuration).Model;
            var provider = CodexProfileConfiguration.ReadProvider(configuration);
            return new(native, new(_bindings, revision, provider, model, Guid.NewGuid()), revision);
        }
        catch
        {
            await native.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<CodexNativeWebSocketRequests> OpenControlAsync(CodexNativeWebSocket native, CancellationToken cancellationToken)
    {
        var control = new CodexNativeWebSocketRequests(await native.ConnectAsync(cancellationToken).ConfigureAwait(false));
        try
        {
            await control.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return control;
        }
        catch
        {
            control.Dispose();
            throw;
        }
    }

    private async Task AcceptAsync(HttpContext context)
    {
        if (context.Request.Path != _path || context.Request.QueryString.HasValue || !context.WebSockets.IsWebSocketRequest ||
            context.Request.Headers.ContainsKey("Origin") || !IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress))
        {
            context.Response.StatusCode = 404;
            return;
        }

        if (Volatile.Read(ref _desktop) is not { } desktop || !OwnsConnection(desktop, context))
        {
            context.Response.StatusCode = 503;
            return;
        }

        Connection? connection = null;
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping.Token);
            // A reconnect from the owned Desktop can arrive while the successor is binding its account.
            // Let it wait for the verified worker before responding to the upgrade.
            handshake.CancelAfter(TimeSpan.FromSeconds(45));
            await _lifecycle.WaitAsync(handshake.Token).ConfigureAwait(false);
            try
            {
                _connections.RemoveWhere(existing => existing.IsCancelled);
                if (_worker is not { } worker || _connections.Count >= 3 || !OwnsConnection(desktop, context))
                {
                    context.Response.StatusCode = 503;
                    return;
                }

                var native = await worker.Native.ConnectAsync(handshake.Token).ConfigureAwait(false);
                try
                {
                    connection = new(await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false),
                        native, worker, context.RequestAborted, _stopping.Token);
                    _connections.Add(connection);
                }
                catch
                {
                    native.Dispose();
                    throw;
                }
            }
            finally
            {
                _lifecycle.Release();
            }

            var outbound = ForwardDesktopAsync(connection);
            var inbound = ForwardNativeAsync(connection);
            await Task.WhenAny(outbound, inbound).ConfigureAwait(false);
            connection.Cancel();
            await Task.WhenAll(outbound, inbound).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or WebSocketException or OperationCanceledException or
            InvalidOperationException or UnauthorizedAccessException or JsonException)
        {
            if (!context.Response.HasStarted) context.Response.StatusCode = 503;
        }
        finally
        {
            if (connection is not null)
            {
                connection.Worker.Admission.MarkTransportUnverifiedIfOutstanding(connection.Id);
                connection.Dispose();
            }
        }
    }

    private bool OwnsConnection(Process desktop, HttpContext request)
    {
        if (desktop.HasExited || CodexProcessLifecycle.TryGetStartTime(desktop) != _desktopStarted ||
            _identity.GetLoopbackClientProcessId(request.Connection.RemotePort, request.Connection.LocalPort) is not { } peer)
            return false;

        if (peer == desktop.Id) return true;

        // The installed Desktop runs its app-server host in a child Electron utility process.
        try
        {
            using var child = Process.GetProcessById(peer);
            return CodexProcessLifecycle.TryGetStartTime(child) is { } started && started >= _desktopStarted &&
                CodexProfileRevisionStore.PathEquals(CodexProcessLifecycle.TryGetExecutablePath(child), _installation.ExecutablePath) &&
                CodexProcessLifecycle.TryGetWindowsParentProcessId(peer) == desktop.Id &&
                !desktop.HasExited && !child.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private void CancelConnections()
    {
        foreach (var connection in _connections) connection.Cancel();
        _connections.Clear();
    }

    private async Task ForwardDesktopAsync(Connection connection)
    {
        using var buffer = new MemoryStream();
        while (await CodexNativeSocketMessage.ReadAsync(connection.Desktop, buffer, connection.Token).ConfigureAwait(false) is { } payload)
        {
            using var document = JsonDocument.Parse(payload);
            var frame = document.RootElement;
            var boundary = frame.TryGetProperty("method", out var method) &&
                CodexDesktopThreadScope.IsExecutionBoundary(method.GetString());
            var revisions = Revisions;
            if (boundary && revisions is not null) await revisions.ObserveAsync(connection.Token).ConfigureAwait(false);

            using var dispatch = await connection.Worker.Admission.AcquireDispatchAsync(connection.Token).ConfigureAwait(false);
            if (boundary && IsBoundAuthorizationRejected)
            {
                await connection.RejectAsync(frame, CodexNativeChatGptAccount.RejectedMessage).ConfigureAwait(false);
                continue;
            }
            if (boundary)
            {
                try { _workspace.ValidateCredentialStorage(); }
                catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    await connection.RejectAsync(frame, "The native credential storage must be private to the connection.").ConfigureAwait(false);
                    continue;
                }
            }

            if (boundary && revisions is not null &&
                (revisions.Status.State is not (CodexProfileRevisionState.Current or CodexProfileRevisionState.InvalidSource) ||
                    revisions.Status.Applied.RevisionId != connection.Worker.Revision.RevisionId))
            {
                await connection.RejectAsync(frame, "The bound profile revision is not ready for a new execution. See Control Center.").ConfigureAwait(false);
                continue;
            }

            if (!connection.Worker.Scope.TryAdmit(frame, connection.Id))
            {
                await connection.RejectAsync(frame, "The request is outside the active profile, or its selected model or effort is unavailable.").ConfigureAwait(false);
                continue;
            }

            connection.Worker.Admission.ObserveDesktopFrame(frame, connection.Id);
            if (frame.TryGetProperty("method", out var initialize) && initialize.ValueEquals("initialize") &&
                frame.TryGetProperty("id", out var initializeId))
                connection.InitializeRequest = initializeId.GetRawText();
            var outbound = connection.Worker.Scope.ApplyResumeDefault(frame, payload);
            await connection.SendNativeAsync(outbound).ConfigureAwait(false);
        }
    }

    private async Task ForwardNativeAsync(Connection connection)
    {
        using var buffer = new MemoryStream();
        while (await CodexNativeSocketMessage.ReadAsync(connection.Native, buffer, connection.Token).ConfigureAwait(false) is { } payload)
        {
            using var document = JsonDocument.Parse(payload);
            var frame = document.RootElement;
            if (_bindAuthorization is not null && frame.TryGetProperty("method", out var refresh) &&
                refresh.ValueEquals(CodexNativeChatGptAccount.RefreshMethod) && frame.TryGetProperty("id", out var request))
            {
                Volatile.Write(ref _authorizationRejected, 1);
                await connection.SendNativeAsync(CodexNativeChatGptAccount.RejectRefresh(request)).ConfigureAwait(false);
                NativeIdleBoundary?.Invoke(this, EventArgs.Empty);
                continue;
            }

            var outbound = connection.Worker.Scope.InspectNativeFrame(frame, payload, connection.Id);
            if (outbound is null) continue;
            var isRequestOrEvent = frame.TryGetProperty("method", out var method);
            if (isRequestOrEvent) connection.Worker.Admission.ObserveNativeFrame(frame, connection.Id);
            await connection.SendDesktopAsync(outbound.Value).ConfigureAwait(false);
            if (!isRequestOrEvent) connection.Worker.Admission.ObserveNativeFrame(frame, connection.Id);
            if (!isRequestOrEvent && frame.TryGetProperty("id", out var responseId) &&
                responseId.GetRawText() == connection.InitializeRequest && frame.TryGetProperty("result", out _))
                connection.Worker.DesktopReady.TrySetResult();
            if (Revisions?.Status.State == CodexProfileRevisionState.Pending &&
                (!isRequestOrEvent || method.ValueEquals("turn/completed") || method.ValueEquals("thread/status/changed")))
                NativeIdleBoundary?.Invoke(this, EventArgs.Empty);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            CancelConnections();
            if (_worker is { } worker) await worker.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
            await _server.DisposeAsync().ConfigureAwait(false);
            _stopping.Dispose();
        }
    }

    private sealed record Worker(CodexNativeWebSocket Native, CodexDesktopThreadScope Scope, CodexProfileRevision Revision) : IAsyncDisposable
    {
        public CodexDesktopBackendAdmission Admission { get; } = new();
        public TaskCompletionSource DesktopReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask DisposeAsync()
        {
            await Native.DisposeAsync().ConfigureAwait(false);
            Scope.Dispose();
        }
    }

    private sealed class Connection(WebSocket desktop, ClientWebSocket native, Worker worker, CancellationToken request, CancellationToken stopping) : IDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(request, stopping);
        private readonly SemaphoreSlim _desktopWrite = new(1, 1);
        private readonly SemaphoreSlim _nativeWrite = new(1, 1);
        public Guid Id { get; } = Guid.NewGuid();
        public string? InitializeRequest { get; set; }
        public WebSocket Desktop { get; } = desktop;
        public ClientWebSocket Native { get; } = native;
        public Worker Worker { get; } = worker;
        public CancellationToken Token => _stop.Token;
        public bool IsCancelled => _stop.IsCancellationRequested;
        public void Cancel()
        {
            try { _stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public async Task SendDesktopAsync(ReadOnlyMemory<byte> frame)
        {
            await _desktopWrite.WaitAsync(Token).ConfigureAwait(false);
            try { await Desktop.SendAsync(frame, WebSocketMessageType.Text, true, Token).ConfigureAwait(false); }
            finally { _desktopWrite.Release(); }
        }

        public async Task SendNativeAsync(ReadOnlyMemory<byte> frame)
        {
            await _nativeWrite.WaitAsync(Token).ConfigureAwait(false);
            try { await Native.SendAsync(frame, WebSocketMessageType.Text, true, Token).ConfigureAwait(false); }
            finally { _nativeWrite.Release(); }
        }

        public Task RejectAsync(JsonElement frame, string message) => frame.TryGetProperty("id", out var id)
            ? SendDesktopAsync(JsonSerializer.SerializeToUtf8Bytes(new { id, error = new { code = -32600, message } }))
            : Task.CompletedTask;

        public void Dispose()
        {
            Desktop.Dispose();
            Native.Dispose();
            _desktopWrite.Dispose();
            _nativeWrite.Dispose();
            _stop.Dispose();
        }
    }
}

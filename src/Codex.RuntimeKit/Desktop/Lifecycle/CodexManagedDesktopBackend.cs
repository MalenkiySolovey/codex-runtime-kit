using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Compatibility;
using Codex.RuntimeKit.Desktop.DebugTransport;
using Codex.RuntimeKit.Desktop.Discovery;
using Codex.RuntimeKit.Lifecycle;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Codex.RuntimeKit.Desktop.Lifecycle;

/// <summary>Hosts the App Server transport for one owned Desktop against the common native workspace.</summary>
public sealed class CodexManagedDesktopBackend : IAsyncDisposable
{
    private readonly CodexDesktopInstallation _installation;
    private readonly CodexManagedWorkspace _workspace;
    private readonly CodexThreadBindings _bindings;
    private readonly CodexProfileRevisionStore? _store;
    private readonly string _project;
    private readonly string _workerDirectory;
    private readonly IAppServerProcessLifecycleObserver? _observer;
    private readonly Func<CodexProfileRevision, ICodexAppServerRequests, CancellationToken, Task>? _bindAuthorization;
    private readonly string _path = "/" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly WindowsCodexDesktopListenerOwnerResolver _identity = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly WebApplication _server;
    private FileStream? _workspaceLease;
    private Worker? _worker;
    private Process? _desktop;
    private DateTimeOffset? _desktopStarted;
    private readonly HashSet<Connection> _connections = [];
    private int _disposed;
    private int _authorizationRejected;

    private CodexManagedDesktopBackend(CodexDesktopInstallation installation, CodexManagedWorkspace workspace,
        CodexProfileRevisionStore? store, string project, string workerDirectory, IAppServerProcessLifecycleObserver? observer,
        Func<CodexProfileRevision, ICodexAppServerRequests, CancellationToken, Task>? bindAuthorization,
        CodexAppServerMultiplexer? multiplexer = null)
    {
        _installation = installation;
        _workspace = workspace;
        _bindings = new(workspace);
        _store = store;
        _project = project;
        _workerDirectory = workerDirectory;
        _observer = observer;
        _bindAuthorization = bindAuthorization;
        Multiplexer = multiplexer;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        _server = builder.Build();
        _server.UseWebSockets();
        _server.Run(AcceptAsync);
    }

    public static bool Supports(CodexDesktopInstallation? installation) =>
        OperatingSystem.IsWindows() && CodexManagedDesktopRecipe.For(installation?.Version) is not null;

    public Uri DesktopEndpoint =>
        new UriBuilder(_server.Urls.Single()) { Scheme = "ws", Path = _path }.Uri;

    public CodexProfileRevisionCoordinator? Revisions { get; set; }
    public CodexAppServerMultiplexer? Multiplexer { get; }
    public bool IsBoundAuthorizationRejected => Volatile.Read(ref _authorizationRejected) != 0;

    /// <summary>Reads a revision only after the owned Desktop acknowledged the single-profile worker.</summary>
    public string? ReadRunningRevisionId(Guid profileId)
    {
        if (Multiplexer is { } multiplexer) return multiplexer.ReadRunningRevisionId(profileId);
        if (Volatile.Read(ref _disposed) != 0 || IsBoundAuthorizationRejected ||
            Volatile.Read(ref _worker) is not { } worker || worker.Revision.ProfileId != profileId)
            return null;
        try
        {
            return worker.IsRevisionReady && !worker.Native.HasExited &&
                ReferenceEquals(worker, Volatile.Read(ref _worker)) ? worker.Revision.RevisionId : null;
        }
        catch (InvalidOperationException) { return null; } // The native process handle can close during retirement.
    }

    public event EventHandler? NativeIdleBoundary;

    public Task WaitForDesktopAsync(CancellationToken cancellationToken = default) =>
        Multiplexer?.WaitForDesktopAsync(cancellationToken) ?? (Volatile.Read(ref _worker)?.DesktopReady.Task ?? Task.FromException(
            new InvalidOperationException("There is no verified App Server for this Desktop."))).WaitAsync(cancellationToken);

    public static Task<CodexManagedDesktopBackend> StartMultiplexerAsync(CodexDesktopInstallation installation,
        CodexManagedWorkspace workspace, CodexProfileRevisionStore store, IEnumerable<CodexMultiplexerProfile> profiles,
        Guid defaultProfileId, string project, string workerDirectory, IAppServerProcessLifecycleObserver? observer = null,
        CancellationToken cancellationToken = default) =>
        StartMultiplexerAsync(installation, workspace, store, profiles.Select(CodexMultiplexerRegistration.FromPrepared),
            defaultProfileId, project, workerDirectory, observer, cancellationToken);

    public static async Task<CodexManagedDesktopBackend> StartMultiplexerAsync(CodexDesktopInstallation installation,
        CodexManagedWorkspace workspace, CodexProfileRevisionStore store, IEnumerable<CodexMultiplexerRegistration> profiles,
        Guid? defaultProfileId, string project, string workerDirectory, IAppServerProcessLifecycleObserver? observer = null,
        CancellationToken cancellationToken = default)
    {
        var recipe = CodexManagedDesktopRecipe.For(installation.Version);
        if (!OperatingSystem.IsWindows() || recipe is null)
            throw new NotSupportedException("The installed Desktop has no qualified multi-provider App Server contract.");
        // The native host can request credentials before a renderer attaches.
        if (!await recipe.VerifyArchivesAsync(installation, cancellationToken).ConfigureAwait(false))
            throw new NotSupportedException("The installed Desktop archives do not match the qualified App Server host.");
        var multiplexer = new CodexAppServerMultiplexer(installation, workspace, store, profiles,
            defaultProfileId, project, workerDirectory, observer);
        multiplexer.RequireDesktopDraftStarts();
        var backend = new CodexManagedDesktopBackend(installation, workspace, null, project, workerDirectory, observer, null, multiplexer);
        try
        {
            await multiplexer.PrewarmDefaultProcessAsync(cancellationToken).ConfigureAwait(false);
            await backend._server.StartAsync(cancellationToken).ConfigureAwait(false);
            return backend;
        }
        catch
        {
            await backend.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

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
        var recipe = CodexManagedDesktopRecipe.For(installation.Version);
        if (!OperatingSystem.IsWindows() || recipe is null)
            throw new NotSupportedException("This Desktop App Server contract has not been qualified.");
        recipe.GetVerifiedCliPath(installation);
        if ((initial.CatalogPath is null) != (bindAuthorization is not null))
            throw new InvalidDataException("The native authorization does not match the selected profile kind.");
        var backend = new CodexManagedDesktopBackend(installation, workspace, store, project, workerDirectory, observer, bindAuthorization);
        try
        {
            backend._workspaceLease = workspace.AcquireManagedBackendLease(exclusive: false);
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
                return old.IsRevisionReady
                    ? CodexProfileRevisionState.Current
                    : CodexProfileRevisionState.Pending;
            using var freeze = await old.Admission.TryAcquireReplacementAsync(
                async token =>
                {
                    using var control = await CodexVerifiedNativeWorker.OpenControlAsync(old.Native, token).ConfigureAwait(false);
                    return await CodexNativeWorkerIdleProbe.ProbeAsync(control, _bindings, applied.ProfileId, token,
                        _bindAuthorization is null ? null : _workspace).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
            if (freeze is null) return CodexProfileRevisionState.Pending;

            var retained = new Dictionary<Connection, ConnectionSnapshot>();
            if (_bindAuthorization is not null)
            {
                foreach (var connection in _connections.Where(connection => !connection.IsCancelled))
                {
                    if (connection.Snapshot() is not { } snapshot) return CodexProfileRevisionState.Pending;
                    retained.Add(connection, snapshot);
                }

                if (retained.Count == 0) return CodexProfileRevisionState.Pending;
            }

            var selections = old.Scope.SnapshotSelections();
            // A successor may only open the native workspace after the previous writer has released it.
            using var transaction = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            transaction.CancelAfter(TimeSpan.FromMinutes(2));
            if (retained.Count == 0) CancelConnections();
            else foreach (var connection in retained.Keys) await connection.DetachNativeAsync().ConfigureAwait(false);
            _worker = null;
            await old.DisposeAsync().ConfigureAwait(false);
            try
            {
                replacement = await StartWorkerAsync(desired, retained, selections, transaction.Token).ConfigureAwait(false);
                _worker = replacement;
            }
            catch (Exception exception) when (!transaction.IsCancellationRequested &&
                exception is IOException or InvalidDataException or InvalidOperationException or TimeoutException or WebSocketException)
            {
                _worker = await StartWorkerAsync(applied, retained, selections, transaction.Token).ConfigureAwait(false);
                return CodexProfileRevisionState.RuntimeUnverified;
            }
        }
        finally
        {
            _lifecycle.Release();
        }

        try
        {
            await replacement.RevisionReady.WaitAsync(TimeSpan.FromSeconds(35), _stopping.Token).ConfigureAwait(false);
            return CodexProfileRevisionState.Current;
        }
        catch (TimeoutException)
        {
            return CodexProfileRevisionState.Pending;
        }
    }

    private async Task<Worker> StartWorkerAsync(CodexProfileRevision revision,
        IReadOnlyDictionary<Connection, ConnectionSnapshot> retained,
        IReadOnlyDictionary<Guid, CodexDesktopThreadScope.ModelSelection> selections, CancellationToken cancellationToken)
    {
        var worker = await StartWorkerAsync(revision, cancellationToken).ConfigureAwait(false);
        var prepared = new Dictionary<Connection, ClientWebSocket>();
        try
        {
            foreach (var (thread, selection) in selections) worker.Scope.RecordSelection(thread, selection);
            foreach (var (connection, snapshot) in retained)
            {
                if (connection.IsCancelled) continue;
                var socket = await worker.Native.ConnectAsync(cancellationToken).ConfigureAwait(false);
                prepared.Add(connection, socket);
                using var client = new CodexNativeWebSocketRequests(socket, leaveOpen: true);
                await client.InitializeAsync(snapshot.InitializeParameters, cancellationToken, snapshot.SendsInitialized).ConfigureAwait(false);
                foreach (var threadId in snapshot.Threads)
                {
                    _bindings.Resolve(threadId, revision);
                    var selection = selections.GetValueOrDefault(threadId);
                    var model = selection.Model ?? worker.DefaultModel;
                    var config = selection.Effort is null ? null : new { model_reasoning_effort = selection.Effort };
                    var restored = await client.RequestAsync("thread/resume", new { threadId, model, config, excludeTurns = true },
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (restored.GetProperty("thread").GetProperty("id").GetGuid() != threadId)
                        throw new InvalidDataException("The successor did not restore the bound native thread.");
                }
            }

            foreach (var (connection, socket) in prepared)
            {
                if (connection.AttachNative(worker, socket, ForwardNativeAsync)) worker.DesktopReady.TrySetResult();
                else socket.Dispose();
            }

            if (retained.Count > 0 && !worker.DesktopReady.Task.IsCompletedSuccessfully)
                throw new IOException("The original Desktop connection closed before the native worker was restored.");
            return worker;
        }
        catch
        {
            foreach (var socket in prepared.Values) socket.Dispose();
            await worker.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<Worker> StartWorkerAsync(CodexProfileRevision revision, CancellationToken cancellationToken)
    {
        var executable = Path.Combine(Path.GetDirectoryName(_installation.ExecutablePath)!, "resources", "codex.exe");
        var store = _store ?? throw new InvalidOperationException("The single-profile store is unavailable.");
        var native = await CodexVerifiedNativeWorker.StartAsync(executable, _workspace, store, revision, _project,
            _workerDirectory, _observer, _bindAuthorization, cancellationToken).ConfigureAwait(false);
        try
        {
            var configuration = store.ReadEffectiveConfiguration(revision);
            var model = CodexProfileConfiguration.ReadModelSettings(configuration).Model;
            var provider = CodexProfileConfiguration.ReadProvider(configuration);
            var recipe = CodexManagedDesktopRecipe.For(_installation.Version);
            return new(native, new(_bindings, revision, provider, model, Guid.NewGuid(),
                hasBrowserToolConfig: recipe is { HasBrowserToolConfig: true },
                hasComposerFeatureConfig: recipe is { HasComposerFeatureConfig: true },
                discardStableComposerGuardianFlags: recipe is { DiscardStableComposerGuardianFlags: true },
                hasDesktopContextDefaults: recipe is { HasDesktopContextDefaults: true }), revision, model);
        }
        catch
        {
            await native.DisposeAsync().ConfigureAwait(false);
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
            if (Multiplexer is { } multiplexer)
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                await multiplexer.RunDesktopAsync(socket, context.RequestAborted, verifiedInstalledDesktop: true).ConfigureAwait(false);
                return;
            }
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
                        context.RequestAborted, _stopping.Token);
                    if (!connection.AttachNative(worker, native, ForwardNativeAsync))
                    {
                        native.Dispose();
                        return;
                    }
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

            await ForwardDesktopAsync(connection).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or WebSocketException or OperationCanceledException or
            InvalidOperationException or UnauthorizedAccessException or JsonException)
        {
            if (!context.Response.HasStarted) context.Response.StatusCode = 503;
        }
        finally
        {
            if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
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

            while (!await DispatchDesktopFrameAsync(connection, frame, payload, boundary, revisions).ConfigureAwait(false)) { }
        }
    }

    private async Task<bool> DispatchDesktopFrameAsync(Connection connection, JsonElement frame, ReadOnlyMemory<byte> payload,
        bool boundary, CodexProfileRevisionCoordinator? revisions)
    {
        var link = await connection.WaitForNativeAsync().ConfigureAwait(false);
        try
        {
            using var dispatch = await link.Worker.Admission.AcquireDispatchAsync(link.Token).ConfigureAwait(false);
            if (link.IsRetiring) return false;
            if (boundary && IsBoundAuthorizationRejected)
            {
                await connection.RejectAsync(frame, CodexNativeChatGptAccount.RejectedMessage).ConfigureAwait(false);
                return true;
            }
            if (boundary)
            {
                try { _workspace.ValidateCredentialStorage(); }
                catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    await connection.RejectAsync(frame, "The native credential storage must be private to the connection.").ConfigureAwait(false);
                    return true;
                }
            }

            if (boundary && revisions is not null &&
                (revisions.Status.State is not (CodexProfileRevisionState.Current or CodexProfileRevisionState.InvalidSource) ||
                    revisions.Status.Applied.RevisionId != link.Worker.Revision.RevisionId))
            {
                await connection.RejectAsync(frame, "The bound profile revision is not ready for a new execution. See Control Center.").ConfigureAwait(false);
                return true;
            }

            if (!link.Worker.Scope.TryAdmit(frame, connection.Id))
            {
                await connection.RejectAsync(frame, "The request is outside the active profile, or its selected model or effort is unavailable.").ConfigureAwait(false);
                return true;
            }

            link.Worker.Admission.ObserveDesktopFrame(frame, connection.Id);
            var initialized = connection.ObserveDesktopInitialization(frame);
            var outbound = link.Worker.Scope.PrepareNativeRequest(frame, payload);
            await link.SendAsync(outbound).ConfigureAwait(false);
            if (initialized && revisions?.Status.State == CodexProfileRevisionState.Pending)
                NativeIdleBoundary?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (OperationCanceledException) when (link.IsRetiring && !connection.IsCancelled)
        {
            return false;
        }
    }

    private async Task ForwardNativeAsync(Connection connection, NativeLink link)
    {
        using var buffer = new MemoryStream();
        try
        {
            while (await CodexNativeSocketMessage.ReadAsync(link.Socket, buffer, link.Token).ConfigureAwait(false) is { } payload)
            {
                using var document = JsonDocument.Parse(payload);
                var frame = document.RootElement;
                if (_bindAuthorization is not null && frame.TryGetProperty("method", out var refresh) &&
                    refresh.ValueEquals(CodexNativeChatGptAccount.RefreshMethod) && frame.TryGetProperty("id", out var request))
                {
                    Volatile.Write(ref _authorizationRejected, 1);
                    await link.SendAsync(CodexNativeChatGptAccount.RejectRefresh(request)).ConfigureAwait(false);
                    NativeIdleBoundary?.Invoke(this, EventArgs.Empty);
                    continue;
                }

                var outbound = link.Worker.Scope.InspectNativeFrame(frame, payload, out var modelViewResponse,
                    connection.Id, connection.SetSubscription);
                if (outbound is null) continue;
                var isRequestOrEvent = frame.TryGetProperty("method", out var method);
                if (isRequestOrEvent) link.Worker.Admission.ObserveNativeFrame(frame, connection.Id);
                await connection.SendDesktopAsync(outbound.Value).ConfigureAwait(false);
                if (modelViewResponse) link.Worker.DesktopModelView.TrySetResult();
                if (!isRequestOrEvent)
                {
                    if (connection.ObserveNativeInitialization(frame)) link.Worker.DesktopReady.TrySetResult();
                    link.Worker.Admission.ObserveNativeFrame(frame, connection.Id);
                }
                if (Revisions?.Status.State == CodexProfileRevisionState.Pending &&
                    (!isRequestOrEvent || method.ValueEquals("turn/completed") || method.ValueEquals("thread/status/changed")))
                    NativeIdleBoundary?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception exception) when (exception is IOException or WebSocketException or OperationCanceledException or
            InvalidOperationException or UnauthorizedAccessException or JsonException)
        {
            // A native close is handled by the lifecycle state below.
        }
        finally
        {
            if (!link.IsRetiring)
            {
                link.Worker.Admission.MarkTransportUnverifiedIfOutstanding(connection.Id);
                connection.Cancel();
            }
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
            if (Multiplexer is { } multiplexer) await multiplexer.DisposeAsync().ConfigureAwait(false);
            _workspaceLease?.Dispose();
        }
        finally
        {
            _lifecycle.Release();
            await _server.DisposeAsync().ConfigureAwait(false);
            _stopping.Dispose();
        }
    }

    private sealed record Worker(CodexNativeWebSocket Native, CodexDesktopThreadScope Scope,
        CodexProfileRevision Revision, string? DefaultModel) : IAsyncDisposable
    {
        public CodexDesktopBackendAdmission Admission { get; } = new();
        public TaskCompletionSource DesktopReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DesktopModelView { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsRevisionReady => DesktopReady.Task.IsCompletedSuccessfully &&
            (Revision.CatalogPath is null || DesktopModelView.Task.IsCompletedSuccessfully);
        public Task RevisionReady => Revision.CatalogPath is null ? DesktopReady.Task :
            Task.WhenAll(DesktopReady.Task, DesktopModelView.Task);

        public async ValueTask DisposeAsync()
        {
            await Native.DisposeAsync().ConfigureAwait(false);
            Scope.Dispose();
        }
    }

    private sealed record ConnectionSnapshot(JsonElement InitializeParameters, bool SendsInitialized, Guid[] Threads);

    private sealed class Connection(WebSocket desktop, CancellationToken request, CancellationToken stopping) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(request, stopping);
        private readonly SemaphoreSlim _desktopWrite = new(1, 1);
        private readonly SemaphoreSlim _retire = new(1, 1);
        private readonly object _state = new();
        private readonly HashSet<Guid> _subscriptions = [];
        private TaskCompletionSource<NativeLink> _available = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private NativeLink? _native;
        private JsonElement _initializeParameters;
        private string? _initializeRequest;
        private bool _initializeAccepted;
        private bool _initialized;
        public Guid Id { get; } = Guid.NewGuid();
        public WebSocket Desktop { get; } = desktop;
        public CancellationToken Token => _stop.Token;
        public bool IsCancelled => _stop.IsCancellationRequested;

        public bool ObserveDesktopInitialization(JsonElement frame)
        {
            if (!frame.TryGetProperty("method", out var method)) return false;
            lock (_state)
            {
                if (method.ValueEquals("initialize") && frame.TryGetProperty("id", out var id) &&
                    frame.TryGetProperty("params", out var parameters))
                {
                    _initializeRequest = id.GetRawText();
                    _initializeParameters = parameters.Clone();
                }

                if (!method.ValueEquals("initialized")) return false;
                _initialized = true;
                return true;
            }
        }

        public bool ObserveNativeInitialization(JsonElement frame)
        {
            lock (_state)
            {
                if (_initializeAccepted || !frame.TryGetProperty("id", out var id) || id.GetRawText() != _initializeRequest ||
                    !frame.TryGetProperty("result", out _)) return false;
                _initializeAccepted = true;
                return true;
            }
        }

        public void SetSubscription(Guid thread, bool subscribed)
        {
            lock (_state)
            {
                if (subscribed) _subscriptions.Add(thread);
                else _subscriptions.Remove(thread);
            }
        }

        public ConnectionSnapshot? Snapshot()
        {
            lock (_state)
                return _initializeAccepted && _native is not null && _initializeParameters.ValueKind == JsonValueKind.Object
                    ? new(_initializeParameters, _initialized, _subscriptions.ToArray()) : null;
        }

        public Task<NativeLink> WaitForNativeAsync()
        {
            lock (_state) return _available.Task.WaitAsync(Token);
        }

        public bool AttachNative(Worker worker, ClientWebSocket socket, Func<Connection, NativeLink, Task> forward)
        {
            lock (_state)
            {
                if (IsCancelled || _native is not null) return false;
                var link = new NativeLink(socket, worker, Token);
                _native = link;
                link.Receive = forward(this, link);
                _available.SetResult(link);
                return true;
            }
        }

        public Task DetachNativeAsync() => RetireNativeAsync(rebind: true);

        private async Task RetireNativeAsync(bool rebind)
        {
            await _retire.WaitAsync().ConfigureAwait(false);
            try
            {
                NativeLink? link;
                lock (_state)
                {
                    link = _native;
                    _native = null;
                    if (link is not null && rebind)
                    {
                        _available = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        link.BeginRetirement();
                    }
                }

                if (link is not null) await link.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _retire.Release();
            }
        }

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

        public Task RejectAsync(JsonElement frame, string message) => frame.TryGetProperty("id", out var id)
            ? SendDesktopAsync(JsonSerializer.SerializeToUtf8Bytes(new { id, error = new { code = -32600, message } }))
            : Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            Cancel();
            try { await RetireNativeAsync(rebind: false).ConfigureAwait(false); }
            finally
            {
                Desktop.Dispose();
                _desktopWrite.Dispose();
                _stop.Dispose();
            }
        }
    }

    private sealed class NativeLink : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop;
        private readonly SemaphoreSlim _write = new(1, 1);
        private int _retiring;

        public NativeLink(ClientWebSocket socket, Worker worker, CancellationToken lifetime)
        {
            Socket = socket;
            Worker = worker;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            Token = _stop.Token;
        }

        public ClientWebSocket Socket { get; }
        public Worker Worker { get; }
        public CancellationToken Token { get; }
        public Task Receive { get; set; } = Task.CompletedTask;
        public bool IsRetiring => Volatile.Read(ref _retiring) != 0;
        public void BeginRetirement() => Volatile.Write(ref _retiring, 1);

        public async Task SendAsync(ReadOnlyMemory<byte> frame)
        {
            await _write.WaitAsync(Token).ConfigureAwait(false);
            try { await Socket.SendAsync(frame, WebSocketMessageType.Text, true, Token).ConfigureAwait(false); }
            finally { _write.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _stop.CancelAsync().ConfigureAwait(false);
                await Receive.ConfigureAwait(false);
            }
            finally
            {
                Socket.Dispose();
                _write.Dispose();
                _stop.Dispose();
            }
        }
    }
}

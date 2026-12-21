using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Codex.RuntimeKit.Lifecycle;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;
using static Codex.RuntimeKit.AppServer.CodexDesktopAccountDiagnostics;

namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    internal async Task RunDesktopAsync(WebSocket socket, CancellationToken cancellationToken,
        bool verifiedInstalledDesktop = false)
    {
        await using var desktop = new DesktopClient(this, socket, cancellationToken, verifiedInstalledDesktop);
        if (Interlocked.CompareExchange(ref _desktop, desktop, null) is not null) return;
        Interlocked.Increment(ref _desktopConnections);
        Volatile.Write(ref _desktopHandshakeFailure, null);
        try { await desktop.RunAsync().ConfigureAwait(false); }
        finally
        {
            // Reset the owned view before a replacement frontend can register.
            DetachDesktopComposer(desktop.Id);
            Interlocked.CompareExchange(ref _desktop, null, desktop);
        }
    }

    internal void DetachDesktopComposer(Guid connectionId)
    {
        lock (_selection)
        {
            if (Volatile.Read(ref _desktop)?.Id != connectionId) return;
            foreach (var draft in _desktopDraftStarts.Values.Where(value => value.Connection == connectionId).ToArray())
                _desktopDraftStarts.Remove(draft.DraftId);
            foreach (var ticket in _defaultsTickets.Where(pair => pair.Value.Scope.Connection == connectionId).ToArray())
                _defaultsTickets.Remove(ticket.Key);
            SetDesktopThread(null);
        }
    }

    private async Task<JsonElement> InitializeDesktopAsync(JsonElement parameters, bool observeAccountReadiness,
        CancellationToken cancellationToken)
    {
        using var admission = EnterShutdownAdmission();
        var view = GetDesktopView();
        var profile = view.DefaultProfile;
        if (profile == Guid.Empty)
            return await InitializeWorkspaceReaderAsync(parameters, cancellationToken).ConfigureAwait(false);
        var entry = GetProfile(profile);
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireEnabled(entry.Id);
            await entry.PrepareAsync(cancellationToken).ConfigureAwait(false);
            using var revision = await entry.Revisions.AcquireExecutionAsync(cancellationToken).ConfigureAwait(false);
            var preexisting = entry.Worker is not null;
            var worker = await GetWorkerAsync(entry, cancellationToken).ConfigureAwait(false);
            if (!preexisting) return worker.Initialize;
            using var handshake = new CodexNativeWebSocketRequests(await worker.Native.ConnectAsync(cancellationToken).ConfigureAwait(false));
            var response = await handshake.InitializeAsync(parameters, cancellationToken).ConfigureAwait(false);
            VerifyVersion(response);
            if (observeAccountReadiness && entry.Profile.BindAuthorizationAsync is not null && worker.ProviderId == "openai")
            {
                var publication = new DesktopAccountPublication(view.AccountRevision, entry, worker);
                if (IsCurrentAccountPublication(publication))
                    await ObserveReconnectedWorkspaceRoutingAsync(handshake, publication, cancellationToken).ConfigureAwait(false);
            }
            return response;
        }
        finally { entry.Gate.Release(); }
    }

    private async Task ObserveReconnectedWorkspaceRoutingAsync(CodexNativeWebSocketRequests handshake,
        DesktopAccountPublication publication, CancellationToken cancellationToken)
    {
        JsonElement? readiness = null;
        const string Method = "account/updated";
        handshake.WorkspaceRoutingReadyNotification = frame =>
        {
            if (IsVerifiedAccountNotification(Method, Property(frame, "params"))) readiness = frame.Clone();
        };
        try
        {
            // A retained worker sends readiness to each late native socket after initialized.
            // Read up to a credential-free reply instead of closing the handshake socket unread.
            var status = await handshake.RequestAsync("getAuthStatus", new { includeToken = false, refreshToken = false },
                TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            if (ReadString(status, "authMethod") is not ("chatgpt" or "chatgptAuthTokens")) return;
        }
        catch (Exception exception) when (exception is IOException or WebSocketException ||
            (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return; // Readiness is optional; a failed observation cannot publish it.
        }
        if (readiness is { } frame && IsCurrentAccountPublication(publication))
            Volatile.Read(ref _desktop)?.PublishAccount(frame, Method, publication);
    }

    private void PublishThread(Worker worker, JsonElement frame, CodexThreadBinding? owner = null)
    {
        if (!_profiles.TryGetValue(worker.Revision.ProfileId, out var entry) || Volatile.Read(ref entry.Worker) != worker) return;
        if (ReadThreadId(Property(frame, "params")) is { } id && _bindings.ReadLogicalThread(id) is { } state)
        {
            if (state.CurrentNativeId != id || (state.Pending is not null && owner is null)) return;
            owner ??= _bindings.Find(id);
            frame = ProjectLogicalFrame(frame, id);
        }
        Volatile.Read(ref _desktop)?.Publish(frame, owner);
    }

    private sealed class DesktopClient : IAsyncDisposable
    {
        private readonly CodexAppServerMultiplexer _host;
        private readonly WebSocket _socket;
        private readonly bool _verifiedInstalledDesktop;
        private readonly CancellationTokenSource _stop;
        private readonly Channel<OutboundFrame> _outbound = Channel.CreateBounded<OutboundFrame>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        private readonly object _state = new();
        private readonly Dictionary<string, TaskCompletionSource> _requests = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (Worker Worker, ServerCall Call)> _offers = new(StringComparer.Ordinal);
        private readonly HashSet<string> _optOut = new(StringComparer.Ordinal);
        private readonly Guid _id = Guid.NewGuid();
        private JsonElement? _nativeInitialize;
        private (JsonElement Frame, DesktopAccountPublication Scope)? _startupRoutingReady;
        private long _nextOffer;
        private long _nextAccountObservation;
        private int _queuedBytes;
        private bool _initialized;

        public DesktopClient(CodexAppServerMultiplexer host, WebSocket socket, CancellationToken request,
            bool verifiedInstalledDesktop)
        {
            _host = host;
            _socket = socket;
            _verifiedInstalledDesktop = verifiedInstalledDesktop;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(host._stop.Token, request);
            Disconnected = _stop.Token;
        }

        public JsonElement? NativeInitialize { get { lock (_state) return _nativeInitialize; } }
        public Guid Id => _id;
        public CancellationToken Disconnected { get; }
        public bool IsClosing => Disconnected.IsCancellationRequested;
        public bool Initialized { get { lock (_state) return _initialized; } }

        public async Task RunAsync()
        {
            var write = WriteAsync();
            using var buffer = new MemoryStream();
            try
            {
                while (await CodexNativeSocketMessage.ReadAsync(_socket, buffer, _stop.Token).ConfigureAwait(false) is { } packet)
                {
                    if (packet.Length > 4 * 1024 * 1024) throw new InvalidDataException("A Desktop App Server request exceeded the limit.");
                    using var document = JsonDocument.Parse(packet);
                    var frame = document.RootElement;
                    var id = Property(frame, "id");
                    var method = ReadString(frame, "method");
                    if (method == "initialize")
                    {
                        await InitializeAsync(frame, id).ConfigureAwait(false);
                        continue;
                    }
                    if (method is null)
                    {
                        await ReplyAsync(frame, id).ConfigureAwait(false);
                        continue;
                    }
                    if (id.ValueKind == JsonValueKind.Undefined) continue; // initialized is the only supported client notification.
                    if (RequestKey(id) is not { } key) throw new InvalidDataException("Invalid Desktop App Server request ID.");
                    if (!TryBegin(key, id)) continue;
                    _ = DispatchAsync(frame.Clone(), method, key);
                }
            }
            catch (Exception exception) when (IsManagedFailure(exception) || exception is OperationCanceledException or ArgumentException)
            {
                // Only this frontend is detached. Its worker connections are independent.
                if (!Initialized) Volatile.Write(ref _host._desktopHandshakeFailure, "desktop.handshake.invalid-or-closed");
            }
            finally
            {
                await _stop.CancelAsync().ConfigureAwait(false);
                Task[] pending;
                lock (_state) pending = _requests.Values.Select(request => request.Task).ToArray();
                await Task.WhenAll(pending).ConfigureAwait(false);
                _outbound.Writer.TryComplete();
                await write.ConfigureAwait(false);
            }
        }

        private async Task InitializeAsync(JsonElement frame, JsonElement id)
        {
            if (RequestKey(id) is null || NativeInitialize is not null)
                throw new InvalidDataException("Unexpected Desktop App Server initialize.");
            var parameters = Property(frame, "params");
            if (parameters.ValueKind != JsonValueKind.Object || Property(parameters, "clientInfo").ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The Desktop handshake omitted its client identity.");
            var native = JsonNode.Parse(parameters.GetRawText())!.AsObject();
            lock (_state)
            {
                if (native["capabilities"] is JsonObject capabilities && capabilities["optOutNotificationMethods"] is JsonArray optOut)
                {
                    foreach (var method in optOut)
                        if (method is JsonValue value && value.TryGetValue<string>(out var name)) _optOut.Add(name);
                    capabilities.Remove("optOutNotificationMethods");
                }
                _nativeInitialize = JsonSerializer.SerializeToElement(native);
            }
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(75));
                var result = await _host.InitializeDesktopAsync(NativeInitialize!.Value, !_optOut.Contains("account/updated"),
                    deadline.Token).ConfigureAwait(false);
                lock (_state)
                {
                    _initialized = Offer(JsonSerializer.SerializeToElement(new { id, result }));
                    if (_initialized)
                    {
                        if (_startupRoutingReady is { } startup)
                            PublishAccountLocked(startup.Frame, "account/updated", startup.Scope);
                        _host._desktopReady.TrySetResult();
                    }
                    _startupRoutingReady = null;
                }
            }
            catch (Exception exception) when (IsManagedFailure(exception) || exception is OperationCanceledException)
            {
                var failure = exception switch
                {
                    NotSupportedException => "desktop.handshake.version-unverified",
                    OperationCanceledException => "desktop.handshake.timeout",
                    UnauthorizedAccessException => "desktop.handshake.authorization-unverified",
                    _ => "desktop.handshake.worker-unverified",
                };
                Volatile.Write(ref _host._desktopHandshakeFailure, failure);
                Offer(Error(id, "The selected App Server could not complete its verified handshake."));
            }
        }

        private bool TryBegin(string key, JsonElement id)
        {
            lock (_state)
            {
                if (!_initialized)
                {
                    Offer(Error(id, "Initialize the managed App Server connection first."));
                    return false;
                }
                if (_requests.ContainsKey(key)) throw new InvalidDataException("Desktop reused a pending request ID.");
                if (_requests.Count >= 64)
                {
                    Offer(Error(id, "The managed App Server request queue is full."));
                    return false;
                }
                _requests.Add(key, new(TaskCreationOptions.RunContinuationsAsynchronously));
                return true;
            }
        }

        private async Task DispatchAsync(JsonElement frame, string method, string key)
        {
            var id = Property(frame, "id");
            var parameters = Property(frame, "params");
            // Only the pinned, PID-verified Store App Server host owns the reserved internal request namespace.
            // A normal RPC, renderer route or in-process consumer cannot opt into credential-bearing replies.
            var qualifiedTokenHost = IsQualifiedAccountHost;
            var qualifiedRoutingHost = CanRouteWorkspaceRequirements;
            var internalAuth = IsInternalDesktopAuthRead(method, id, parameters);
            var internalRequirements = IsInternalDesktopRoutingRequirementsRead(method, id, parameters);
            var operation = method switch
            {
                "account/read" => Operation.AccountRead,
                "getAuthStatus" => internalAuth ? Operation.AuthTokenRead : Operation.AuthSummary,
                "configRequirements/read" when internalRequirements => Operation.RoutingRequirements,
                _ => Operation.None,
            };
            var sequence = operation != Operation.None && Log.IsEnabled() ? Interlocked.Increment(ref _nextAccountObservation) : 0;
            DesktopAccountPublication? account = null;
            try
            {
                CodexThreadBinding? routedOwner = null;
                var response = await _host.RouteAsync(method, parameters, null, null, _stop.Token,
                    owner => routedOwner = owner, _id, publication => account = publication, qualifiedTokenHost && internalAuth,
                    qualifiedRoutingHost && internalRequirements).ConfigureAwait(false);
                lock (_state)
                {
                    // Serialize the last owner check with the replacement notification, not just with the native RPC.
                    var owns = StillOwns(routedOwner);
                    var reply = owns ? WithId(response, id) : Error(id, "The chat's connection changed. Read its current owner before retrying.");
                    Offer(reply, account, id, Observe(reply, rejected: !owns));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception exception) when (IsManagedFailure(exception) || exception is ArgumentException or FormatException or OperationCanceledException)
            {
                var message = exception is CodexMultiplexerException managed ? managed.Message
                    : "The managed App Server could not verify the request for its owning profile.";
                var reply = Error(id, message);
                Offer(reply, observation: Observe(reply, rejected: true));
            }
            finally
            {
                lock (_state)
                {
                    if (_requests.Remove(key, out var finished)) finished.TrySetResult();
                }
            }

            Observation? Observe(JsonElement reply, bool rejected) => sequence == 0 ? null :
                Observation.Capture(sequence, operation,
                    operation == Operation.RoutingRequirements ? qualifiedRoutingHost : qualifiedTokenHost, reply, rejected);
        }

        private bool IsQualifiedAccountHost => _verifiedInstalledDesktop && _host._protocolVersion == "0.177.1";

        private bool CanRouteWorkspaceRequirements => _verifiedInstalledDesktop &&
            _host._protocolVersion is "0.177.1" or "0.177.4" or "0.179.0-alpha.5.1";

        private bool StillOwns(CodexThreadBinding? owner) => owner is null || _host.FindThreadOwner(owner.ThreadId) == owner;

        public void Publish(JsonElement frame, CodexThreadBinding? owner)
        {
            lock (_state)
            {
                if (_initialized && ReadString(frame, "method") is { } method && !_optOut.Contains(method) && StillOwns(owner))
                    Offer(frame);
            }
        }

        public void PublishAccount(JsonElement frame, string method, DesktopAccountPublication scope)
        {
            lock (_state)
            {
                if (_optOut.Contains(method)) return;
                if (_initialized) PublishAccountLocked(frame, method, scope);
                else if (_nativeInitialize is not null && method == "account/updated")
                {
                    // Native can report routing readiness immediately after its own handshake, before
                    // the Desktop initialize reply. Keep only that notification, not a synthetic snapshot.
                    if (ReadString(Property(frame, "params"), "reason") == "workspaceRoutingReady")
                        _startupRoutingReady = (frame.Clone(), scope);
                    else if (_startupRoutingReady?.Scope == scope) _startupRoutingReady = null;
                }
            }
        }

        private void PublishAccountLocked(JsonElement frame, string method, DesktopAccountPublication scope)
        {
            var observation = method == "account/updated" && Log.IsEnabled() ?
                Observation.Capture(Interlocked.Increment(ref _nextAccountObservation), Operation.AccountUpdated,
                    IsQualifiedAccountHost, frame) : (Observation?)null;
            Offer(frame, scope, observation: observation);
        }

        public bool TryOffer(Worker worker, ServerCall call, JsonElement frame)
        {
            lock (_state)
            {
                if (!_initialized || _offers.Count >= 64) return false;
                var id = $"managed:{_id:N}:{checked(++_nextOffer)}";
                if (!Offer(WithId(_host.ProjectLogicalFrame(frame, call.Thread), JsonSerializer.SerializeToElement(id)))) return false;
                call.FrontendId = id;
                _offers.Add(id, (worker, call));
                return true;
            }
        }

        private async Task ReplyAsync(JsonElement frame, JsonElement id)
        {
            if (id.ValueKind != JsonValueKind.String || id.GetString() is not { } key ||
                (Property(frame, "result").ValueKind != JsonValueKind.Undefined) ==
                (Property(frame, "error").ValueKind != JsonValueKind.Undefined)) return;
            (Worker Worker, ServerCall Call) offer;
            lock (_state)
            {
                if (!_offers.TryGetValue(key, out offer)) return;
            }
            await offer.Worker.SendApprovalAsync(offer.Call, frame, _stop.Token).ConfigureAwait(false);
        }

        public void Forget(ServerCall call)
        {
            lock (_state)
            {
                if (call.FrontendId is { } key) _offers.Remove(key);
            }
        }

        public void Resolve(ServerCall call, JsonElement frame)
        {
            lock (_state)
            {
                if (call.FrontendId is not { } key || !_offers.Remove(key) || _optOut.Contains("serverRequest/resolved")) return;
                var outbound = JsonNode.Parse(frame.GetRawText())!;
                outbound["params"]!["requestId"] = key;
                Offer(_host.ProjectLogicalFrame(JsonSerializer.SerializeToElement(outbound), call.Thread));
            }
        }

        private bool Offer(JsonElement frame, DesktopAccountPublication? account = null, JsonElement replyId = default,
            Observation? observation = null)
        {
            if (_stop.IsCancellationRequested)
            {
                ObservePublication(observation, account, Delivery.RejectedBeforeQueue);
                return false;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
            if (Interlocked.Add(ref _queuedBytes, bytes.Length) <= 32 * 1024 * 1024 &&
                _outbound.Writer.TryWrite(new(bytes, account, replyId, observation)))
                return true;
            Interlocked.Add(ref _queuedBytes, -bytes.Length);
            ObservePublication(observation, account, Delivery.RejectedBeforeQueue);
            _stop.Cancel();
            return false;
        }

        private async Task WriteAsync()
        {
            try
            {
                await foreach (var frame in _outbound.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(10));
                    var delivery = Delivery.Sent;
                    try
                    {
                        // A frame may wait behind pending thread traffic while the visible default changes.
                        var bytes = frame.Bytes;
                        if (frame.Account is { } scope && !_host.IsCurrentAccountPublication(scope))
                        {
                            delivery = Delivery.Superseded;
                            if (frame.ReplyId.ValueKind == JsonValueKind.Undefined) continue;
                            bytes = JsonSerializer.SerializeToUtf8Bytes(Error(frame.ReplyId, StaleAccountView));
                        }
                        await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, deadline.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        delivery = Delivery.SendFailed;
                        throw;
                    }
                    finally
                    {
                        Interlocked.Add(ref _queuedBytes, -frame.Bytes.Length);
                        ObservePublication(frame.Observation, frame.Account, delivery);
                    }
                }
            }
            catch (Exception exception) when (IsManagedFailure(exception) || exception is OperationCanceledException)
            {
                _stop.Cancel();
            }
        }

        private void ObservePublication(Observation? observation, DesktopAccountPublication? account, Delivery delivery)
        {
            if (observation is { } value)
                Log.Publication(Volatile.Read(ref _host._desktopConnections), value.Sequence, (int)value.Operation,
                    value.QualifiedHost, account?.Revision ?? 0, account?.Worker?.Generation ?? 0,
                    (int)value.Response, (int)delivery, (int)value.Mode, value.TokenPresent, value.AccountPresent, value.RoutingReady);
        }

        private sealed record OutboundFrame(byte[] Bytes, DesktopAccountPublication? Account, JsonElement ReplyId,
            Observation? Observation);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            (Worker Worker, ServerCall Call)[] offers;
            lock (_state) offers = _offers.Values.ToArray();
            await Task.WhenAll(offers.Select(offer => offer.Worker.SendApprovalAsync(offer.Call,
                Error(offer.Call.NativeId, "The owning Desktop disconnected before replying."), CancellationToken.None))).ConfigureAwait(false);
            _socket.Dispose();
            _stop.Dispose();
        }
    }
}

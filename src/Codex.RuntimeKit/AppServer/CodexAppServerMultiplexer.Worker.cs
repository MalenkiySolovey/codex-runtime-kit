using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Lifecycle;
using Codex.RuntimeKit.Lifecycle;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    private sealed class Worker : IAsyncDisposable
    {
        private readonly CodexAppServerMultiplexer _host;
        private readonly WebSocket _socket;
        private readonly CancellationTokenSource _stop = new();
        private readonly SemaphoreSlim _send = new(1, 1);
        private readonly object _state = new();
        private readonly Dictionary<int, Pending> _pending = [];
        private readonly Dictionary<Guid, Execution> _executions = [];
        private readonly Dictionary<Guid, ThreadState> _subscriptions = [];
        private readonly Dictionary<Guid, JsonElement> _startingThreads = [];
        private readonly Dictionary<string, ServerCall> _approvals = new(StringComparer.Ordinal);
        private readonly List<ForkAdmission> _uncertainForks = [];
        private readonly Task _receive;
        private readonly int _processId;
        private readonly DateTimeOffset _startedAt;
        private int _nextId = 1; // Initialize used the first request ID.
        private bool _connected = true;
        private bool _authorizationRejected;

        public Worker(CodexAppServerMultiplexer host, ICodexMultiplexerProcess native, WebSocket socket, JsonElement initialize,
            CodexProfileRevision revision, Guid id, long generation, CodexDesktopThreadScope scope, string providerId)
        {
            _host = host;
            _socket = socket;
            Native = native;
            _processId = native.ProcessId;
            _startedAt = native.StartedAt;
            Initialize = initialize;
            Revision = revision;
            Id = id;
            Generation = generation;
            Scope = scope;
            ProviderId = providerId;
            _receive = ReceiveAsync();
        }

        public ICodexMultiplexerProcess Native { get; }
        public CodexDesktopThreadScope Scope { get; }
        public JsonElement Initialize { get; }
        public CodexProfileRevision Revision { get; }
        public string ProviderId { get; }
        public Guid Id { get; }
        public long Generation { get; }
        public bool IsConnected { get { lock (_state) return _connected; } }
        public bool AuthorizationRejected { get { lock (_state) return _authorizationRejected; } }
        public bool CanRetire
        {
            get { lock (_state) return _connected && _pending.Count == 0 && _executions.Count == 0 && _approvals.Count == 0; }
        }

        public CodexMultiplexerWorkerStatus Status
        {
            get
            {
                lock (_state)
                    return new(Revision.ProfileId, Id, Generation, Revision.RevisionId, _processId, _startedAt,
                        _connected, _pending.Count, _executions.Count);
            }
        }

        public JsonElement? ReadLiveStatus(Guid thread)
        {
            lock (_state) return _connected && _subscriptions.TryGetValue(thread, out var state) ? state.Status : null;
        }

        public bool IsSubscribed(Guid thread)
        {
            lock (_state) return _subscriptions.ContainsKey(thread);
        }

        public bool HasThreadWork(Guid thread)
        {
            lock (_state)
                return _executions.ContainsKey(thread) || _pending.Values.Any(pending => pending.Thread == thread) ||
                    _approvals.Values.Any(call => call.Thread == thread) || _uncertainForks.Any(fork => fork.Thread == thread);
        }

        public CodexMultiplexerExecutionStatus? DescribeExecution(Guid thread)
        {
            lock (_state)
            {
                if (!_executions.TryGetValue(thread, out var execution)) return null;
                var binding = execution.Writer.Binding;
                return new(thread, Revision.ProfileId, binding.WorkerId, binding.WorkerGeneration, execution.ExecutionId,
                    binding.Revision.RevisionId, execution.TurnId, !_connected || execution.ResponseUncertain);
            }
        }

        public Guid[] SnapshotSubscriptions()
        {
            lock (_state) return _subscriptions.Keys.ToArray();
        }

        public async Task<Task<JsonElement>> SendRequestAsync(string method, JsonObject parameters, Guid? thread,
            CodexRpcScope scope, CodexRevisionExecutionLease? revision, CancellationToken cancellationToken, ForkAdmission? fork = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlyMemory<byte> packet;
            Pending pending;
            lock (_state)
            {
                if (!_connected) throw new CodexMultiplexerException("The owning App Server is disconnected.", true);
                if (_authorizationRejected && (CodexDesktopThreadScope.IsExecutionBoundary(method) ||
                    scope is CodexRpcScope.Profile or CodexRpcScope.ScheduledWork))
                    throw new CodexMultiplexerException(CodexNativeChatGptAccount.RejectedMessage);
                if (_pending.Count >= 64)
                    throw new CodexMultiplexerException("The owning App Server has too many pending operations.");
                if (method is "thread/start" or "thread/resume" or "thread/fork" && _subscriptions.Count >= 256 &&
                    (thread is not { } target || !_subscriptions.ContainsKey(target)))
                    throw new CodexMultiplexerException("Close a native thread subscription before preparing another one.");
                if (method is "thread/unsubscribe" or "thread/archive" && thread is { } closing && _executions.ContainsKey(closing))
                    throw new CodexMultiplexerException("The owning App Server still has work for this thread.");

                if (scope == CodexRpcScope.ActiveTurn)
                {
                    var expected = parameters[method == "turn/steer" ? "expectedTurnId" : "turnId"]?.GetValue<string>();
                    if (expected is null || thread is not { } targetThread ||
                        !_executions.TryGetValue(targetThread, out var active) || active.Terminal || active.TurnId != expected)
                        throw new CodexMultiplexerException("The supplied turn is no longer the active execution for this thread.");
                }

                Execution? execution = null;
                var reserved = false;
                if (scope is CodexRpcScope.StartTurn or CodexRpcScope.ScheduledWork)
                {
                    if (thread is not { } threadId)
                        throw new CodexMultiplexerException("The execution requires a native thread.");
                    if (_executions.TryGetValue(threadId, out execution))
                    {
                        if (scope == CodexRpcScope.StartTurn || execution.ResponseUncertain)
                            throw new CodexMultiplexerException("The owning worker already has work or an uncertain outcome for this thread.");
                    }
                    else if (revision is null)
                        throw new CodexMultiplexerException("The owning worker already has work or an uncertain outcome for this thread.");
                    else
                    {
                        execution = new(_host._bindings.AcquireTurn(threadId, Revision.ProfileId, revision.Revision,
                            Revision.RevisionId, Id, Guid.NewGuid(), Generation), revision, scope == CodexRpcScope.ScheduledWork);
                        reserved = true;
                    }
                }

                try
                {
                    var id = checked(++_nextId);
                    var frame = JsonSerializer.SerializeToElement(new { id, method, @params = parameters });
                    if (fork is null && !Scope.TryAdmit(frame))
                        throw new CodexMultiplexerException("The request is outside the bound profile, model, or effective configuration.");
                    var payload = JsonSerializer.SerializeToUtf8Bytes(frame);
                    packet = fork is null ? Scope.PrepareNativeRequest(frame, payload) : payload;
                    pending = new(method, thread, execution, reserved ? null : revision, fork, scope);
                    if (execution is not null)
                    {
                        if (scope == CodexRpcScope.ScheduledWork) execution.ScheduledWork = true;
                        execution.PendingOperations++;
                        execution.Stamp++;
                        if (reserved) _executions.Add(thread!.Value, execution);
                    }
                    _pending.Add(id, pending);
                }
                catch
                {
                    if (reserved) execution?.Dispose();
                    throw;
                }
            }

            try { await SendAsync(packet, _stop.Token).ConfigureAwait(false); }
            catch (Exception exception) when (IsManagedFailure(exception) || exception is OperationCanceledException)
            {
                // A failed send is ambiguous. Keep the writer and revision lease until confirmed process exit.
                _socket.Abort();
                MarkDisconnected();
            }
            return pending.Completion.Task;
        }

        private async Task SendAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await _send.WaitAsync(timeout.Token).ConfigureAwait(false);
            try { await _socket.SendAsync(packet, WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false); }
            finally { _send.Release(); }
        }

        private async Task ReceiveAsync()
        {
            try
            {
                using var buffer = new MemoryStream();
                while (await CodexNativeSocketMessage.ReadAsync(_socket, buffer, _stop.Token).ConfigureAwait(false) is { } packet)
                {
                    using var document = JsonDocument.Parse(packet);
                    var frame = document.RootElement;
                    if (ReadString(frame, "method") is { } method)
                        await ReceiveEventAsync(method, frame, packet).ConfigureAwait(false);
                    else
                        ReceiveResponse(frame, packet);
                }
            }
            catch (Exception exception) when (IsManagedFailure(exception) || exception is OperationCanceledException or FormatException or ArgumentException)
            {
                // Pending requests get a scoped uncertainty error. Other worker links and the Desktop stay up.
            }
            finally
            {
                MarkDisconnected();
                _socket.Abort();
            }
        }

        private void ReceiveResponse(JsonElement frame, ReadOnlyMemory<byte> packet)
        {
            if (Property(frame, "id") is not { ValueKind: JsonValueKind.Number } number || !number.TryGetInt32(out var id))
                return;
            Pending? pending = null;
            try
            {
                lock (_state)
                {
                    if (!_connected || !_pending.Remove(id, out pending)) return;
                    var result = Property(frame, "result");
                    if ((result.ValueKind != JsonValueKind.Undefined) == (Property(frame, "error").ValueKind != JsonValueKind.Undefined))
                        throw new InvalidDataException("Malformed native response.");
                    if (pending.Method is "thread/read" or "thread/resume" && result.ValueKind != JsonValueKind.Undefined &&
                        ReadThreadId(result) != pending.Thread)
                        throw new InvalidDataException("The native server returned another thread.");

                    if (pending.Fork is { } fork && result.ValueKind != JsonValueKind.Undefined)
                        CommitFork(fork, result);
                    else
                        Scope.InspectNativeFrame(frame, packet, setSubscription: SetSubscription);
                    if (ReadThreadId(result) is { } thread && _subscriptions.TryGetValue(thread, out var state))
                    {
                        RecordStatus(state, Property(Property(result, "thread"), "status"));
                        if (_startingThreads.Remove(thread, out var started)) _host.PublishThread(this, started);
                    }
                    if (pending.Execution is { } execution)
                    {
                        execution.PendingOperations--;
                        execution.Stamp++;
                        execution.ResponseUncertain |= result.ValueKind == JsonValueKind.Undefined;
                        var turn = Property(result, "turn");
                        if (ReadString(turn, "id") is { } turnId) MatchTurn(execution, turnId, pending.Scope == CodexRpcScope.ScheduledWork);
                        if (IsTerminal(turn)) execution.Terminal = true;
                        UpdateExecution(execution);
                    }
                    if (pending.Method is "thread/start" or "thread/fork" && !_pending.Values.Any(x => x.Method is "thread/start" or "thread/fork"))
                        _startingThreads.Clear();
                }
                pending.Completion.TrySetResult(frame.Clone());
            }
            catch
            {
                pending?.Completion.TrySetException(new CodexMultiplexerException("The native reply could not be verified.", true));
                throw;
            }
            finally
            {
                pending?.Revision?.Dispose();
                pending?.Fork?.Writer.Dispose();
                if (pending is not null && CanRetire) _host.SignalIdleBoundary(Revision.ProfileId);
            }
        }

        private void CommitFork(ForkAdmission fork, JsonElement result)
        {
            var thread = Property(result, "thread");
            if (ReadGuid(thread, "id") is not { } created || created == fork.Thread ||
                ReadString(thread, "modelProvider") != ProviderId ||
                ReadString(thread, "path") is not { } path || !File.Exists(_host._workspace.ResolveRolloutPath(path)) ||
                _host._bindings.Find(created) is not null)
                throw new InvalidDataException("The native server did not confirm a distinct, durable fork on the requested route.");
            _host._bindings.BindNativeMigration(created, Revision, fork.Thread, fork.Source);
            SetSubscription(created, true);
        }

        private async Task ReceiveEventAsync(string method, JsonElement frame, ReadOnlyMemory<byte> packet)
        {
            var parameters = Property(frame, "params");
            var thread = ReadThreadId(parameters);
            var id = Property(frame, "id");
            if (id.ValueKind != JsonValueKind.Undefined)
            {
                if (RequestKey(id) is not { } key) throw new InvalidDataException("Invalid native request ID.");
                if (method == CodexNativeChatGptAccount.RefreshMethod)
                {
                    lock (_state) _authorizationRejected = true;
                    await SendAsync(CodexNativeChatGptAccount.RejectRefresh(id), _stop.Token).ConfigureAwait(false);
                    return;
                }
                if (!TryOfferApproval(method, frame, parameters, thread, id, key))
                    await SendAsync(JsonSerializer.SerializeToUtf8Bytes(Error(id,
                        "The native request has no verified interactive owner.")), _stop.Token).ConfigureAwait(false);
                return;
            }

            if (method == "serverRequest/resolved")
            {
                ResolveApproval(parameters, thread, frame);
                return;
            }
            if (thread is not { } threadId || !IsThreadNotification(method)) return;
            lock (_state)
            {
                if (!_connected) return;
                if (!_subscriptions.TryGetValue(threadId, out var state))
                {
                    if (method == "thread/started" && packet.Length <= 64 * 1024 && _startingThreads.Count < 32 &&
                        _pending.Values.Any(x => x.Method is "thread/start" or "thread/fork")) _startingThreads.TryAdd(threadId, frame.Clone());
                    return;
                }

                if (Scope.InspectNativeFrame(frame, packet, setSubscription: SetSubscription) is null) return;
                if (method == "thread/status/changed") RecordStatus(state, Property(parameters, "status"));
                var turn = Property(parameters, "turn");
                var turnId = ReadString(turn, "id") ?? ReadString(parameters, "turnId");
                if (_executions.TryGetValue(threadId, out var active))
                {
                    if (method is "thread/goal/updated" or "thread/queue/changed") active.ScheduledWork = true;
                    if (turnId is not null)
                    {
                        var startsNewTurn = method == "turn/started" && active.ScheduledWork && active.Terminal && turnId != state.LastTurn;
                        if (active.TurnId is { } current && turnId != current && !startsNewTurn) return;
                        if (active.TurnId is null && (method != "turn/started" || turnId == state.LastTurn))
                        {
                            if (method != "thread/goal/updated") return;
                        }
                        else MatchTurn(active, turnId, startsNewTurn);
                        if (method == "turn/completed")
                        {
                            if (!IsTerminal(turn) || active.Terminal) return;
                            active.Terminal = true;
                            state.LastTurn = turnId;
                            active.Stamp++;
                        }
                    }
                    if (method is "thread/status/changed" or "thread/goal/cleared" or "thread/goal/updated" or "thread/queue/changed")
                        active.Stamp++;
                    UpdateExecution(active);
                }
                else if (turnId is not null && (turnId != state.LastTurn || method is "turn/started" or "turn/completed")) return;
                _host.PublishThread(this, frame);
            }
        }

        private bool TryOfferApproval(string method, JsonElement frame, JsonElement parameters, Guid? thread, JsonElement id, string key)
        {
            if (!IsInteractiveRequest(method) || thread is not { } threadId) return false;
            lock (_state)
            {
                if (!_connected || !_executions.TryGetValue(threadId, out var active) || active.Terminal ||
                    ReadString(parameters, "turnId") is { } turnId && active.TurnId != turnId) return false;
                if (_approvals.ContainsKey(key))
                    throw new InvalidDataException("The native App Server reused an unresolved request ID.");
                if (_approvals.Count >= 32 || Volatile.Read(ref _host._desktop) is not { } desktop) return false;
                var call = new ServerCall(threadId, key, id.Clone(), desktop);
                if (!desktop.TryOffer(this, call, frame)) return false;
                _approvals.Add(key, call);
                return true;
            }
        }

        public async Task<bool> SendApprovalAsync(ServerCall call, JsonElement frame, CancellationToken cancellationToken)
        {
            lock (_state)
            {
                if (!_connected || _approvals.GetValueOrDefault(call.NativeKey) != call || call.Replied ||
                    !_executions.TryGetValue(call.Thread, out var active) || active.Terminal) return false;
                call.Replied = true;
            }
            try
            {
                await SendAsync(JsonSerializer.SerializeToUtf8Bytes(WithId(frame, call.NativeId)), cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (Exception exception) when (IsManagedFailure(exception) || exception is OperationCanceledException)
            {
                _socket.Abort();
                MarkDisconnected();
                return false;
            }
        }

        private void ResolveApproval(JsonElement parameters, Guid? thread, JsonElement frame)
        {
            if (RequestKey(Property(parameters, "requestId")) is not { } key) return;
            lock (_state)
            {
                if (!_approvals.TryGetValue(key, out var call) || call.Thread != thread) return;
                _approvals.Remove(key);
                call.Desktop.Resolve(call, frame);
                if (_executions.TryGetValue(call.Thread, out var execution)) UpdateExecution(execution);
            }
        }

        private void SetSubscription(Guid thread, bool subscribed)
        {
            if (subscribed) _subscriptions.TryAdd(thread, new());
            else _subscriptions.Remove(thread);
        }

        private static void RecordStatus(ThreadState state, JsonElement status)
        {
            if (ReadString(status, "type") is "active" or "idle" or "systemError" or "notLoaded")
                state.Status = status.Clone();
        }

        private static void MatchTurn(Execution execution, string id, bool startsNext = false)
        {
            if (execution.TurnId == id) return;
            if (execution.TurnId is not null)
            {
                if (!startsNext || !execution.Terminal)
                    throw new InvalidDataException("The native worker reported inconsistent turn ownership.");
                execution.ExecutionId = Guid.NewGuid();
            }
            execution.TurnId = id;
            execution.Terminal = false;
            execution.Stamp++;
        }

        private void UpdateExecution(Execution execution)
        {
            var thread = execution.Writer.Binding.Thread.ThreadId;
            if (execution.PendingOperations != 0 || _approvals.Values.Any(call => call.Thread == thread)) return;
            if (!execution.Terminal && !execution.ResponseUncertain) return;
            if (execution.ScheduledWork || execution.ResponseUncertain)
            {
                if (execution.Reconciling is not null) return;
                execution.Reconciling = execution.Stamp;
                _host.ReconcileExecution(this, thread, execution.Stamp);
                return;
            }
            ReleaseExecution(thread, execution);
        }

        private void ReleaseExecution(Guid thread, Execution execution)
        {
            _executions.Remove(thread);
            if (_subscriptions.TryGetValue(thread, out var state)) state.LastTurn = execution.TurnId;
            execution.Dispose();
            _host.SignalIdleBoundary(Revision.ProfileId);
        }

        public bool TryReadReconciliation(Guid thread, long stamp, out string? turnId, out bool scheduled)
        {
            lock (_state)
            {
                if (_connected && _executions.TryGetValue(thread, out var execution) && execution.Stamp == stamp)
                {
                    turnId = execution.TurnId;
                    scheduled = execution.ScheduledWork;
                    return true;
                }
                turnId = null;
                scheduled = false;
                return false;
            }
        }

        public void ConfirmIdle(Guid thread, long stamp)
        {
            lock (_state)
            {
                if (_connected && _executions.TryGetValue(thread, out var execution) && execution.Stamp == stamp &&
                    execution.PendingOperations == 0 && !_approvals.Values.Any(call => call.Thread == thread))
                    ReleaseExecution(thread, execution);
            }
        }

        public void FinishReconciliation(Guid thread, long stamp)
        {
            lock (_state)
            {
                if (!_connected || !_executions.TryGetValue(thread, out var execution) || execution.Reconciling != stamp) return;
                execution.Reconciling = null;
                if (execution.Stamp != stamp) UpdateExecution(execution);
            }
        }

        private void MarkDisconnected()
        {
            lock (_state)
            {
                if (!_connected) return;
                _connected = false;
                foreach (var request in _pending.Values)
                {
                    request.Revision?.Dispose();
                    if (request.Fork is { } fork) _uncertainForks.Add(fork);
                    request.Completion.TrySetException(new CodexMultiplexerException(
                        "The owning App Server disconnected before confirming the operation.", true));
                }
                _pending.Clear();
                _startingThreads.Clear();
                foreach (var call in _approvals.Values) call.Desktop.Forget(call);
                _approvals.Clear();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _socket.Abort();
            await _receive.ConfigureAwait(false);
            await Native.DisposeAsync().ConfigureAwait(false);
            lock (_state)
            {
                foreach (var execution in _executions.Values) execution.Dispose();
                _executions.Clear();
                foreach (var fork in _uncertainForks) fork.Writer.Dispose();
                _uncertainForks.Clear();
                Scope.Dispose();
            }
            _socket.Dispose();
            _stop.Dispose();
        }

        private sealed record Pending(string Method, Guid? Thread, Execution? Execution, CodexRevisionExecutionLease? Revision,
            ForkAdmission? Fork, CodexRpcScope Scope)
        {
            public TaskCompletionSource<JsonElement> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class ThreadState
        {
            public JsonElement? Status;
            public string? LastTurn;
        }

        private sealed class Execution(CodexTurnLease writer, CodexRevisionExecutionLease revision, bool scheduled) : IDisposable
        {
            public CodexTurnLease Writer { get; } = writer;
            public Guid ExecutionId = writer.Binding.ExecutionId;
            public string? TurnId;
            public bool Terminal = scheduled;
            public bool ScheduledWork = scheduled;
            public int PendingOperations;
            public long Stamp;
            public long? Reconciling;
            public bool ResponseUncertain;

            public void Dispose()
            {
                Writer.Dispose();
                revision.Dispose();
            }
        }
    }

    private sealed record ServerCall(Guid Thread, string NativeKey, JsonElement NativeId, DesktopClient Desktop)
    {
        public string? FrontendId { get; set; }
        public bool Replied { get; set; }
    }
}

using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Discovery;
using Codex.RuntimeKit.Desktop.Lifecycle;
using Codex.RuntimeKit.Lifecycle;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

/// <summary>One concrete connection and the host callbacks that verify its current source and authorization.</summary>
public sealed record CodexMultiplexerProfile(CodexProfileRevision InitialRevision, Func<CodexProfileRevision> PrepareRevision)
{
    public CodexProfileFiles? Files { get; init; }
    public Func<CodexProfileRevision, ICodexAppServerRequests, CancellationToken, Task>? BindAuthorizationAsync { get; init; }
    public Guid ProfileId => InitialRevision.ProfileId;
}

public sealed record CodexMultiplexerWorkerStatus(Guid ProfileId, Guid WorkerId, long Generation,
    string RevisionId, int ProcessId, DateTimeOffset StartedAt, bool Connected, int PendingRequests, int ActiveExecutions);

public sealed record CodexMultiplexerExecutionStatus(Guid ThreadId, Guid ProfileId, Guid WorkerId, long WorkerGeneration,
    Guid ExecutionId, string RevisionId, string? NativeTurnId, bool OutcomeUncertain);

public sealed record CodexMultiplexerDesktopStatus(Guid? ConnectionId, bool Initialized, string? HandshakeFailure,
    int AcceptedConnections);

/// <summary>Routes one native workspace to independently verified App Server workers.</summary>
public sealed partial class CodexAppServerMultiplexer : IAsyncDisposable
{
    private static readonly JsonElement ConsumerInitialize = JsonSerializer.SerializeToElement(new
    {
        clientInfo = new { name = "codex_runtime_kit", version = "1" },
        capabilities = new { experimentalApi = true },
    });

    private readonly CodexManagedWorkspace _workspace;
    private readonly CodexThreadBindings _bindings;
    private readonly CodexProfileRevisionStore _store;
    private readonly string _project;
    private readonly string _privateDirectory;
    private readonly Func<CodexMultiplexerProfile, CodexProfileRevision, string, CancellationToken,
        Task<ICodexMultiplexerProcess>> _startProcess;
    private readonly ConcurrentDictionary<Guid, ProfileEntry> _profiles;
    private readonly SemaphoreSlim _capacity;
    private readonly SemaphoreSlim _admissions = new(96, 96);
    private readonly FileStream _workspaceLease;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _selection = new();
    private readonly Dictionary<string, ModelCursor> _modelCursors = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _desktopReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Guid _defaultProfile;
    private HashSet<Guid> _enabledProfiles;
    private Guid? _desktopThread;
    private Guid? _desktopDraftProfile;
    private long _desktopViewRevision;
    private long _accountViewRevision;
    private DesktopClient? _desktop;
    private int _disposed;
    private int _desktopConnections;
    private string? _desktopHandshakeFailure;

    /// <summary>Creates a lazy pool for the verified installed Desktop contract. No worker is started by this constructor.</summary>
    public CodexAppServerMultiplexer(CodexDesktopInstallation installation, CodexManagedWorkspace workspace,
        CodexProfileRevisionStore store, IEnumerable<CodexMultiplexerProfile> profiles, Guid defaultProfileId,
        string project, string privateDirectory, IAppServerProcessLifecycleObserver? observer = null, int workerCapacity = 8)
        : this(installation, workspace, store, profiles.Select(CodexMultiplexerRegistration.FromPrepared),
            defaultProfileId, project, privateDirectory, observer, workerCapacity)
    {
    }

    public CodexAppServerMultiplexer(CodexDesktopInstallation installation, CodexManagedWorkspace workspace,
        CodexProfileRevisionStore store, IEnumerable<CodexMultiplexerRegistration> profiles, Guid? defaultProfileId,
        string project, string privateDirectory, IAppServerProcessLifecycleObserver? observer = null, int workerCapacity = 8)
        : this(workspace, store, profiles, defaultProfileId, project, privateDirectory,
            CreateNativeStarter(installation, workspace, store, project, observer), workerCapacity)
    {
        _startWorkspaceReader = CreateWorkspaceReaderStarter(installation, workspace, project, observer);
    }

    internal CodexAppServerMultiplexer(CodexManagedWorkspace workspace, CodexProfileRevisionStore store,
        IEnumerable<CodexMultiplexerProfile> profiles, Guid defaultProfileId, string project, string privateDirectory,
        Func<CodexMultiplexerProfile, CodexProfileRevision, string, CancellationToken, Task<ICodexMultiplexerProcess>> startProcess,
        int workerCapacity)
        : this(workspace, store, profiles.Select(CodexMultiplexerRegistration.FromPrepared), defaultProfileId,
            project, privateDirectory, startProcess, workerCapacity)
    {
    }

    internal CodexAppServerMultiplexer(CodexManagedWorkspace workspace, CodexProfileRevisionStore store,
        IEnumerable<CodexMultiplexerRegistration> profiles, Guid? defaultProfileId, string project, string privateDirectory,
        Func<CodexMultiplexerProfile, CodexProfileRevision, string, CancellationToken, Task<ICodexMultiplexerProcess>> startProcess,
        int workerCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workerCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(workerCapacity, 32);
        CodexProfileFiles.ValidateLocalPath(project);
        CodexProfileFiles.ValidateLocalPath(privateDirectory);
        _workspace = workspace;
        _bindings = new(workspace);
        _store = store;
        _project = Path.GetFullPath(project);
        _privateDirectory = Path.GetFullPath(privateDirectory);
        _startProcess = startProcess;
        _capacity = new(workerCapacity, workerCapacity);
        var index = IndexRegistrations(profiles);
        _profiles = new(index.Select(pair => KeyValuePair.Create(pair.Key, new ProfileEntry(this, pair.Value))));
        _enabledProfiles = index.Values.Where(entry => entry.Enabled).Select(entry => entry.ProfileId).ToHashSet();
        if (defaultProfileId is { } initial && !_enabledProfiles.Contains(initial))
            throw new CodexMultiplexerException("The selected default connection is unavailable.");
        _defaultProfile = defaultProfileId ?? Guid.Empty;
        _workspaceLease = workspace.AcquireManagedBackendLease(exclusive: true);
        _drainTask = DrainProfilesAsync();
    }

    private static Func<CodexMultiplexerProfile, CodexProfileRevision, string, CancellationToken, Task<ICodexMultiplexerProcess>>
        CreateNativeStarter(CodexDesktopInstallation installation, CodexManagedWorkspace workspace,
            CodexProfileRevisionStore store, string project, IAppServerProcessLifecycleObserver? observer)
    {
        if (!CodexManagedDesktopBackend.Supports(installation) || !new CodexDesktopDiscovery().IsVerifiedInstallation(installation))
            throw new NotSupportedException("The installed Desktop has no qualified multi-provider App Server contract.");
        var executable = Path.Combine(Path.GetDirectoryName(installation.ExecutablePath)!, "resources", "codex.exe");
        return async (profile, revision, directory, token) => await CodexVerifiedNativeWorker.StartAsync(executable,
            workspace, store, revision, project, directory, observer, profile.BindAuthorizationAsync, token).ConfigureAwait(false);
    }

    public IReadOnlyList<Guid> ListProfiles()
    {
        lock (_selection) return _enabledProfiles.ToArray();
    }

    public Guid DefaultProfileId
    {
        get { lock (_selection) return _defaultProfile; }
    }

    public void SetDefaultProfile(Guid profileId) => SetDefaultProfile(profileId, expectedRevision: null, persist: null);

    /// <summary>Sets the host-verified context for unscoped profile reads from Desktop. Null selects the global view.</summary>
    public void SetDesktopThread(Guid? threadId)
    {
        if (threadId is { } id && _bindings.Find(id) is null)
            throw new CodexMultiplexerException("The selected thread has no verified connection.");
        lock (_selection)
        {
            if (_desktopThread == threadId && _desktopDraftProfile is null) return;
            _desktopThread = threadId;
            _desktopDraftProfile = null;
            _desktopViewRevision++;
        }
    }

    /// <summary>Updates the owned Desktop's explicit composer scope. A draft can be pinned before it has a native ID.</summary>
    public void SetDesktopComposer(Guid connectionId, long admissionRevision, Guid? threadId, Guid? draftProfileId)
    {
        lock (_selection)
        {
            VerifyMembershipRevision(admissionRevision);
            if (Volatile.Read(ref _desktop) is not { Initialized: true } client || client.Id != connectionId)
                throw new CodexMultiplexerException("The selected Desktop connection is no longer active.");
            if (threadId is { } thread && (draftProfileId is not null || _bindings.Find(thread) is null))
                throw new CodexMultiplexerException("The selected chat has no verified owner.");
            if (draftProfileId is { } profile) RequireEnabled(profile);
            if (_desktopThread == threadId && _desktopDraftProfile == draftProfileId) return;
            _desktopThread = threadId;
            _desktopDraftProfile = draftProfileId;
            _desktopViewRevision++;
        }
    }

    public CodexProfileRevisionStatus? ReadRevisionStatus(Guid profileId) =>
        _profiles.TryGetValue(profileId, out var entry) && entry.RevisionStatus is not null ? GetRevision(profileId) : null;

    public CodexThreadBinding? FindThreadOwner(Guid threadId) => _bindings.Find(threadId);

    public CodexProfileRevisionStatus GetRevision(Guid profileId)
    {
        var entry = GetProfile(profileId);
        var status = entry.RevisionStatus ??
            throw new CodexMultiplexerException("The selected connection has not been opened yet.");
        if (Volatile.Read(ref entry.Worker) is { } worker)
        {
            if (worker.AuthorizationRejected) return status with { State = CodexProfileRevisionState.BindingChanged };
            if (!worker.IsConnected) return status with { State = CodexProfileRevisionState.RuntimeUnverified };
        }
        return status;
    }

    public CodexProfileFiles? GetProfileFiles(Guid profileId) => GetProfile(profileId).Files;

    public CodexMultiplexerExecutionStatus? GetExecution(Guid threadId) =>
        _bindings.Find(threadId) is { } binding && _profiles.TryGetValue(binding.ProfileId, out var entry)
            ? Volatile.Read(ref entry.Worker)?.DescribeExecution(threadId) : null;

    public IReadOnlyList<CodexMultiplexerWorkerStatus> GetWorkers() =>
        _profiles.Values.Select(entry => Volatile.Read(ref entry.Worker)).OfType<Worker>().Select(worker => worker.Status).ToArray();

    public Task WaitForDesktopAsync(CancellationToken cancellationToken = default) => _desktopReady.Task.WaitAsync(cancellationToken);

    public CodexMultiplexerDesktopStatus GetDesktopStatus()
    {
        var client = Volatile.Read(ref _desktop);
        return new(client?.Id, client?.Initialized == true, Volatile.Read(ref _desktopHandshakeFailure),
            Volatile.Read(ref _desktopConnections));
    }

    /// <summary>Releases capacity after a verified idle boundary or the exit of a failed worker.</summary>
    public async Task StopIdleProfileAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        var entry = GetProfile(profileId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        await entry.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            if (entry.Worker is not { } worker)
            {
                await ReleaseWarmProcessAsync(entry).ConfigureAwait(false);
                return;
            }
            if (!worker.Native.HasExited && !await VerifyIdleAsync(worker, lifetime.Token).ConfigureAwait(false))
                throw new CodexMultiplexerException("The owning App Server has work or its state is unverified.");
            await RetireWorkerAsync(entry).ConfigureAwait(false);
            if (entry.RevisionStatus is not null) entry.Revisions.PermitRevalidationAfterOwnedExit();
        }
        finally { entry.Gate.Release(); }
    }

    /// <summary>Stops a disconnected, still-owned worker before admitting any further execution on that profile.</summary>
    public async Task RecoverDisconnectedProfileAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        var entry = GetProfile(profileId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        await entry.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            if (entry.Worker is { IsConnected: true })
                throw new CodexMultiplexerException("The owning App Server is still connected.");
            await RetireWorkerAsync(entry).ConfigureAwait(false);
            if (entry.RevisionStatus is not null) entry.Revisions.PermitRevalidationAfterOwnedExit();
        }
        finally { entry.Gate.Release(); }
    }

    /// <summary>Calls a classified native method through the same admission path as Desktop.</summary>
    public async Task<JsonElement> RequestAsync(string method, JsonElement parameters = default,
        Guid? profileId = null, Guid? contextThreadId = null, CancellationToken cancellationToken = default)
    {
        var response = await RouteAsync(method, parameters, profileId, contextThreadId, false, cancellationToken).ConfigureAwait(false);
        if (Property(response, "error") is { ValueKind: JsonValueKind.Object } error)
            throw new CodexAppServerRpcException(ReadString(error, "message") ?? "The native App Server rejected the operation.",
                Property(error, "code") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var code) ? code : null,
                error.TryGetProperty("data", out var data) ? data : null);
        return response.GetProperty("result");
    }

    private async Task<JsonElement> RouteAsync(string method, JsonElement parameters, Guid? explicitProfile, Guid? contextThread,
        bool fromDesktop, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_admissions.Wait(0)) throw new CodexMultiplexerException("The managed App Server request queue is full.");
        try { return await AdmitAsync(method, parameters, explicitProfile, contextThread, fromDesktop, cancellationToken).ConfigureAwait(false); }
        finally { _admissions.Release(); }
    }

    private async Task<JsonElement> AdmitAsync(string method, JsonElement parameters, Guid? explicitProfile, Guid? contextThread,
        bool fromDesktop, CancellationToken cancellationToken)
    {
        if (fromDesktop && method == "config/batchWrite")
            return await ApplyDesktopDefaultsAsync(parameters, cancellationToken).ConfigureAwait(false);
        var scope = Classify(method);
        var thread = ReadGuid(parameters, "threadId");
        var request = PrepareParameters(method, parameters);
        var view = fromDesktop ? GetDesktopView() : default;
        if (method == "thread/loaded/list")
            return await ListLoadedThreadsAsync(parameters, explicitProfile, cancellationToken).ConfigureAwait(false);
        if (explicitProfile is null && ShouldUseWorkspaceReader(method, parameters, scope, thread, contextThread, fromDesktop))
            return await ReadWorkspaceAsync(method, request, thread, cancellationToken).ConfigureAwait(false);
        ProfileEntry entry;
        switch (scope)
        {
            case CodexRpcScope.Workspace:
                entry = ResolveWorkspaceReader(method, parameters);
                break;
            case CodexRpcScope.NewThread:
                entry = GetProfile(explicitProfile ?? (fromDesktop ? view.DraftProfile ?? view.DefaultProfile : DefaultProfileId));
                break;
            case CodexRpcScope.Profile:
                entry = ResolveView(method, explicitProfile, ref contextThread, fromDesktop, view);
                break;
            case CodexRpcScope.ThreadRead:
            case CodexRpcScope.Thread:
            case CodexRpcScope.StartTurn:
            case CodexRpcScope.ActiveTurn:
            case CodexRpcScope.ScheduledWork:
                if (thread is not { } id) throw new CodexMultiplexerException("A native thread ID is required.");
                var binding = _bindings.Find(id);
                if (binding is null && method != "thread/read")
                    throw new CodexMultiplexerException("The thread has unknown ownership and is read-only.");
                entry = GetProfile(binding?.ProfileId ?? DefaultProfileId);
                break;
            default:
                throw new CodexMultiplexerException("This method has no verified scope on the managed App Server.");
        }

        if (explicitProfile is { } selected && entry.Id != selected)
            throw new CodexMultiplexerException("The requested connection does not own this operation.");

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        Task<JsonElement> pending;
        Worker? responder = null;
        await entry.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            if (fromDesktop && scope is CodexRpcScope.NewThread or CodexRpcScope.Profile)
                VerifyDesktopView(method, view);
            var enabled = IsProfileEnabled(entry.Id);
            if (!enabled &&
                (entry.Worker is not { IsConnected: true } ||
                    method is not ("turn/interrupt" or "thread/read" or "thread/turns/list" or "thread/items/list" or
                        "thread/items/read" or "thread/goal/get" or "thread/queue/list" or "thread/queue/delete" or "thread/unsubscribe")))
                throw new CodexMultiplexerException("The chat's connection is disabled. Choose an enabled connection for new work.");
            if (entry.Worker is { IsConnected: false } dead && dead.Native.HasExited)
            {
                await RetireWorkerAsync(entry).ConfigureAwait(false);
                entry.Revisions.PermitRevalidationAfterOwnedExit();
            }
            if (CodexDesktopThreadScope.IsExecutionBoundary(method) || scope == CodexRpcScope.ScheduledWork)
                _workspace.ValidateCredentialStorage();
            if (scope == CodexRpcScope.ActiveTurn)
            {
                var pinned = entry.Worker ?? throw new CodexMultiplexerException("The bound execution is not connected.");
                pending = await pinned.SendRequestAsync(method, request, thread, scope, null, lifetime.Token).ConfigureAwait(false);
            }
            else
            {
                await entry.PrepareAsync(lifetime.Token).ConfigureAwait(false);
                var preparation = enabled && ((CodexDesktopThreadScope.IsExecutionBoundary(method) &&
                    !(method == "thread/resume" && thread is { } open && entry.Worker?.IsSubscribed(open) == true)) ||
                    (scope == CodexRpcScope.ScheduledWork && thread is { } work && entry.Worker?.DescribeExecution(work) is null));
                CodexRevisionExecutionLease? revisionLease = null;
                try
                {
                    if (preparation)
                        revisionLease = await entry.Revisions.AcquireExecutionAsync(lifetime.Token).ConfigureAwait(false);
                    else if (scope == CodexRpcScope.Profile)
                        await entry.Revisions.ObserveAsync(lifetime.Token).ConfigureAwait(false);
                    if (scope == CodexRpcScope.Profile && entry.Revisions.Status.State == CodexProfileRevisionState.BindingChanged)
                        throw new CodexMultiplexerException("The selected connection's authorization has changed.");

                    var worker = await GetWorkerAsync(entry, lifetime.Token).ConfigureAwait(false);
                    responder = worker;
                    if (scope == CodexRpcScope.Profile && contextThread is { } viewThread)
                        _bindings.Resolve(viewThread, worker.Revision);
                    if (method == "account/gatewayOAuth/read" && request["modelProvider"] is { } provider &&
                        (provider is not JsonValue selector || !selector.TryGetValue<string>(out var providerId) ||
                            !string.Equals(providerId, worker.ProviderId, StringComparison.Ordinal)))
                        throw new CodexMultiplexerException("The selected connection does not own this gateway view.");
                    if (method == "model/list") ResolveModelCursor(worker, request);
                    if (thread is { } resuming && method == "thread/resume" && !worker.IsSubscribed(resuming))
                        await VerifyResumeBoundaryAsync(worker, resuming, lifetime.Token).ConfigureAwait(false);
                    if (thread is { } target && scope is (CodexRpcScope.StartTurn or CodexRpcScope.ScheduledWork) && !worker.IsSubscribed(target))
                        await EnsureSubscribedAsync(worker, target, lifetime.Token).ConfigureAwait(false);
                    pending = await worker.SendRequestAsync(method, request, thread, scope, revisionLease, lifetime.Token).ConfigureAwait(false);
                    revisionLease = null;
                }
                finally
                {
                    revisionLease?.Dispose();
                }
            }
        }
        finally
        {
            entry.Gate.Release();
        }

        var response = await AwaitResponseAsync(pending, lifetime.Token).ConfigureAwait(false);
        if (fromDesktop && scope == CodexRpcScope.Profile)
        {
            VerifyDesktopView(method, view);
            if (!ReferenceEquals(responder, Volatile.Read(ref entry.Worker)))
                throw new CodexMultiplexerException("The selected connection reloaded. Read its current profile view.");
        }
        return method switch
        {
            "thread/list" => OverlayLiveStatus(response),
            "model/list" when responder is not null => PublishModelCursor(responder, response),
            "getAuthStatus" or "config/read" => RedactCredentialFields(method, response),
            _ => response,
        };
    }

    private ProfileEntry ResolveWorkspaceReader(string method, JsonElement parameters)
    {
        if (method == "thread/list" && Property(parameters, "currentAccountOnly").ValueKind != JsonValueKind.True)
        {
            var ready = _profiles.Values.FirstOrDefault(entry => IsProfileEnabled(entry.Id) &&
                Volatile.Read(ref entry.Worker)?.IsConnected == true);
            if (ready is not null) return ready;
        }
        return GetProfile(DefaultProfileId);
    }

    private async Task<JsonElement> ListLoadedThreadsAsync(JsonElement parameters, Guid? profileId, CancellationToken cancellationToken)
    {
        var cursor = ReadString(parameters, "cursor");
        if (Property(parameters, "cursor").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
            !Guid.TryParse(cursor, out _))
            throw new CodexMultiplexerException("The loaded-thread cursor is not a native thread ID.");
        var limitField = Property(parameters, "limit");
        var limit = limitField.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => 1024,
            JsonValueKind.Number when limitField.TryGetInt32(out var count) => Math.Clamp(count, 1, 1024),
            _ => throw new CodexMultiplexerException("The loaded-thread limit is invalid."),
        };
        ProfileEntry[] entries = profileId is { } id ? [GetProfile(id)] :
            _profiles.Values.Where(entry => Volatile.Read(ref entry.Worker)?.IsConnected == true).ToArray();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        var pages = await Task.WhenAll(entries.Select(entry => ReadLoadedPageAsync(entry, cursor, limit, lifetime.Token))).ConfigureAwait(false);
        var threads = pages.SelectMany(page => page.Threads).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var next = threads.Length > limit || pages.Any(page => page.More) ? threads.Take(limit).LastOrDefault() : null;
        return JsonSerializer.SerializeToElement(new { result = new { data = threads.Take(limit).ToArray(), nextCursor = next } });
    }

    private async Task<(string[] Threads, bool More)> ReadLoadedPageAsync(ProfileEntry entry, string? cursor,
        int limit, CancellationToken token)
    {
        var worker = Volatile.Read(ref entry.Worker);
        if (worker?.IsConnected != true) return ([], false);
        Task<JsonElement> pending;
        await entry.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (worker != entry.Worker || !worker.IsConnected)
                throw new CodexMultiplexerException("The loaded-thread view changed. Request its first page.");
            var parameters = new JsonObject { ["cursor"] = cursor, ["limit"] = limit + 1 };
            pending = await worker.SendRequestAsync("thread/loaded/list", parameters, null, CodexRpcScope.Workspace,
                null, token).ConfigureAwait(false);
        }
        finally { entry.Gate.Release(); }
        var result = Property(await AwaitResponseAsync(pending, token).ConfigureAwait(false), "result");
        if (Property(result, "data") is not { ValueKind: JsonValueKind.Array } data || data.GetArrayLength() > limit + 1)
            throw new CodexMultiplexerException("An owned worker could not verify its loaded threads.");
        var threads = new List<string>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !item.TryGetGuid(out var id))
                throw new CodexMultiplexerException("An owned worker reported an invalid thread ID.");
            if (_bindings.Find(id) is not { } binding || binding.ProfileId != entry.Id) continue;
            _bindings.Resolve(id, worker.Revision);
            threads.Add(id.ToString("D"));
        }
        return (threads.ToArray(), ReadString(result, "nextCursor") is not null);
    }

    private ProfileEntry ResolveView(string method, Guid? explicitProfile, ref Guid? contextThread, bool fromDesktop, DesktopView view)
    {
        var profile = explicitProfile ?? DefaultProfileId;
        if (fromDesktop)
        {
            profile = view.DefaultProfile;
            if (!IsAccountPresentation(method))
            {
                contextThread ??= view.Thread;
                profile = view.DraftProfile ?? profile;
            }
        }
        if (contextThread is not { } thread) return GetProfile(profile);
        var binding = _bindings.Find(thread) ?? throw new CodexMultiplexerException("The requested thread has unknown ownership.");
        if (explicitProfile is { } selected && selected != binding.ProfileId)
            throw new CodexMultiplexerException("The requested profile view does not own this thread.");
        return GetProfile(binding.ProfileId);
    }

    private DesktopView GetDesktopView()
    {
        lock (_selection)
            return new(_defaultProfile, _desktopThread, _desktopDraftProfile, _desktopViewRevision, _accountViewRevision);
    }

    private void VerifyDesktopView(string method, DesktopView captured)
    {
        var current = GetDesktopView();
        if (IsAccountPresentation(method) ? current.AccountRevision != captured.AccountRevision : current != captured)
            throw new CodexMultiplexerException("The active profile view changed. Read the current view.");
    }

    private static bool IsAccountPresentation(string method) => method is
        "account/read" or "getAuthStatus" or "account/rateLimits/read" or "account/usage/read";

    private ProfileEntry GetProfile(Guid id) => _profiles.TryGetValue(id, out var entry) ? entry :
        throw new CodexMultiplexerException(id == Guid.Empty ? "Select an enabled connection before starting new work."
            : "The connection is unavailable in this managed workspace.");

    private static async Task<JsonElement> AwaitResponseAsync(Task<JsonElement> pending, CancellationToken cancellationToken)
    {
        try { return await pending.WaitAsync(TimeSpan.FromSeconds(35), cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            throw new CodexMultiplexerException("The native App Server has not confirmed the operation. Read its status before retrying.", true);
        }
    }

    private JsonElement OverlayLiveStatus(JsonElement response)
    {
        var data = Property(Property(response, "result"), "data");
        if (data.ValueKind != JsonValueKind.Array) return response;
        var overlay = new Dictionary<int, JsonElement>();
        var index = -1;
        foreach (var thread in data.EnumerateArray())
        {
            index++;
            if (ReadGuid(thread, "id") is not { } id || _bindings.Find(id) is not { } binding ||
                !_profiles.TryGetValue(binding.ProfileId, out var profile)) continue;
            var status = Volatile.Read(ref profile.Worker)?.ReadLiveStatus(id);
            if (status.HasValue) overlay.Add(index, status.Value);
        }
        if (overlay.Count == 0) return response;
        var frame = System.Text.Json.Nodes.JsonNode.Parse(response.GetRawText())!;
        foreach (var (position, status) in overlay)
            frame["result"]!["data"]![position]!["status"] = System.Text.Json.Nodes.JsonNode.Parse(status.GetRawText());
        return JsonSerializer.SerializeToElement(frame);
    }

    private async Task EnsureSubscribedAsync(Worker worker, Guid thread, CancellationToken token)
    {
        await VerifyResumeBoundaryAsync(worker, thread, token).ConfigureAwait(false);
        var resume = new JsonObject { ["threadId"] = thread.ToString("D"), ["excludeTurns"] = true };
        var pending = await worker.SendRequestAsync("thread/resume", resume, thread, CodexRpcScope.Thread, null, token).ConfigureAwait(false);
        var result = await AwaitResponseAsync(pending, token).ConfigureAwait(false);
        if (ReadThreadId(Property(result, "result")) != thread)
            throw new CodexMultiplexerException("The worker could not resume the bound native thread.");
    }

    private async Task VerifyResumeBoundaryAsync(Worker worker, Guid thread, CancellationToken token)
    {
        _bindings.Resolve(thread, worker.Revision);
        using var control = await CodexVerifiedNativeWorker.OpenControlAsync(worker.Native, token).ConfigureAwait(false);
        var read = await control.RequestAsync("thread/read", new { threadId = thread, includeTurns = true },
            cancellationToken: token).ConfigureAwait(false);
        var stored = Property(read, "thread");
        var turns = Property(stored, "turns");
        if (ReadGuid(stored, "id") != thread || ReadString(Property(stored, "status"), "type") is not ("idle" or "notLoaded") ||
            turns.ValueKind != JsonValueKind.Array || turns.EnumerateArray().Any(turn => !IsTerminal(turn)) ||
            !await HasEmptyQueueAsync(worker, thread, token).ConfigureAwait(false) ||
            !await IsGoalIdleAsync(worker, thread, token).ConfigureAwait(false))
            throw new CodexMultiplexerException("The owning App Server could not verify an idle resume boundary for this thread.", true);
    }

    private void ResolveModelCursor(Worker worker, JsonObject parameters)
    {
        if (parameters["cursor"] is null) return;
        var cursor = parameters["cursor"]!.GetValue<string>();
        lock (_selection)
        {
            if (!_modelCursors.TryGetValue(cursor, out var saved) || saved.Worker != worker)
                throw new CodexMultiplexerException("The model cursor belongs to an earlier profile view. Request its first page.");
            parameters["cursor"] = saved.NativeCursor;
        }
    }

    private JsonElement PublishModelCursor(Worker worker, JsonElement response)
    {
        if (ReadString(Property(response, "result"), "nextCursor") is not { } native) return response;
        var cursor = Guid.NewGuid().ToString("N");
        lock (_selection)
        {
            if (_modelCursors.Count >= 256) _modelCursors.Remove(_modelCursors.Keys.First());
            _modelCursors.Add(cursor, new(worker, native));
        }
        var envelope = JsonNode.Parse(response.GetRawText())!;
        envelope["result"]!["nextCursor"] = cursor;
        return JsonSerializer.SerializeToElement(envelope);
    }

    private async Task<Worker> GetWorkerAsync(ProfileEntry entry, CancellationToken cancellationToken)
    {
        entry.LastUsed = Environment.TickCount64;
        if (entry.Worker is { } existing)
        {
            if (existing.IsConnected) return existing;
            if (!existing.Native.HasExited)
                throw new CodexMultiplexerException("The worker's transport is unavailable. The execution outcome is unverified.", true);
            await RetireWorkerAsync(entry).ConfigureAwait(false);
        }
        var revision = entry.Revisions.Status.Applied;
        if (entry.WarmProcess is { } warm)
        {
            if (warm.Revision.RevisionId == revision.RevisionId && !warm.Process.HasExited)
            {
                var attached = await ConnectWorkerAsync(entry, warm, cancellationToken).ConfigureAwait(false);
                entry.WarmProcess = null;
                Volatile.Write(ref entry.Worker, attached);
                entry.StartWatcher(this);
                return attached;
            }
            await ReleaseWarmProcessAsync(entry).ConfigureAwait(false);
        }
        await ReserveWorkerSlotAsync(entry, cancellationToken).ConfigureAwait(false);
        try
        {
            var next = await StartWorkerAsync(entry, revision, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref entry.Worker, next);
            entry.StartWatcher(this);
            return next;
        }
        catch
        {
            _capacity.Release();
            throw;
        }
    }

    internal async Task PrewarmDefaultProcessAsync(CancellationToken cancellationToken)
    {
        if (DefaultProfileId == Guid.Empty) return;
        var entry = GetProfile(DefaultProfileId);
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (entry.Worker is not null || entry.WarmProcess is not null) return;
            RequireEnabled(entry.Id);
            await entry.PrepareAsync(cancellationToken).ConfigureAwait(false);
            using var revision = await entry.Revisions.AcquireExecutionAsync(cancellationToken).ConfigureAwait(false);
            await ReserveWorkerSlotAsync(entry, cancellationToken).ConfigureAwait(false);
            try { entry.WarmProcess = await LaunchProcessAsync(entry, revision.Revision, cancellationToken).ConfigureAwait(false); }
            catch { _capacity.Release(); throw; }
        }
        finally { entry.Gate.Release(); }
    }

    private async Task<PreparedProcess> LaunchProcessAsync(ProfileEntry entry, CodexProfileRevision revision, CancellationToken cancellationToken)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(80));
        var generation = checked(++entry.Generation);
        var directory = Path.Combine(_privateDirectory, entry.Id.ToString("N"), Guid.NewGuid().ToString("N"));
        var native = await _startProcess(entry.Profile, revision, directory, startup.Token).ConfigureAwait(false);
        return new(native, revision, generation);
    }

    private async Task<Worker> StartWorkerAsync(ProfileEntry entry, CodexProfileRevision revision, CancellationToken cancellationToken)
    {
        var prepared = await LaunchProcessAsync(entry, revision, cancellationToken).ConfigureAwait(false);
        try { return await ConnectWorkerAsync(entry, prepared, cancellationToken).ConfigureAwait(false); }
        catch
        {
            await prepared.Process.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<Worker> ConnectWorkerAsync(ProfileEntry entry, PreparedProcess prepared, CancellationToken cancellationToken)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(30));
        var (native, revision, generation) = prepared;
        WebSocket? socket = null;
        try
        {
            var initialize = Volatile.Read(ref _desktop)?.NativeInitialize ?? ConsumerInitialize;
            socket = await native.ConnectAsync(startup.Token).ConfigureAwait(false);
            using var handshake = new CodexNativeWebSocketRequests(socket, leaveOpen: true);
            var result = await handshake.InitializeAsync(initialize, startup.Token).ConfigureAwait(false);
            VerifyVersion(result);
            var config = _store.ReadEffectiveConfiguration(revision);
            var provider = CodexProfileConfiguration.ReadProvider(config);
            var scope = new CodexDesktopThreadScope(_bindings, revision, provider,
                CodexProfileConfiguration.ReadModelSettings(config).Model, entry.WorkerId, multiplexed: true);
            return new(this, native, socket, result, revision, entry.WorkerId, generation, scope, provider);
        }
        catch
        {
            socket?.Dispose();
            throw;
        }
    }

    private async Task ReleaseWarmProcessAsync(ProfileEntry entry)
    {
        if (entry.WarmProcess is not { } warm) return;
        await warm.Process.DisposeAsync().ConfigureAwait(false);
        entry.WarmProcess = null;
        _capacity.Release();
    }

    private static void VerifyVersion(JsonElement initialize)
    {
        var agent = ReadString(initialize, "userAgent");
        if (agent is null || !agent.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(part => part.EndsWith("/" + NativeVersion, StringComparison.Ordinal)))
            throw new NotSupportedException("The owned App Server reported a different protocol version.");
    }

    private async Task RetireWorkerAsync(ProfileEntry entry, bool releaseSlot = true)
    {
        if (entry.Worker is not { } worker) return;
        await worker.DisposeAsync().ConfigureAwait(false);
        Volatile.Write(ref entry.Worker, null);
        lock (_selection)
        {
            foreach (var cursor in _modelCursors.Where(item => item.Value.Worker == worker).Select(item => item.Key).ToArray())
                _modelCursors.Remove(cursor);
        }
        if (releaseSlot)
        {
            _capacity.Release();
            await entry.StopWatcherAsync().ConfigureAwait(false);
        }
    }

    private async Task ObserveAsync(ProfileEntry entry, CancellationToken cancellationToken)
    {
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsProfileEnabled(entry.Id))
                await entry.Revisions.ObserveAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { entry.Gate.Release(); }
    }

    private async Task<CodexProfileRevisionState> ApplyAsync(ProfileEntry entry, CodexProfileRevision applied,
        CodexProfileRevision desired, CancellationToken cancellationToken)
    {
        if (entry.Worker is not { } worker) return CodexProfileRevisionState.Current;
        if (!worker.IsConnected) return CodexProfileRevisionState.RuntimeUnverified;
        if (!await VerifyIdleAsync(worker, cancellationToken).ConfigureAwait(false)) return CodexProfileRevisionState.Pending;
        var subscriptions = worker.SnapshotSubscriptions();
        var selections = worker.Scope.SnapshotSelections();
        using var transaction = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        transaction.CancelAfter(TimeSpan.FromMinutes(2));
        await RetireWorkerAsync(entry, releaseSlot: false).ConfigureAwait(false);
        try
        {
            try
            {
                await RestoreWorkerAsync(entry, desired, subscriptions, selections, transaction.Token).ConfigureAwait(false);
                return CodexProfileRevisionState.Current;
            }
            catch (Exception exception) when (!transaction.IsCancellationRequested && IsManagedFailure(exception))
            {
                await RestoreWorkerAsync(entry, applied, subscriptions, selections, transaction.Token).ConfigureAwait(false);
                return CodexProfileRevisionState.RuntimeUnverified;
            }
        }
        finally
        {
            if (entry.Worker is null) _capacity.Release();
        }
    }

    private async Task<bool> VerifyIdleAsync(Worker worker, CancellationToken cancellationToken, bool allowStoredGoals = false)
    {
        if (!worker.CanRetire) return false;
        using var probe = await CodexVerifiedNativeWorker.OpenControlAsync(worker.Native, cancellationToken).ConfigureAwait(false);
        var idle = await CodexNativeWorkerIdleProbe.ProbeAsync(probe, _bindings, worker.Revision.ProfileId,
            cancellationToken, _workspace, allowStoredGoals).ConfigureAwait(false);
        return idle == CodexNativeWorkerReadiness.Idle && worker.CanRetire;
    }

    private async Task RestoreWorkerAsync(ProfileEntry entry, CodexProfileRevision revision, Guid[] subscriptions,
        IReadOnlyDictionary<Guid, CodexDesktopThreadScope.ModelSelection> selections, CancellationToken cancellationToken)
    {
        Worker? replacement = null;
        try
        {
            replacement = await StartWorkerAsync(entry, revision, cancellationToken).ConfigureAwait(false);
            foreach (var (thread, selection) in selections) replacement.Scope.RecordSelection(thread, selection);
            foreach (var thread in subscriptions) await EnsureSubscribedAsync(replacement, thread, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref entry.Worker, replacement);
        }
        catch
        {
            if (replacement is not null) await replacement.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void SignalIdleBoundary(Guid profileId)
    {
        if (!_profiles.TryGetValue(profileId, out var entry)) return;
        if (IsProfileEnabled(profileId)) entry.Watcher?.RequestRead();
        else _drainSignals.Writer.TryWrite(true);
    }

    private void ReconcileExecution(Worker worker, Guid thread, long stamp) =>
        _ = Task.Run(() => ReconcileExecutionAsync(worker, thread, stamp));

    private async Task ReconcileExecutionAsync(Worker worker, Guid thread, long stamp)
    {
        var entry = GetProfile(worker.Revision.ProfileId);
        try
        {
            await entry.Gate.WaitAsync(_stop.Token).ConfigureAwait(false);
            try
            {
                if (entry.Worker != worker || !worker.TryReadReconciliation(thread, stamp, out var turn, out var scheduled)) return;
                var response = await ReadThreadAsync(worker, thread, includeTurns: true, _stop.Token).ConfigureAwait(false);
                var status = ReadString(Property(response, "status"), "type");
                if (status is not ("idle" or "notLoaded")) return;
                if (turn is not null)
                {
                    if (Property(response, "turns") is not { ValueKind: JsonValueKind.Array } turns ||
                        !turns.EnumerateArray().Any(item => ReadString(item, "id") == turn && IsTerminal(item))) return;
                }
                if (scheduled && (!await HasEmptyQueueAsync(worker, thread, _stop.Token).ConfigureAwait(false) ||
                    !await IsGoalIdleAsync(worker, thread, _stop.Token).ConfigureAwait(false))) return;
                worker.ConfirmIdle(thread, stamp);
            }
            finally { entry.Gate.Release(); }
        }
        catch (Exception exception) when (IsManagedFailure(exception) || exception is OperationCanceledException) { }
        finally { worker.FinishReconciliation(thread, stamp); }
    }

    private static async Task<JsonElement> ReadThreadAsync(Worker worker, Guid thread, bool includeTurns, CancellationToken token)
    {
        var parameters = new System.Text.Json.Nodes.JsonObject { ["threadId"] = thread.ToString("D"), ["includeTurns"] = includeTurns };
        var pending = await worker.SendRequestAsync("thread/read", parameters, thread, CodexRpcScope.ThreadRead, null, token).ConfigureAwait(false);
        return Property(Property(await AwaitResponseAsync(pending, token).ConfigureAwait(false), "result"), "thread");
    }

    private static async Task<bool> HasEmptyQueueAsync(Worker worker, Guid thread, CancellationToken token)
    {
        var parameters = new System.Text.Json.Nodes.JsonObject { ["threadId"] = thread.ToString("D"), ["limit"] = 1 };
        var pending = await worker.SendRequestAsync("thread/queue/list", parameters, thread, CodexRpcScope.Thread, null, token).ConfigureAwait(false);
        var result = Property(await AwaitResponseAsync(pending, token).ConfigureAwait(false), "result");
        return Property(result, "data") is { ValueKind: JsonValueKind.Array } data && data.GetArrayLength() == 0 &&
            ReadString(result, "nextCursor") is null;
    }

    private static bool IsManagedFailure(Exception exception) => exception is IOException or InvalidOperationException or
        InvalidDataException or UnauthorizedAccessException or WebSocketException or JsonException or TimeoutException or NotSupportedException;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _drainTask.ConfigureAwait(false);
            await _membershipGate.WaitAsync().ConfigureAwait(false);
            _membershipGate.Release();
            await Task.WhenAll(_profiles.Values.Select(async entry =>
            {
                await entry.StopWatcherAsync().ConfigureAwait(false);
                await entry.Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await RetireWorkerAsync(entry).ConfigureAwait(false);
                    await ReleaseWarmProcessAsync(entry).ConfigureAwait(false);
                }
                finally { entry.Gate.Release(); }
            })).ConfigureAwait(false);
            await DisposeWorkspaceReaderAsync().ConfigureAwait(false);
            _workspaceLease.Dispose();
        }
        finally
        {
            _stop.Dispose();
        }
    }

    private sealed class ProfileEntry
    {
        private readonly CodexAppServerMultiplexer _host;
        private readonly CodexMultiplexerRegistration _registration;
        private CodexProfileRevisionCoordinator? _revisions;
        private CodexMultiplexerProfile? _profile;
        private CodexProfileRevisionWatcher? _watcher;

        public ProfileEntry(CodexAppServerMultiplexer host, CodexMultiplexerRegistration registration)
        {
            _host = host;
            _registration = registration;
            if (registration.Prepared is { } profile) SetPrepared(profile);
        }

        public async Task PrepareAsync(CancellationToken cancellationToken)
        {
            if (_profile is null)
                SetPrepared(await _registration.PrepareAsync(cancellationToken).ConfigureAwait(false));
        }

        private void SetPrepared(CodexMultiplexerProfile profile)
        {
            ArgumentNullException.ThrowIfNull(profile.InitialRevision);
            ArgumentNullException.ThrowIfNull(profile.PrepareRevision);
            if (profile.ProfileId != Id || profile.Files is { } files && files.ProfileId != Id)
                throw new ArgumentException("Profile files must belong to the concrete connection.", nameof(profile));
            _profile = profile;
            Volatile.Write(ref _revisions, new(profile.InitialRevision, profile.PrepareRevision,
                (applied, desired, token) => _host.ApplyAsync(this, applied, desired, token)));
        }

        public CodexMultiplexerProfile Profile => _profile ?? throw new InvalidOperationException("The connection is not prepared.");
        public Guid Id => _registration.ProfileId;
        public CodexProfileFiles? Files => _registration.Files ?? Volatile.Read(ref _profile)?.Files;
        public Guid WorkerId { get; } = Guid.NewGuid();
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public CodexProfileRevisionCoordinator Revisions => Volatile.Read(ref _revisions) ??
            throw new InvalidOperationException("The connection is not prepared.");
        public CodexProfileRevisionStatus? RevisionStatus => Volatile.Read(ref _revisions)?.Status;
        public CodexProfileRevisionWatcher? Watcher => Volatile.Read(ref _watcher);
        public long Generation;
        public long LastUsed;
        public Worker? Worker;
        public PreparedProcess? WarmProcess;

        public void StartWatcher(CodexAppServerMultiplexer host)
        {
            if (_watcher is null && Files is { } files)
                Volatile.Write(ref _watcher, new(files, token => host.ObserveAsync(this, token)));
        }

        public async ValueTask StopWatcherAsync()
        {
            if (Interlocked.Exchange(ref _watcher, null) is { } watcher)
                await watcher.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed record ModelCursor(Worker Worker, string NativeCursor);
    private readonly record struct DesktopView(Guid DefaultProfile, Guid? Thread, Guid? DraftProfile, long Revision, long AccountRevision);
    private sealed record PreparedProcess(ICodexMultiplexerProcess Process, CodexProfileRevision Revision, long Generation);
}

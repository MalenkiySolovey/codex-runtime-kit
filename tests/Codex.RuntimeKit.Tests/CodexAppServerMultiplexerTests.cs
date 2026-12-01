using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Lifecycle;
using Codex.RuntimeKit.Tests.TestSupport;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexAppServerMultiplexerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectoryWithThreeHundredConnectionsStartsOnlyDemandedWorkers(bool allEnabled)
    {
        await using var fixture = new Fixture(298, allEnabled);
        var initial = fixture.Router.ReadAdmission();
        Assert.Equal(300, initial.Profiles.Count);
        Assert.Equal(allEnabled ? 300 : 151, fixture.Router.ListProfiles().Count);
        Assert.Empty(fixture.Prepared);
        Assert.Empty(fixture.Processes);

        await using var desktop = await fixture.OpenDesktopAsync();
        var a = await desktop.StartThreadAsync();
        var connection = Assert.IsType<Guid>(fixture.Router.GetDesktopStatus().ConnectionId);
        fixture.Router.SetDesktopComposer(connection, initial.Revision, null, fixture.B);
        var b = await desktop.StartThreadAsync();
        Assert.Equal(fixture.B, fixture.Router.FindThreadOwner(b)?.ProfileId);
        await desktop.CallAsync("turn/start", new { threadId = a });
        await desktop.CallAsync("turn/start", new { threadId = b });
        Assert.Equal(2, fixture.Router.GetWorkers().Count(worker => worker.ActiveExecutions == 1));
        Assert.Equal(2, fixture.Prepared.Count);

        var disabled = fixture.Registrations.Select(entry => entry with { Enabled = false }).ToArray();
        Guid? persisted = fixture.A;
        var changed = await fixture.Router.UpdateAdmissionAsync(initial.Revision, disabled, id => persisted = id, fixture.Token);
        Assert.Null(persisted);
        Assert.Null(changed.DefaultProfileId);
        Assert.Empty(fixture.Router.ListProfiles());
        Assert.Equal(CodexMultiplexerAvailability.Draining, changed.Profiles[fixture.A]);
        Assert.Equal(CodexMultiplexerAvailability.Draining, changed.Profiles[fixture.B]);
        Assert.Null(await desktop.TryCallAsync("thread/start", new { }));
        Assert.Null(await desktop.TryCallAsync("thread/goal/set", new { threadId = b }));
        Assert.Throws<CodexMultiplexerException>(() => fixture.Router.SetDefaultProfile(fixture.A));
        await Assert.ThrowsAsync<CodexMultiplexerException>(() =>
            fixture.Router.UpdateAdmissionAsync(initial.Revision, fixture.Registrations, cancellationToken: fixture.Token));

        var reenabled = await fixture.Router.UpdateAdmissionAsync(changed.Revision, fixture.Registrations,
            cancellationToken: fixture.Token);
        Assert.Null(reenabled.DefaultProfileId);
        Assert.Equal(CodexMultiplexerAvailability.Enabled, reenabled.Profiles[fixture.B]);
        fixture.Router.SetDefaultProfile(fixture.B, reenabled.Revision, null);
        Assert.Equal(fixture.B, fixture.Router.DefaultProfileId);
        Assert.Equal(2, fixture.Processes.Count);
        Assert.Equal(2, fixture.Prepared.Count);
    }

    [Fact]
    public async Task DefaultChangesKeepExecutionAndCollidingApprovalsWithTheirOriginalWorkers()
    {
        await using var fixture = new Fixture();
        await using var desktop = await fixture.OpenDesktopAsync();
        var a = await desktop.StartThreadAsync();
        fixture.Router.SetDefaultProfile(fixture.B);
        var b = await desktop.StartThreadAsync();
        Assert.Equal(fixture.A, fixture.Router.FindThreadOwner(a)?.ProfileId);
        Assert.Equal(fixture.B, fixture.Router.FindThreadOwner(b)?.ProfileId);

        var left = fixture.Processes[fixture.A];
        var right = fixture.Processes[fixture.B];
        const string turnId = "same-native-turn-id";
        await desktop.CallAsync("turn/start", new { threadId = a, input = Array.Empty<object>() });
        await desktop.CallAsync("turn/start", new { threadId = b, input = Array.Empty<object>() });
        await left.ApprovalAsync(a, turnId);
        await right.ApprovalAsync(b, turnId);
        var approvalA = await desktop.ReadAsync(frame => ReadString(frame, "method") == "item/commandExecution/requestApproval");
        var approvalB = await desktop.ReadAsync(frame => ReadString(frame, "method") == "item/commandExecution/requestApproval");
        var offers = new[] { approvalA, approvalB }.ToDictionary(frame => ReadThreadId(Property(frame, "params"))!.Value);
        var idA = Property(offers[a], "id");
        var idB = Property(offers[b], "id");
        Assert.NotEqual(idA.GetString(), idB.GetString());
        Assert.Null(await desktop.TryCallAsync("turn/steer", new { threadId = a, expectedTurnId = "stale" }));
        await desktop.SendAsync(new { id = idA, result = new { decision = "decline" } });
        var replyA = await left.ApprovalReplies.Reader.ReadAsync(fixture.Token);
        Assert.Equal(0, replyA.GetProperty("id").GetInt32());
        Assert.False(right.ApprovalReplies.Reader.TryRead(out _));

        await left.EmitAsync("serverRequest/resolved", new { threadId = a, requestId = 0 });
        var resolved = await desktop.ReadAsync(frame => ReadString(frame, "method") == "serverRequest/resolved");
        Assert.Equal(idA.GetString(), ReadString(Property(resolved, "params"), "requestId"));
        await desktop.SendAsync(new { id = idA, result = new { decision = "accept" } });
        await desktop.SendAsync(new { id = idB, result = new { decision = "decline" } });
        Assert.Equal(0, (await right.ApprovalReplies.Reader.ReadAsync(fixture.Token)).GetProperty("id").GetInt32());
        Assert.False(left.ApprovalReplies.Reader.TryRead(out _));
        await right.EmitAsync("serverRequest/resolved", new { threadId = b, requestId = 0 });

        await desktop.CallAsync("turn/interrupt", new { threadId = a, turnId });
        Assert.Contains("turn/interrupt", left.Methods);
        Assert.DoesNotContain("turn/interrupt", right.Methods);
        var completion = await desktop.ReadAsync(frame => ReadString(frame, "method") == "turn/completed");
        Assert.Equal(a, ReadThreadId(Property(completion, "params")));
        var list = await desktop.CallAsync("thread/list", new { limit = 2 });
        Assert.Equal(2, list.GetProperty("data").GetArrayLength());
        Assert.Equal("fixture-cursor", list.GetProperty("nextCursor").GetString());
        Assert.Single(left.Methods.Concat(right.Methods), method => method == "thread/list");
        Assert.Contains(fixture.Router.GetWorkers(), worker => worker.ProfileId == fixture.B && worker.ActiveExecutions == 1);
    }

    [Fact]
    public async Task UnboundHistoryIsReadOnlyAndAClosedWorkerCannotSpendUnderAnotherProfile()
    {
        await using var fixture = new Fixture();
        await using var desktop = await fixture.OpenDesktopAsync();
        var unbound = Guid.NewGuid();
        fixture.Threads[unbound] = unbound;
        var read = await desktop.CallAsync("thread/read", new { threadId = unbound });
        Assert.Equal(unbound, ReadThreadId(read));
        Assert.Null(await desktop.TryCallAsync("turn/start", new { threadId = unbound }));
        Assert.Null(await desktop.TryCallAsync("config/batchWrite", new { edits = Array.Empty<object>() }));
        Assert.Null(await desktop.TryCallAsync("unknown/write", new { }));
        var thread = await desktop.StartThreadAsync();
        fixture.Router.SetDefaultProfile(fixture.B);
        await desktop.StartThreadAsync();
        var left = fixture.Processes[fixture.A];
        await desktop.CallAsync("turn/start", new { threadId = thread });
        left.Disconnect();
        Assert.Null(await desktop.TryCallAsync("turn/start", new { threadId = thread }));
        Assert.DoesNotContain("turn/start", fixture.Processes[fixture.B].Methods);
        Assert.Single(left.Methods, method => method == "turn/start");
        Assert.Equal(fixture.A, fixture.Router.FindThreadOwner(thread)?.ProfileId);
    }

    [Fact]
    public async Task APreparationKeepsItsSnapshotAndAnActiveThreadRefusesMigration()
    {
        await using var fixture = new Fixture();
        await using var desktop = await fixture.OpenDesktopAsync();
        var left = fixture.Processes[fixture.A];
        left.BlockStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = desktop.StartThreadAsync();
        await left.StartReceived.Task.WaitAsync(fixture.Token);
        fixture.Router.SetDefaultProfile(fixture.B);
        left.BlockStart.TrySetResult();
        var thread = await opening;
        Assert.Equal(fixture.A, fixture.Router.FindThreadOwner(thread)?.ProfileId);
        Assert.Equal(fixture.B, fixture.Router.FindThreadOwner(await desktop.StartThreadAsync())?.ProfileId);
        await desktop.CallAsync("turn/start", new { threadId = thread });
        var execution = Assert.IsType<CodexMultiplexerExecutionStatus>(fixture.Router.GetExecution(thread));
        Assert.Equal(fixture.A, execution.ProfileId);
        Assert.Equal("same-native-turn-id", execution.NativeTurnId);
        await Assert.ThrowsAsync<CodexMultiplexerException>(() =>
            fixture.Router.ProposeMigrationAsync(thread, fixture.B, fixture.Token));
        Assert.DoesNotContain("thread/fork", fixture.Processes[fixture.B].Methods);
        var declined = new CodexThreadMigrationProposal(thread, fixture.A, fixture.B, "source", "target", "turn", "model");
        await Assert.ThrowsAsync<CodexMultiplexerException>(() =>
            fixture.Router.MigrateIdleThreadAsync(declined, (_, _) => Task.FromResult(false), fixture.Token));
    }

    [Fact]
    public async Task CatalogCursorsCannotCrossProfilesAndCredentialFieldsStayPrivate()
    {
        await using var fixture = new Fixture();
        await using var desktop = await fixture.OpenDesktopAsync();
        var page = await desktop.CallAsync("model/list", new { limit = 1 });
        var cursor = page.GetProperty("nextCursor").GetString();
        Assert.NotEqual("native-cursor", cursor);
        fixture.Router.SetDefaultProfile(fixture.B);
        Assert.Null(await desktop.TryCallAsync("model/list", new { cursor, limit = 1 }));
        Assert.DoesNotContain("model/list", fixture.Processes[fixture.B].Methods);
        var config = await desktop.CallAsync("config/read", new { includeLayers = false });
        var provider = config.GetProperty("config").GetProperty("model_providers").GetProperty("fixture");
        Assert.False(provider.TryGetProperty("auth", out _));
        Assert.False(provider.TryGetProperty("http_headers", out _));
        Assert.Equal("fixture", provider.GetProperty("name").GetString());
    }

    [Fact]
    public async Task GatewayReadinessUsesTheSelectedWorkerAndRejectsOtherProvidersAndLogin()
    {
        await using var fixture = new Fixture();
        await using var desktop = await fixture.OpenDesktopAsync();
        var thread = await desktop.StartThreadAsync();
        fixture.Router.SetDefaultProfile(fixture.B);
        await desktop.StartThreadAsync();
        var left = fixture.Processes[fixture.A];
        var right = fixture.Processes[fixture.B];
        right.GatewayRequired = true;

        var global = await desktop.CallAsync("account/gatewayOAuth/read", new { });
        Assert.Equal(fixture.B.ToString("D"), ReadString(global, "providerName"));
        Assert.True(global.GetProperty("required").GetBoolean());
        fixture.Router.SetDesktopThread(thread);
        var selected = await desktop.CallAsync("account/gatewayOAuth/read", new { modelProvider = "openai" });
        Assert.Equal(fixture.A.ToString("D"), ReadString(selected, "providerName"));
        Assert.False(selected.GetProperty("required").GetBoolean());

        Assert.Null(await desktop.TryCallAsync("account/gatewayOAuth/read", new { modelProvider = "unrelated" }));
        Assert.Null(await desktop.TryCallAsync("account/gatewayOAuth/login", new { modelProvider = "openai" }));
        Assert.Null(await desktop.TryCallAsync("account/gatewayOAuth/cancel", new { }));
        Assert.Single(left.Methods, method => method == "account/gatewayOAuth/read");
        Assert.Single(right.Methods, method => method == "account/gatewayOAuth/read");
        Assert.DoesNotContain(left.Methods.Concat(right.Methods), method => method is "account/gatewayOAuth/login" or "account/gatewayOAuth/cancel");
    }

    [Fact]
    public async Task LoadedThreadPagesUseNativeIdsAcrossWorkers()
    {
        await using var fixture = new Fixture();
        await using var desktop = await fixture.OpenDesktopAsync();
        var a = await desktop.StartThreadAsync();
        fixture.Router.SetDefaultProfile(fixture.B);
        var b = await desktop.StartThreadAsync();
        var ordered = new[] { a.ToString("D"), b.ToString("D") }.Order(StringComparer.Ordinal).ToArray();
        var first = await desktop.CallAsync("thread/loaded/list", new { limit = 1 });
        Assert.Equal(ordered[0], Assert.Single(first.GetProperty("data").EnumerateArray()).GetString());
        var cursor = first.GetProperty("nextCursor").GetString();
        Assert.Equal(ordered[0], cursor);
        var second = await desktop.CallAsync("thread/loaded/list", new { limit = 1, cursor });
        Assert.Equal(ordered[1], Assert.Single(second.GetProperty("data").EnumerateArray()).GetString());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TemporaryDirectory _directory = new();
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(25));
        public Guid A { get; } = Guid.NewGuid();
        public Guid B { get; } = Guid.NewGuid();
        public ConcurrentDictionary<Guid, Guid> Threads { get; } = [];
        public ConcurrentDictionary<Guid, NativeFixture> Processes { get; } = [];
        public ConcurrentDictionary<Guid, int> Prepared { get; } = [];
        public CodexMultiplexerRegistration[] Registrations { get; }
        public CancellationToken Token => _stop.Token;
        public CodexAppServerMultiplexer Router { get; }
        private Task? _front;

        public Fixture(int extraProfiles = 0, bool allEnabled = true)
        {
            var store = new CodexProfileRevisionStore(Path.Combine(_directory.Path, "revisions"),
                Path.Combine(_directory.Path, "catalogs"), new TestConfigFileSystem());
            CodexMultiplexerProfile Profile(Guid id)
            {
                Prepared.AddOrUpdate(id, 1, (_, count) => count + 1);
                var files = new CodexProfileFiles(Path.Combine(_directory.Path, "profiles"), id, false);
                files.EnsureConfiguration();
                var initial = store.Prepare(files, new(null), id, CodexProfileRevisionStore.Hash("credential"u8),
                    CodexProfileRevisionStore.Hash("route"u8), CodexProfileRevisionStore.Hash("runtime"u8));
                return new(initial, () => initial);
            }
            CodexMultiplexerRegistration Register(Guid id, bool enabled) =>
                new(id, enabled, _ => Task.FromResult(Profile(id)));
            Registrations = [Register(A, true), Register(B, true), .. Enumerable.Range(0, extraProfiles)
                .Select(index => Register(Guid.NewGuid(), allEnabled || index % 2 == 0))];
            Router = new(new CodexManagedWorkspace(Path.Combine(_directory.Path, "native")), store,
                Registrations, A, _directory.Path, Path.Combine(_directory.Path, "private"),
                (profile, _, _, _) => Task.FromResult<ICodexMultiplexerProcess>(Processes.GetOrAdd(profile.ProfileId,
                    id => new NativeFixture(id, Threads))), workerCapacity: 2);
        }

        public async Task<DesktopFixture> OpenDesktopAsync()
        {
            var pair = await SocketPairAsync(Token);
            _front = Router.RunDesktopAsync(pair.Server, Token);
            var desktop = new DesktopFixture(pair.Client, Token);
            await desktop.CallAsync("initialize", new { clientInfo = new { name = "fixture", version = "1" } });
            await desktop.SendAsync(new { method = "initialized" });
            return desktop;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            if (_front is not null) await _front;
            await Router.DisposeAsync();
            _stop.Dispose();
            _directory.Dispose();
        }
    }

    private sealed class NativeFixture(Guid profile, ConcurrentDictionary<Guid, Guid> threads) : ICodexMultiplexerProcess
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly SemaphoreSlim _send = new(1, 1);
        private WebSocket? _server;
        private Task? _run;
        public int ProcessId { get; } = Random.Shared.Next(1, int.MaxValue);
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public bool HasExited => false;
        public bool GatewayRequired { get; set; }
        public ConcurrentQueue<string> Methods { get; } = new();
        public Channel<JsonElement> ApprovalReplies { get; } = Channel.CreateUnbounded<JsonElement>();
        public TaskCompletionSource StartReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? BlockStart { get; set; }

        public async Task<WebSocket> ConnectAsync(CancellationToken cancellationToken)
        {
            var pair = await SocketPairAsync(cancellationToken);
            _server = pair.Server;
            _run = RunAsync(pair.Server);
            return pair.Client;
        }

        public void Disconnect() => _server?.Abort();

        public Task ApprovalAsync(Guid threadId, string turnId) => SendAsync(new
        {
            id = 0,
            method = "item/commandExecution/requestApproval",
            @params = new { threadId, turnId, itemId = "same-native-item-id" },
        });

        public Task EmitAsync(string method, object parameters) => SendAsync(new { method, @params = parameters });

        private async Task RunAsync(WebSocket socket)
        {
            try
            {
                while (await ReadFrameAsync(socket, _stop.Token) is { } frame)
                {
                    var method = ReadString(frame, "method");
                    if (method is null)
                    {
                        ApprovalReplies.Writer.TryWrite(frame);
                        continue;
                    }
                    var id = Property(frame, "id");
                    if (id.ValueKind == JsonValueKind.Undefined) continue;
                    Methods.Enqueue(method);
                    var parameters = Property(frame, "params");
                    var thread = ReadThreadId(parameters) ?? Guid.Empty;
                    if (method == "thread/start")
                    {
                        StartReceived.TrySetResult();
                        if (BlockStart is { } block) await block.Task.WaitAsync(_stop.Token);
                        thread = Guid.NewGuid();
                        threads[thread] = profile;
                    }
                    object result = method switch
                    {
                        "initialize" => new { userAgent = "fixture/" + NativeVersion },
                        "thread/start" or "thread/read" or "thread/resume" => new { thread = new { id = thread, status = new { type = "idle" } } },
                        "thread/list" => new { data = threads.Keys.Select(id => new { id }).ToArray(), nextCursor = "fixture-cursor" },
                        "thread/loaded/list" => new
                        {
                            data = threads.Where(item => item.Value == profile).Select(item => item.Key.ToString("D"))
                                .Where(key => string.CompareOrdinal(key, ReadString(parameters, "cursor")) > 0).ToArray(),
                            nextCursor = (string?)null,
                        },
                        "model/list" => new { data = Array.Empty<object>(), nextCursor = "native-cursor" },
                        "account/gatewayOAuth/read" => new { providerId = "openai", providerName = profile.ToString("D"), required = GatewayRequired },
                        "config/read" => new
                        {
                            config = new
                            {
                                model_providers = new
                                {
                                    fixture = new { name = "fixture", auth = new { command = "fixture" }, http_headers = new { sample = "private" } },
                                }
                            }
                        },
                        "turn/start" => new { turn = new { id = "same-native-turn-id", status = "inProgress" } },
                        _ => new { },
                    };
                    await SendAsync(new { id, result });
                    if (method == "turn/interrupt")
                        await EmitAsync("turn/completed", new { threadId = thread, turn = new { id = "same-native-turn-id", status = "interrupted" } });
                }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or WebSocketException) { }
        }

        private async Task SendAsync(object frame)
        {
            await _send.WaitAsync(_stop.Token);
            try { await SendFrameAsync(_server!, frame, _stop.Token); }
            finally { _send.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            if (_run is not null) await _run;
            _server?.Dispose();
            _send.Dispose();
            _stop.Dispose();
        }
    }

    private sealed class DesktopFixture(WebSocket socket, CancellationToken token) : IAsyncDisposable
    {
        private int _next;
        private readonly List<JsonElement> _events = [];
        public Task SendAsync(object frame) => SendFrameAsync(socket, frame, token);

        public async Task<JsonElement> ReadAsync(Func<JsonElement, bool> predicate)
        {
            var queued = _events.FindIndex(frame => predicate(frame));
            if (queued >= 0)
            {
                var match = _events[queued];
                _events.RemoveAt(queued);
                return match;
            }
            while (await ReadFrameAsync(socket, token) is { } frame)
            {
                if (predicate(frame)) return frame;
                _events.Add(frame);
            }
            throw new EndOfStreamException();
        }

        public async Task<JsonElement?> TryCallAsync(string method, object parameters)
        {
            var id = $"client-{++_next}";
            await SendAsync(new { id, method, @params = parameters });
            var response = await ReadAsync(frame => ReadString(frame, "id") == id && ReadString(frame, "method") is null);
            return response.TryGetProperty("result", out var result) ? result : null;
        }

        public async Task<JsonElement> CallAsync(string method, object parameters) =>
            await TryCallAsync(method, parameters) ?? throw new InvalidOperationException($"Fixture RPC failed: {method}");

        public async Task<Guid> StartThreadAsync() =>
            ReadThreadId(await CallAsync("thread/start", new { })) ?? throw new InvalidDataException();

        public ValueTask DisposeAsync()
        {
            socket.Abort();
            socket.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<(WebSocket Client, WebSocket Server)> SocketPairAsync(CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, cancellationToken);
        var server = await listener.AcceptTcpClientAsync(cancellationToken);
        return (WebSocket.CreateFromStream(client.GetStream(), false, null, Timeout.InfiniteTimeSpan),
            WebSocket.CreateFromStream(server.GetStream(), true, null, Timeout.InfiniteTimeSpan));
    }

    private static async Task<JsonElement?> ReadFrameAsync(WebSocket socket, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        if (await CodexNativeSocketMessage.ReadAsync(socket, buffer, token) is not { } payload) return null;
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.Clone();
    }

    private static Task SendFrameAsync(WebSocket socket, object frame, CancellationToken token) =>
        socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(frame)), WebSocketMessageType.Text, true, token);
}

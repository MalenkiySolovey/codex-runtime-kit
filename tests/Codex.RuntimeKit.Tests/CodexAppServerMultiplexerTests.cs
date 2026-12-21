using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Usage;
using Codex.RuntimeKit.Lifecycle;
using Codex.RuntimeKit.Tests.TestSupport;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexAppServerMultiplexerTests
{
    [Theory]
    [InlineData("0.177.1")]
    [InlineData("0.177.4")]
    public async Task DesktopProjectsUseOneRegistryAndRefuseStaleMetadataOrUnrelatedThreadChanges(string protocolVersion)
    {
        var id = Guid.NewGuid();
        var threadId = Guid.NewGuid();
        var calls = new ConcurrentQueue<string>();
        var metadata = "first";
        object Respond(string method, JsonElement parameters)
        {
            calls.Enqueue(method);
            if (method == "project/list") return new { data = new[] { Project() } };
            if (method == "thread/metadata/update") return new { thread = new { id = threadId } };
            if (method == "project/import") Assert.Single(parameters.GetProperty("threads").EnumerateArray());
            return new { project = Project() };
        }
        object Project() => new { id, name = "P", roots = Array.Empty<object>(), metadata = new { value = metadata } };
        await using var fixture = new Fixture(workspaceConfigRpc: Respond, protocolVersion: protocolVersion);
        await using var desktop = await fixture.OpenDesktopAsync();
        Assert.Single((await desktop.CallAsync("project/list", new { })).GetProperty("data").EnumerateArray());
        await desktop.CallAsync("project/update", new { projectId = id, name = "listed" });
        await desktop.CallAsync("project/create", new { name = "P", roots = Array.Empty<object>(), idempotencyKey = "p" });
        await desktop.CallAsync("project/import", new { name = "P", threads = new[] { threadId, threadId }, idempotencyKey = "p" });
        await desktop.CallAsync("thread/metadata/update", new { threadId, projectId = id });
        await desktop.CallAsync("project/move", new { projectId = id });
        metadata = "concurrent";
        Assert.Null(await desktop.TryCallAsync("project/update", new { projectId = id, metadata = new { value = "stale" } }));
        Assert.Equal(1, calls.Count(m => m == "project/update"));
        Assert.Null(await desktop.TryCallAsync("thread/metadata/update", new { threadId, projectId = id, gitInfo = new { branch = "x" } }));
        Assert.Equal(1, calls.Count(m => m == "thread/metadata/update"));
        await desktop.CallAsync("project/read", new { projectId = id });
        await desktop.CallAsync("project/update", new { projectId = id, name = "new" });
        await desktop.CallAsync("project/delete", new { projectId = id });
        Assert.Contains("project/delete", calls);
        Assert.All(fixture.Processes.Values, process => Assert.DoesNotContain("project/create", process.Methods));
    }

    [Fact]
    public async Task DesktopProjectsDoNotEnableWritesOnAnUnqualifiedProtocol()
    {
        var calls = new ConcurrentQueue<string>();
        await using var fixture = new Fixture(protocolVersion: "0.177.5", workspaceConfigRpc: (method, _) =>
        {
            calls.Enqueue(method);
            return new { };
        });
        await using var desktop = await fixture.OpenDesktopAsync();
        Assert.Null(await desktop.TryCallAsync("project/create", new { name = "P", roots = Array.Empty<object>() }));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task DesktopShutdownReservationVerifiesBothOwnersAndBlocksNewWorkUntilReleased()
    {
        await using var fixture = new Fixture(durableRollouts: true);
        var mux = fixture.Router;
        await using var desktop = await fixture.OpenDesktopAsync();
        var a = await desktop.StartThreadAsync();
        mux.SetDefaultProfile(fixture.B);
        var b = await desktop.StartThreadAsync();
        fixture.Goals[b] = "paused";
        var connection = Assert.IsType<Guid>(mux.GetDesktopStatus().ConnectionId);

        using (await mux.ReserveDesktopShutdownAsync(connection, fixture.Token))
        {
            Assert.All(fixture.Processes.Values, worker => Assert.Contains("thread/goal/get", worker.Methods));
            Assert.Null(await desktop.TryCallAsync("turn/start", new { threadId = a }));
            await Assert.ThrowsAsync<CodexMultiplexerException>(() => mux.RequestAsync("thread/start",
                cancellationToken: fixture.Token));
            await Assert.ThrowsAsync<CodexMultiplexerException>(() => mux.ReserveDesktopShutdownAsync(connection, fixture.Token));
            Assert.Throws<CodexMultiplexerException>(() => mux.SetDefaultProfile(fixture.A));
            Assert.All(fixture.Processes.Values, worker => Assert.Empty(worker.TurnStarts));
        }

        await desktop.CallAsync("turn/start", new { threadId = a });
        Assert.Single(fixture.Processes[fixture.A].TurnStarts);
        Assert.Empty(fixture.Processes[fixture.B].TurnStarts);
        await Assert.ThrowsAsync<CodexMultiplexerException>(() => mux.ReserveDesktopShutdownAsync(connection, fixture.Token));
    }

    [Fact]
    public async Task DesktopShutdownRefusesAnActiveGoalWithoutClosingTransport()
    {
        await using var fixture = new Fixture(durableRollouts: true);
        var mux = fixture.Router;
        await using var desktop = await fixture.OpenDesktopAsync();
        var thread = await desktop.StartThreadAsync();
        fixture.Goals[thread] = "active";
        var connection = Assert.IsType<Guid>(mux.GetDesktopStatus().ConnectionId);

        await Assert.ThrowsAsync<CodexMultiplexerException>(() => mux.ReserveDesktopShutdownAsync(Guid.NewGuid(), fixture.Token));
        await Assert.ThrowsAsync<CodexMultiplexerException>(() => mux.ReserveDesktopShutdownAsync(connection, fixture.Token));
        Assert.Contains("thread/goal/get", fixture.Processes[fixture.A].Methods);
        Assert.False(fixture.Processes[fixture.A].HasExited);
        Assert.True(mux.GetDesktopStatus().Initialized);
        fixture.Goals[thread] = "paused";
        using var reservation = await mux.ReserveDesktopShutdownAsync(connection, fixture.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DesktopShutdownProbeReleasesAdmissionAfterCancellationOrDisconnect(bool disconnect)
    {
        await using var fixture = new Fixture(durableRollouts: true);
        var mux = fixture.Router;
        await using var desktop = await fixture.OpenDesktopAsync();
        _ = await desktop.StartThreadAsync();
        var connection = Assert.IsType<Guid>(mux.GetDesktopStatus().ConnectionId);
        var worker = fixture.Processes[fixture.A];
        var block = worker.BlockGoalRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        var probe = mux.ReserveDesktopShutdownAsync(connection, stop.Token);
        try
        {
            await worker.GoalReadReceived.Task.WaitAsync(fixture.Token);
            if (disconnect)
            {
                await desktop.DisposeAsync();
                await fixture.WaitForDesktopDisconnectAsync();
            }
            else stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.WaitAsync(TimeSpan.FromSeconds(2), fixture.Token));
        }
        finally { block.TrySetResult(); }
        if (disconnect)
        {
            await using var replacement = await fixture.OpenDesktopAsync();
            Assert.NotEqual(connection, mux.GetDesktopStatus().ConnectionId);
            using var reserved = await mux.ReserveDesktopShutdownAsync(mux.GetDesktopStatus().ConnectionId!.Value, fixture.Token);
        }
        else
        {
            using var reserved = await mux.ReserveDesktopShutdownAsync(connection, fixture.Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DesktopShutdownRefusesUnresolvedJournalsWithoutRecoveringThem(bool logical)
    {
        await using var fixture = new Fixture(durableRollouts: true);
        var mux = fixture.Router;
        await using var desktop = await fixture.OpenDesktopAsync();
        var thread = await desktop.StartThreadAsync();
        var connection = Assert.IsType<Guid>(mux.GetDesktopStatus().ConnectionId);
        var workspace = new CodexManagedWorkspace(Path.GetDirectoryName(fixture.WorkspaceConfigPath)!);
        var directory = logical ? workspace.LogicalReplacementsDirectory : workspace.ReplacementIntentsDirectory;
        Directory.CreateDirectory(directory);
        var journal = Path.Combine(directory, logical ? ".incomplete.tmp" : $"{thread:D}.json");
        const string contents = "unverified fixture journal";
        File.WriteAllText(journal, contents);

        var refused = await Assert.ThrowsAsync<CodexMultiplexerException>(() =>
            mux.ReserveDesktopShutdownAsync(connection, fixture.Token));
        Assert.Contains("replacement", refused.Message, StringComparison.Ordinal);
        Assert.Equal(contents, File.ReadAllText(journal));
        Assert.True(mux.GetDesktopStatus().Initialized);

        File.Delete(journal);
        using var reservation = await mux.ReserveDesktopShutdownAsync(connection, fixture.Token);
    }

    [Fact]
    public async Task DesktopShutdownCannotPassAnAdmittedButUnansweredThreadStart()
    {
        await using var fixture = new Fixture(durableRollouts: true);
        var mux = fixture.Router;
        await using var desktop = await fixture.OpenDesktopAsync();
        var connection = Assert.IsType<Guid>(mux.GetDesktopStatus().ConnectionId);
        var worker = fixture.Processes[fixture.A];
        var block = worker.BlockStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = desktop.StartThreadAsync();
        try
        {
            await worker.StartReceived.Task.WaitAsync(fixture.Token);
            await Assert.ThrowsAsync<CodexMultiplexerException>(() => mux.ReserveDesktopShutdownAsync(connection, fixture.Token));
        }
        finally { block.TrySetResult(); }
        _ = await start;
        using var reservation = await mux.ReserveDesktopShutdownAsync(connection, fixture.Token);
    }

    [Fact]
    public async Task ColdApiUsageOnlyPreparesTheAdmittedDefaultAndNeverLaunchesAWorker()
    {
        await using var fixture = new Fixture(apiUsage: true);
        var mux = fixture.Router;
        var official = mux.DefaultProfileId;
        await mux.RefreshDefaultApiUsageAsync(Guid.NewGuid(), mux.ReadAdmission().Revision, fixture.A, fixture.Token);
        Assert.Null(mux.ReadDefaultApiUsageBinding());
        Assert.Empty(fixture.Prepared);

        await using var desktop = await fixture.OpenDesktopAsync();
        await mux.WaitForDesktopAsync(fixture.Token);
        var connection = Assert.IsType<Guid>(mux.GetDesktopStatus().ConnectionId);
        Assert.Equal(official, Assert.Single(fixture.Prepared.Keys));
        mux.SetDefaultProfile(fixture.A);
        var start = mux.ReadAdmission();
        Assert.Null(mux.ReadDefaultRevisionStatus());
        await mux.RefreshDefaultApiUsageAsync(connection, start.Revision, fixture.B, fixture.Token);
        Assert.False(fixture.Prepared.ContainsKey(fixture.B));
        Assert.False(fixture.Prepared.ContainsKey(fixture.A));
        await mux.RefreshDefaultApiUsageAsync(connection, start.Revision, fixture.A, fixture.Token);
        var a = Assert.IsType<CodexDesktopApiUsageBinding>(mux.ReadDefaultApiUsageBinding());
        Assert.Equal(new(connection, start.Revision, fixture.A, mux.GetRevision(fixture.A).Applied.RevisionId), a.Scope);
        Assert.Equal(a.Scope.ConfigurationRevision, mux.ReadDefaultRevisionStatus()?.Applied.RevisionId);
        Assert.Equal(fixture.A, a.CredentialReference);

        mux.SetDefaultProfile(fixture.B);
        var next = mux.ReadAdmission();
        Assert.Null(mux.ReadDefaultRevisionStatus());
        Assert.Null(mux.ReadDefaultApiUsageBinding());
        await mux.RefreshDefaultApiUsageAsync(connection, start.Revision, fixture.B, fixture.Token);
        Assert.False(fixture.Prepared.ContainsKey(fixture.B));
        await mux.RefreshDefaultApiUsageAsync(connection, next.Revision, fixture.B, fixture.Token);
        Assert.Equal(fixture.B, mux.ReadDefaultApiUsageBinding()?.Scope.ProfileId);
        Assert.Equal(fixture.B, mux.ReadDefaultRevisionStatus()?.Applied.ProfileId);

        mux.SetDefaultProfile(official);
        await mux.RefreshDefaultApiUsageAsync(connection, mux.ReadAdmission().Revision, official, fixture.Token);
        Assert.Null(mux.ReadDefaultApiUsageBinding());

        mux.SetDefaultProfile(fixture.A);
        Assert.NotEqual(a.Scope, mux.ReadDefaultApiUsageBinding()?.Scope);
        var disabled = await mux.UpdateAdmissionAsync(mux.ReadAdmission().Revision,
            fixture.Registrations.Select(entry => entry.ProfileId == fixture.A ? entry with { Enabled = false } : entry),
            cancellationToken: fixture.Token);
        Assert.Null(disabled.DefaultProfileId);
        Assert.Null(mux.ReadDefaultRevisionStatus());
        await mux.RefreshDefaultApiUsageAsync(connection, disabled.Revision, fixture.A, fixture.Token);
        Assert.Null(mux.ReadDefaultApiUsageBinding());
        Assert.Equal(official, Assert.Single(fixture.Processes.Keys));
        Assert.Equal(official, Assert.Single(mux.GetWorkers()).ProfileId);
        Assert.Equal(3, fixture.Prepared.Count);
        Assert.All(fixture.Prepared.Values, count => Assert.Equal(1, count));
    }

    [Fact]
    public async Task DesktopUsageFollowsTheVerifiedChatAndLeavesTheOfficialViewNative()
    {
        await using var fixture = new Fixture(apiUsage: true);
        var mux = fixture.Router;
        await using var desktop = await fixture.OpenDesktopAsync();
        await mux.WaitForDesktopAsync(fixture.Token);
        var officialThread = await desktop.StartThreadAsync();

        mux.SetDefaultProfile(fixture.A);
        await mux.RefreshDesktopApiUsageAsync(fixture.Token);
        var aDefault = Assert.IsType<CodexDesktopApiUsageBinding>(mux.ReadDesktopApiUsageBinding());
        Assert.Null(aDefault.Scope.LogicalThreadId);
        Assert.Equal(fixture.A, aDefault.Scope.ProfileId);
        var aThread = await desktop.StartThreadAsync();
        mux.SetDesktopThread(aThread);
        mux.SetDefaultProfile(fixture.B);
        await mux.RefreshDesktopApiUsageAsync(fixture.Token);
        var aChat = Assert.IsType<CodexDesktopApiUsageBinding>(mux.ReadDesktopApiUsageBinding());
        Assert.Equal(fixture.A, aChat.Scope.ProfileId);
        Assert.Equal(aThread, aChat.Scope.LogicalThreadId);
        Assert.NotEqual(aDefault.Scope.Marker, aChat.Scope.Marker);
        Assert.False(fixture.Processes.ContainsKey(fixture.B));

        mux.SetDesktopThread(officialThread);
        await mux.RefreshDesktopApiUsageAsync(fixture.Token);
        Assert.Null(mux.ReadDesktopApiUsageBinding());
        mux.SetDesktopThread(null);
        await mux.RefreshDesktopApiUsageAsync(fixture.Token);
        var b = Assert.IsType<CodexDesktopApiUsageBinding>(mux.ReadDesktopApiUsageBinding());
        Assert.Equal(fixture.B, b.Scope.ProfileId);
        Assert.Null(b.Scope.LogicalThreadId);
        Assert.NotEqual(aChat.Scope.Marker, b.Scope.Marker);
        Assert.False(fixture.Processes.ContainsKey(fixture.B));
    }

    [Fact]
    public async Task ColdApiUsageDoesNotPublishTheOldRevisionAfterAnInvalidChange()
    {
        await using var fixture = new Fixture(apiUsage: true);
        var mux = fixture.Router;
        var official = mux.DefaultProfileId;
        await using var desktop = await fixture.OpenDesktopAsync();
        await mux.WaitForDesktopAsync(fixture.Token);
        var connection = Assert.IsType<Guid>(mux.GetDesktopStatus().ConnectionId);
        mux.SetDefaultProfile(fixture.A);
        var revision = mux.ReadAdmission().Revision;
        await mux.RefreshDefaultApiUsageAsync(connection, revision, fixture.A, fixture.Token);
        var initial = Assert.IsType<CodexDesktopApiUsageBinding>(mux.ReadDefaultApiUsageBinding());
        var path = fixture.PreparedFiles[fixture.A].ConfigurationPath;
        var source = await File.ReadAllTextAsync(path, fixture.Token);

        await File.WriteAllTextAsync(path, source + "\nmodel = [", fixture.Token);
        await mux.RefreshDefaultApiUsageAsync(connection, revision, fixture.A, fixture.Token);
        Assert.Null(mux.ReadDefaultApiUsageBinding());
        Assert.Equal(CodexProfileRevisionState.InvalidSource, mux.GetRevision(fixture.A).State);

        await File.WriteAllTextAsync(path, source + "\n# new canonical revision\n", fixture.Token);
        await mux.RefreshDefaultApiUsageAsync(connection, revision, fixture.A, fixture.Token);
        var recovered = Assert.IsType<CodexDesktopApiUsageBinding>(mux.ReadDefaultApiUsageBinding());
        Assert.NotEqual(initial.Scope.ConfigurationRevision, recovered.Scope.ConfigurationRevision);
        Assert.Equal(initial.CredentialRevision, recovered.CredentialRevision);
        Assert.Equal(official, Assert.Single(fixture.Processes.Keys));
    }

    [Fact]
    public async Task DesktopReadinessWaitsForTheVerifiedFrontendWithoutPreparingWorkers()
    {
        await using var fixture = new Fixture();
        using var abandoned = new CancellationTokenSource();
        var ready = fixture.Router.WaitForDesktopAsync(fixture.Token);
        var cancelledWait = fixture.Router.WaitForDesktopAsync(abandoned.Token);
        Assert.False(ready.IsCompleted);
        Assert.Empty(fixture.Prepared);

        abandoned.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWait);
        Assert.False(ready.IsCompleted);

        await using var desktop = await fixture.OpenDesktopAsync();
        await ready;
        Assert.True(fixture.Router.GetDesktopStatus().Initialized);
    }

    [Fact]
    public async Task DisposingBeforeFrontendInitializationCancelsTheReadinessWait()
    {
        await using var fixture = new Fixture();
        var ready = fixture.Router.WaitForDesktopAsync();
        Assert.False(ready.IsCompleted);

        await fixture.Router.DisposeAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ready.WaitAsync(fixture.Token));
    }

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
        fixture.Router.RequireDesktopDraftStarts();
        var draft = Guid.NewGuid().ToString("D");
        fixture.Router.SetDesktopComposer(connection, initial.Revision, null, fixture.B, draft);
        var b = await desktop.StartThreadAsync(DraftParameters(draft,
            fixture.Router.IssueDesktopDraftStart(connection, initial.Revision, draft, fixture.B)!));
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
    public async Task DesktopStartOwnsItsDraftRatherThanTheNextComposerAndCannotReplay()
    {
        await using var fixture = new Fixture();
        fixture.Router.RequireDesktopDraftStarts();
        await using var desktop = await fixture.OpenDesktopAsync();
        var connection = Assert.IsType<Guid>(fixture.Router.GetDesktopStatus().ConnectionId);
        var revision = fixture.Router.ReadAdmission().Revision;
        var pinned = Guid.NewGuid().ToString("D");
        var following = Guid.NewGuid().ToString("D");
        fixture.Router.SetDesktopComposer(connection, revision, null, fixture.B, pinned);
        Assert.Null(fixture.Router.IssueDesktopDraftStart(connection, revision, following, fixture.B));
        var firstGrant = Assert.IsType<string>(fixture.Router.IssueDesktopDraftStart(connection, revision, pinned, fixture.B));
        fixture.Router.SetDesktopComposer(connection, revision, null, null, following);
        var secondGrant = Assert.IsType<string>(fixture.Router.IssueDesktopDraftStart(connection, revision, following, null));

        var noMarker = Property(await desktop.CallFrameAsync("thread/start", new { }), "error");
        Assert.Equal(-32600, Property(noMarker, "code").GetInt32());
        Assert.EndsWith("(draft.MarkerMissing)", ReadString(noMarker, "message"));
        var mismatched = Property(await desktop.CallFrameAsync("thread/start", DraftParameters(following, firstGrant)), "error");
        var mismatchMessage = Assert.IsType<string>(ReadString(mismatched, "message"));
        Assert.EndsWith("(draft.GrantMismatch)", mismatchMessage);
        Assert.DoesNotContain(following, mismatchMessage);
        Assert.DoesNotContain(firstGrant, mismatchMessage);
        Assert.Null(await desktop.TryCallAsync("thread/start", DraftParameters(pinned, Guid.NewGuid().ToString("N"))));
        Assert.DoesNotContain(fixture.B, fixture.Prepared.Keys);
        Assert.Empty(fixture.Threads);
        await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.Router.RequestAsync("thread/start",
            JsonSerializer.SerializeToElement(DraftParameters(pinned, firstGrant)), profileId: fixture.B, cancellationToken: fixture.Token));

        var chatB = await desktop.StartThreadAsync(DraftParameters(pinned, firstGrant));
        var chatA = await desktop.StartThreadAsync(DraftParameters(following, secondGrant));
        Assert.Equal(fixture.B, fixture.Router.FindThreadOwner(chatB)?.ProfileId);
        Assert.Equal(fixture.A, fixture.Router.FindThreadOwner(chatA)?.ProfileId);
        Assert.Equal("medium", ReadString(Property(Assert.Single(fixture.Processes[fixture.B].ThreadStarts), "config"), "model_reasoning_effort"));
        Assert.Equal(JsonValueKind.Undefined,
            Property(Property(Assert.Single(fixture.Processes[fixture.B].ThreadStarts), "config"),
                CodexAppServerMultiplexer.DesktopDraftStartField).ValueKind);
        Assert.Null(await desktop.TryCallAsync("thread/start", DraftParameters(pinned, firstGrant)));
        Assert.Equal(2, fixture.Threads.Count);
    }

    [Theory]
    [InlineData(105, true)]
    [InlineData(120, false)]
    public async Task DesktopDraftRenewalPreservesItsInFlightTicket(int sendAtSeconds, bool firstTicketIsCurrent)
    {
        var clock = new DraftClock();
        await using var fixture = new Fixture(draftTimeProvider: clock);
        var router = fixture.Router;
        router.RequireDesktopDraftStarts();
        await using var desktop = await fixture.OpenDesktopAsync();
        var connection = Assert.IsType<Guid>(router.GetDesktopStatus().ConnectionId);
        var revision = router.ReadAdmission().Revision;
        var draft = Guid.NewGuid().ToString("D");
        router.SetDesktopComposer(connection, revision, null, fixture.B, draft);
        var firstTicket = Assert.IsType<string>(router.IssueDesktopDraftStart(connection, revision, draft, fixture.B));

        clock.Advance(TimeSpan.FromSeconds(95));
        var renewedTicket = Assert.IsType<string>(router.IssueDesktopDraftStart(connection, revision, draft, fixture.B));
        Assert.NotEqual(firstTicket, renewedTicket);
        clock.Advance(TimeSpan.FromSeconds(sendAtSeconds - 95));

        if (!firstTicketIsCurrent)
        {
            var expired = await desktop.CallFrameAsync("thread/start", DraftParameters(draft, firstTicket));
            Assert.EndsWith("(draft.GrantStale)", ReadString(Property(expired, "error"), "message"));
            Assert.Empty(fixture.Threads);
        }

        var activeTicket = firstTicketIsCurrent ? firstTicket : renewedTicket;
        var response = await desktop.CallFrameAsync("thread/start", DraftParameters(draft, activeTicket));
        Assert.False(response.TryGetProperty("error", out var error), ReadString(error, "message"));
        var thread = Assert.IsType<Guid>(ReadThreadId(Property(response, "result")));
        Assert.Equal(fixture.B, router.FindThreadOwner(thread)?.ProfileId);
        Assert.Null(await desktop.TryCallAsync("thread/start", DraftParameters(draft, firstTicket)));
        Assert.Null(await desktop.TryCallAsync("thread/start", DraftParameters(draft, renewedTicket)));
        Assert.Single(fixture.Processes[fixture.B].ThreadStarts);
    }

    [Fact]
    public async Task DesktopStartRejectsOldSelectionAfterRepinDefaultOrMembershipChange()
    {
        var clock = new DraftClock();
        await using var fixture = new Fixture(draftTimeProvider: clock);
        fixture.Router.RequireDesktopDraftStarts();
        await using var desktop = await fixture.OpenDesktopAsync();
        var connection = Assert.IsType<Guid>(fixture.Router.GetDesktopStatus().ConnectionId);
        var revision = fixture.Router.ReadAdmission().Revision;
        var draft = Guid.NewGuid().ToString("D");
        fixture.Router.SetDesktopComposer(connection, revision, null, fixture.B, draft);
        var old = Assert.IsType<string>(fixture.Router.IssueDesktopDraftStart(connection, revision, draft, fixture.B));
        clock.Advance(TimeSpan.FromSeconds(95));
        var renewed = Assert.IsType<string>(fixture.Router.IssueDesktopDraftStart(connection, revision, draft, fixture.B));
        Assert.NotEqual(old, renewed);
        fixture.Router.SetDesktopComposer(connection, revision, null, null, draft);
        Assert.Null(await desktop.TryCallAsync("thread/start", DraftParameters(draft, old)));
        Assert.Null(await desktop.TryCallAsync("thread/start", DraftParameters(draft, renewed)));
        old = Assert.IsType<string>(fixture.Router.IssueDesktopDraftStart(connection, revision, draft, null));
        fixture.Router.SetDefaultProfile(fixture.B, revision, null);
        Assert.Null(await desktop.TryCallAsync("thread/start", DraftParameters(draft, old)));
        revision = fixture.Router.ReadAdmission().Revision;
        var fresh = Assert.IsType<string>(fixture.Router.IssueDesktopDraftStart(connection, revision, draft, null));
        await fixture.Router.UpdateAdmissionAsync(revision,
            fixture.Registrations.Select(entry => entry.ProfileId == fixture.B ? entry with { Enabled = false } : entry),
            cancellationToken: fixture.Token);
        Assert.Null(await desktop.TryCallAsync("thread/start", DraftParameters(draft, fresh)));
        Assert.DoesNotContain(fixture.B, fixture.Prepared.Keys);
        Assert.Empty(fixture.Threads);
    }

    [Fact]
    public async Task RepinningAnUnsentDesktopDraftPreservesItsFirstTurnInputAndCreatesOnlyOneThread()
    {
        await using var fixture = new Fixture();
        var router = fixture.Router;
        router.RequireDesktopDraftStarts();
        await using var desktop = await fixture.OpenDesktopAsync();
        var connection = Assert.IsType<Guid>(router.GetDesktopStatus().ConnectionId);
        var revision = router.ReadAdmission().Revision;
        var draft = Guid.NewGuid().ToString("D");
        var image = Path.Combine(fixture.Project, "synthetic-attachment.png");
        File.WriteAllBytes(image, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/zekAAAAASUVORK5CYII="));
        var input = new object[]
        {
            new { type = "text", text = "Use the attached synthetic image.", text_elements = Array.Empty<object>() },
            new { type = "localImage", path = image },
        };

        router.SetDesktopComposer(connection, revision, null, null, draft);
        var old = Assert.IsType<string>(router.IssueDesktopDraftStart(connection, revision, draft, null));
        router.SetDesktopComposer(connection, revision, null, fixture.B, draft);
        Assert.Null(await desktop.TryCallAsync("thread/start", DraftParameters(draft, old)));
        Assert.Empty(fixture.Threads);
        Assert.DoesNotContain(fixture.B, fixture.Prepared.Keys);

        var current = Assert.IsType<string>(router.IssueDesktopDraftStart(connection, revision, draft, fixture.B));
        var thread = await desktop.StartThreadAsync(DraftParameters(draft, current));
        await desktop.CallAsync("turn/start", new { threadId = thread, input });
        Assert.Equal(fixture.B, router.FindThreadOwner(thread)?.ProfileId);
        Assert.Equal(fixture.B, router.GetExecution(thread)?.ProfileId);
        Assert.Empty(fixture.Processes[fixture.A].ThreadStarts);
        Assert.Empty(fixture.Processes[fixture.A].TurnStarts);
        Assert.Single(fixture.Processes[fixture.B].ThreadStarts);
        var delivered = Assert.Single(fixture.Processes[fixture.B].TurnStarts);
        Assert.Equal(thread, ReadThreadId(delivered));
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(input), Property(delivered, "input")));

        Assert.Null(await desktop.TryCallAsync("thread/start", DraftParameters(draft, current)));
        var list = await desktop.CallAsync("thread/list", new { limit = 20 });
        Assert.Equal(thread, Assert.Single(list.GetProperty("data").EnumerateArray()).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task ARevisitedDisabledDraftStaysPinnedWithoutStartingWorkUntilExplicitlyChanged()
    {
        await using var fixture = new Fixture();
        var router = fixture.Router;
        router.RequireDesktopDraftStarts();
        await using var desktop = await fixture.OpenDesktopAsync();
        var connection = Assert.IsType<Guid>(router.GetDesktopStatus().ConnectionId);
        var revision = router.ReadAdmission().Revision;
        var draft = Guid.NewGuid().ToString("D");
        router.SetDesktopComposer(connection, revision, null, fixture.B, draft);
        var old = Assert.IsType<string>(router.IssueDesktopDraftStart(connection, revision, draft, fixture.B));
        router.SetDesktopComposer(connection, revision, null, null, Guid.NewGuid().ToString("D"));

        var disabled = await router.UpdateAdmissionAsync(revision, fixture.Registrations.Select(entry =>
            entry.ProfileId == fixture.B ? entry with { Enabled = false } : entry), cancellationToken: fixture.Token);
        Assert.Throws<CodexMultiplexerException>(() => router.SetDesktopComposer(connection, disabled.Revision, null, fixture.B, draft));
        router.SetDesktopComposer(connection, disabled.Revision, null, fixture.B, draft, restoreDraftPin: true);
        Assert.Null(router.IssueDesktopDraftStart(connection, disabled.Revision, draft, fixture.B));
        Assert.Null(await desktop.TryCallAsync("thread/start", DraftParameters(draft, old)));
        Assert.Null(await desktop.TryCallAsync("thread/start", new { }));
        Assert.Null(await desktop.TryCallAsync("model/list", new { }));
        Assert.Empty(fixture.Processes[fixture.A].ThreadStarts);
        Assert.DoesNotContain("model/list", fixture.Processes[fixture.A].Methods);
        Assert.DoesNotContain(fixture.B, fixture.Prepared.Keys);

        router.SetDesktopComposer(connection, disabled.Revision, null, null, draft);
        var followingDefault = Assert.IsType<string>(router.IssueDesktopDraftStart(connection, disabled.Revision, draft, null));
        var thread = await desktop.StartThreadAsync(DraftParameters(draft, followingDefault));
        Assert.Equal(fixture.A, router.FindThreadOwner(thread)?.ProfileId);
        Assert.Single(fixture.Threads);
    }

    [Fact]
    public async Task LateRendererDetachCannotClearTheCurrentComposerOrUseAnOldDraftGrant()
    {
        await using var fixture = new Fixture();
        var router = fixture.Router;
        router.RequireDesktopDraftStarts();
        var revision = router.ReadAdmission().Revision;
        var draft = Guid.NewGuid().ToString("D");
        Guid previousConnection;
        string previousTicket;
        await using (var first = await fixture.OpenDesktopAsync())
        {
            previousConnection = Assert.IsType<Guid>(router.GetDesktopStatus().ConnectionId);
            router.SetDesktopComposer(previousConnection, revision, null, null, draft);
            previousTicket = Assert.IsType<string>(router.IssueDesktopDraftStart(previousConnection, revision, draft, null));
        }
        await fixture.WaitForDesktopDisconnectAsync();

        await using var current = await fixture.OpenDesktopAsync();
        var connection = Assert.IsType<Guid>(router.GetDesktopStatus().ConnectionId);
        Assert.NotEqual(previousConnection, connection);
        router.SetDesktopComposer(connection, revision, null, fixture.B, draft);
        var ticket = Assert.IsType<string>(router.IssueDesktopDraftStart(connection, revision, draft, fixture.B));
        router.DetachDesktopComposer(previousConnection);
        Assert.Equal(ticket, router.IssueDesktopDraftStart(connection, revision, draft, fixture.B));
        Assert.Null(await current.TryCallAsync("thread/start", DraftParameters(draft, previousTicket)));
        var thread = await current.StartThreadAsync(DraftParameters(draft, ticket));
        Assert.Equal(fixture.B, router.FindThreadOwner(thread)?.ProfileId);

        var nextDraft = Guid.NewGuid().ToString("D");
        router.SetDesktopComposer(connection, revision, null, fixture.B, nextDraft);
        var revoked = Assert.IsType<string>(router.IssueDesktopDraftStart(connection, revision, nextDraft, fixture.B));
        router.DetachDesktopComposer(connection);
        Assert.Null(router.IssueDesktopDraftStart(connection, revision, nextDraft, fixture.B));
        Assert.Null(await current.TryCallAsync("thread/start", DraftParameters(nextDraft, revoked)));
        Assert.Single(fixture.Threads);
    }

    private static object DraftParameters(string draftId, string ticket) => new
    {
        config = new Dictionary<string, object>
        {
            [CodexAppServerMultiplexer.DesktopDraftStartField] = new { draftId, ticket },
            ["model_reasoning_effort"] = "medium",
        },
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AtomicProfileSaveWaitsForActiveWorkAndRotatesOnlyItsWorker(bool withActiveGoal)
    {
        await using var fixture = new Fixture(withDefaults: true, durableRollouts: true);
        var mux = fixture.Router;
        Assert.Null(mux.ReadRunningRevisionId(fixture.A));
        await using var desktop = await fixture.OpenDesktopAsync();
        var a = await desktop.StartThreadAsync();
        mux.SetDefaultProfile(fixture.B);
        var b = await desktop.StartThreadAsync();
        var oldA = fixture.Processes[fixture.A];
        var oldB = fixture.Processes[fixture.B];
        var revisionA = Assert.IsType<string>(mux.ReadRunningRevisionId(fixture.A));
        var revisionB = Assert.IsType<string>(mux.ReadRunningRevisionId(fixture.B));
        var path = fixture.PreparedFiles[fixture.A].ConfigurationPath;
        var source = await File.ReadAllTextAsync(path, fixture.Token);
        await desktop.CallAsync("turn/start", new { threadId = a, input = Array.Empty<object>() });
        await desktop.CallAsync("turn/start", new { threadId = b, input = Array.Empty<object>() });
        if (withActiveGoal) fixture.Goals[a] = "active";

        await SaveAsync("model_context_window = [");
        await WaitAsync(() => mux.GetRevision(fixture.A).State == CodexProfileRevisionState.InvalidSource);
        Assert.Equal(revisionA, mux.ReadRunningRevisionId(fixture.A));
        Assert.False(oldA.HasExited);

        await SaveAsync(source + "\nmodel_context_window = 272000\nmodel_auto_compact_token_limit = 244800\n");
        await WaitAsync(() => mux.GetRevision(fixture.A) is { State: CodexProfileRevisionState.Pending, Desired: not null });
        Assert.Equal(revisionA, mux.ReadRunningRevisionId(fixture.A));
        Assert.Equal(revisionA, mux.GetExecution(a)?.RevisionId);
        Assert.Equal(revisionB, mux.ReadRunningRevisionId(fixture.B));

        await desktop.CallAsync("turn/interrupt", new { threadId = a, turnId = "same-native-turn-id" });
        await desktop.ReadAsync(frame => ReadString(frame, "method") == "turn/completed");
        if (withActiveGoal)
        {
            await oldA.ActiveGoalRead.Task.WaitAsync(fixture.Token);
            Assert.Equal(CodexProfileRevisionState.Pending, mux.GetRevision(fixture.A).State);
            Assert.False(oldA.HasExited);
            fixture.Goals[a] = "paused";
            await oldA.EmitAsync("thread/goal/updated", new { threadId = a, goal = new { threadId = a, status = "paused" } });
        }
        await WaitAsync(() => mux.ReadRunningRevisionId(fixture.A) is { } current && current != revisionA &&
            mux.GetRevision(fixture.A).State == CodexProfileRevisionState.Current);
        Assert.True(oldA.HasExited);
        var replacement = fixture.Processes[fixture.A];
        Assert.NotSame(oldA, replacement);
        Assert.Equal(272000L, replacement.LaunchSettings?.ContextWindow);
        Assert.Equal(244800L, replacement.LaunchSettings?.AutoCompactTokenLimit);
        Assert.Same(oldB, fixture.Processes[fixture.B]);
        Assert.Equal(revisionB, mux.ReadDefaultRevisionStatus()?.Applied.RevisionId);
        Assert.Equal(fixture.A, mux.FindThreadOwner(a)?.ProfileId);
        Assert.Equal(fixture.B, mux.FindThreadOwner(b)?.ProfileId);

        await desktop.CallAsync("turn/start", new { threadId = a, input = Array.Empty<object>() });
        Assert.Single(replacement.TurnStarts);
        Assert.Equal(mux.ReadRunningRevisionId(fixture.A), mux.GetExecution(a)?.RevisionId);
        Assert.Single(oldB.TurnStarts);
        Assert.Equal(revisionB, mux.GetExecution(b)?.RevisionId);

        async Task SaveAsync(string contents)
        {
            await File.WriteAllTextAsync(path + ".tmp", contents, fixture.Token);
            File.Move(path + ".tmp", path, overwrite: true);
        }

        async Task WaitAsync(Func<bool> verify)
        {
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (!verify())
            {
                Assert.True(DateTime.UtcNow < deadline,
                    $"Revision state: {mux.GetRevision(fixture.A).State}; active execution: {mux.GetExecution(a) is not null}; " +
                    $"first worker: {string.Join(", ", oldA.Methods)}; latest worker: {string.Join(", ", fixture.Processes[fixture.A].Methods)}");
                await Task.Delay(25, fixture.Token);
            }
        }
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
    public async Task ReconnectedDesktopCannotAnswerAnOldApprovalOrRouteItToAnotherWorker()
    {
        await using var fixture = new Fixture();
        const string turn = "same-native-turn-id";
        Guid a;
        JsonElement staleId;
        await using (var previous = await fixture.OpenDesktopAsync())
        {
            a = await previous.StartThreadAsync();
            await previous.CallAsync("turn/start", new { threadId = a });
            await fixture.Processes[fixture.A].ApprovalAsync(a, turn);
            var offer = await previous.ReadAsync(frame => ReadString(frame, "method") == "item/commandExecution/requestApproval");
            staleId = offer.GetProperty("id");
        }
        await fixture.WaitForDesktopDisconnectAsync();
        var left = fixture.Processes[fixture.A];
        var rejected = await left.ApprovalReplies.Reader.ReadAsync(fixture.Token);
        Assert.Equal(0, rejected.GetProperty("id").GetInt32());
        Assert.Contains("Desktop disconnected", rejected.GetProperty("error").GetProperty("message").GetString());

        await using var current = await fixture.OpenDesktopAsync();
        fixture.Router.SetDefaultProfile(fixture.B);
        var b = await current.StartThreadAsync();
        await current.CallAsync("turn/start", new { threadId = b });
        var right = fixture.Processes[fixture.B];
        await right.ApprovalAsync(b, turn);
        var fresh = await current.ReadAsync(frame => ReadString(frame, "method") == "item/commandExecution/requestApproval");
        var freshId = fresh.GetProperty("id");
        Assert.NotEqual(staleId.GetString(), freshId.GetString());

        await current.SendAsync(new { id = staleId, result = new { decision = "accept" } });
        await current.SendAsync(new { id = freshId, result = new { decision = "decline" } });
        var reply = await right.ApprovalReplies.Reader.ReadAsync(fixture.Token);
        Assert.Equal(0, reply.GetProperty("id").GetInt32());
        Assert.Equal("decline", reply.GetProperty("result").GetProperty("decision").GetString());
        Assert.False(left.ApprovalReplies.Reader.TryRead(out _));
        Assert.Equal(fixture.A, fixture.Router.FindThreadOwner(a)?.ProfileId);
        Assert.Equal(fixture.B, fixture.Router.FindThreadOwner(b)?.ProfileId);
        var list = await current.CallAsync("thread/list", new { limit = 20 });
        Assert.Equal(new[] { a, b }.Order(), list.GetProperty("data").EnumerateArray().Select(row => row.GetProperty("id").GetGuid()).Order());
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
    public async Task ProfileFoldersKeepDefaultThreadAndDraftScopesSeparateWithoutOpeningTheWorker()
    {
        await using var fixture = new Fixture(apiUsage: true);
        await using var desktop = await fixture.OpenDesktopAsync();
        var router = fixture.Router;
        router.SetDefaultProfile(fixture.A);
        var thread = await desktop.StartThreadAsync();
        var connection = Assert.IsType<Guid>(router.GetDesktopStatus().ConnectionId);
        var oldRevision = router.ReadAdmission().Revision;
        router.SetDefaultProfile(fixture.B);
        var revision = router.ReadAdmission().Revision;
        router.SetDesktopComposer(connection, revision, thread, null);

        var defaultFiles = router.GetDesktopProfileFiles(connection, revision, fixture.B, null, null, composer: false);
        var ownerFiles = router.GetDesktopProfileFiles(connection, revision, fixture.A, thread, null, composer: true);
        Assert.Equal(fixture.B, defaultFiles.ProfileId);
        Assert.Equal(fixture.A, ownerFiles.ProfileId);
        Assert.Equal(fixture.Registrations.Single(entry => entry.ProfileId == fixture.B).Files!.DirectoryPath, defaultFiles.DirectoryPath);
        Assert.Equal(fixture.Registrations.Single(entry => entry.ProfileId == fixture.A).Files!.DirectoryPath, ownerFiles.DirectoryPath);
        Assert.NotEqual(defaultFiles.DirectoryPath, ownerFiles.DirectoryPath);
        Assert.False(fixture.Prepared.ContainsKey(fixture.B));
        Assert.False(fixture.Processes.ContainsKey(fixture.B));
        Assert.Throws<CodexMultiplexerException>(() => router.GetDesktopProfileFiles(connection, oldRevision, fixture.A, null, null, composer: false));
        Assert.Throws<CodexMultiplexerException>(() => router.GetDesktopProfileFiles(connection, revision, fixture.A, null, null, composer: false));
        Assert.Throws<CodexMultiplexerException>(() => router.GetDesktopProfileFiles(connection, revision, fixture.B, thread, null, composer: true));
        Assert.Throws<CodexMultiplexerException>(() => router.GetDesktopProfileFiles(Guid.NewGuid(), revision, fixture.B, null, null, composer: false));

        var previousDraft = Guid.NewGuid().ToString("D");
        var currentDraft = Guid.NewGuid().ToString("D");
        router.SetDesktopComposer(connection, revision, null, fixture.A, previousDraft);
        router.SetDesktopComposer(connection, revision, null, fixture.A, currentDraft);
        Assert.Equal(fixture.A, router.GetDesktopProfileFiles(connection, revision, fixture.A, null, currentDraft, composer: true).ProfileId);
        Assert.Throws<CodexMultiplexerException>(() => router.GetDesktopProfileFiles(connection, revision, fixture.A, null, previousDraft, composer: true));
        Assert.Throws<CodexMultiplexerException>(() => router.GetDesktopProfileFiles(connection, revision, fixture.A, thread, null, composer: true));

        var disabled = await router.UpdateAdmissionAsync(revision, fixture.Registrations.Select(entry =>
            entry.ProfileId == fixture.A ? entry with { Enabled = false } : entry), cancellationToken: fixture.Token);
        router.SetDesktopComposer(connection, disabled.Revision, thread, null);
        Assert.Equal(fixture.A, router.GetDesktopProfileFiles(connection, disabled.Revision, fixture.A, thread, null, composer: true).ProfileId);
    }

    [Fact]
    public async Task DesktopDefaultsValidateTheSelectedCatalogAndRejectStaleOrExternalChanges()
    {
        await using var fixture = new Fixture(withDefaults: true);
        await using var desktop = await fixture.OpenDesktopAsync();
        var chat = await desktop.StartThreadAsync();
        await desktop.CallAsync("turn/start", new { threadId = chat });
        var accepted = Assert.IsType<CodexMultiplexerExecutionStatus>(fixture.Router.GetExecution(chat));
        fixture.Router.SetDefaultProfile(fixture.B);

        var connection = Assert.IsType<Guid>(fixture.Router.GetDesktopStatus().ConnectionId);
        Task<(string Ticket, CodexManagedDefaultsView View)> CurrentAsync() => fixture.Router.OpenDesktopDefaultsAsync(connection,
            fixture.Router.ReadAdmission().Revision, fixture.B, null, null, composer: false, fixture.Token);
        Task<JsonElement?> WriteAsync(string ticket, string key, string value, string? path = null) =>
            desktop.TryCallAsync("config/batchWrite", new
            {
                expectedVersion = ticket,
                filePath = path,
                edits = new[] { new { keyPath = key, value, mergeStrategy = "upsert" } },
            });

        var (invalidModel, view) = await CurrentAsync();
        var source = fixture.PreparedFiles[fixture.A].ConfigurationPath;
        var target = fixture.PreparedFiles[fixture.B].ConfigurationPath;
        var originalSource = await File.ReadAllBytesAsync(source, fixture.Token);
        var originalTarget = await File.ReadAllBytesAsync(target, fixture.Token);
        var model = Assert.Single(view.Models);
        Assert.Equal("default-fixture", model.Model);
        Assert.Equal("medium", view.Settings.ReasoningEffort);
        Assert.Equal(new[] { "medium", "max" }, model.Efforts.Select(option => option.Effort));

        Assert.Null(await WriteAsync(invalidModel, "model", "not-in-native-catalog"));
        Assert.Null(await WriteAsync(invalidModel, "model_reasoning_effort", "max"));
        Assert.Null(await WriteAsync((await CurrentAsync()).Ticket, "model_reasoning_effort", "max", source));
        Assert.Null(await WriteAsync((await CurrentAsync()).Ticket, "approval_policy", "never"));
        var discarded = (await CurrentAsync()).Ticket;
        fixture.Router.DiscardDesktopDefaultsTicket(connection, discarded);
        Assert.Null(await WriteAsync(discarded, "model_reasoning_effort", "max"));
        Assert.Equal(originalTarget, await File.ReadAllBytesAsync(target, fixture.Token));

        var priorDefault = (await CurrentAsync()).Ticket;
        fixture.Router.SetDefaultProfile(fixture.A);
        fixture.Router.SetDefaultProfile(fixture.B);
        Assert.Null(await WriteAsync(priorDefault, "model_reasoning_effort", "max"));

        var beforeExternalEdit = (await CurrentAsync()).Ticket;
        await File.AppendAllTextAsync(target, "# another process edited this profile\n", fixture.Token);
        var external = await File.ReadAllBytesAsync(target, fixture.Token);
        Assert.Null(await WriteAsync(beforeExternalEdit, "model_reasoning_effort", "max"));
        Assert.Equal(external, await File.ReadAllBytesAsync(target, fixture.Token));

        var saved = await WriteAsync((await CurrentAsync()).Ticket, "model_reasoning_effort", "max");
        Assert.Equal("ok", ReadString(Assert.IsType<JsonElement>(saved), "status"));
        var contents = await File.ReadAllTextAsync(target, fixture.Token);
        Assert.Contains("# another process edited this profile", contents);
        Assert.Equal("max", CodexProfileConfiguration.ReadModelSettings(contents).ReasoningEffort);
        Assert.Equal(originalSource, await File.ReadAllBytesAsync(source, fixture.Token));
        Assert.Equal(accepted, fixture.Router.GetExecution(chat));
        Assert.All(fixture.Processes.Values, process => Assert.DoesNotContain("config/batchWrite", process.Methods));
    }

    [Fact]
    public async Task DesktopPreferencesUseOnlyTheVerifiedWorkspaceUserLayer()
    {
        var path = string.Empty;
        var layerPath = string.Empty;
        var current = 0;
        var writes = new List<JsonElement>();
        var preferences = new Dictionary<string, JsonElement>
        {
            ["unrelated"] = JsonSerializer.SerializeToElement("keep")
        };
        object WorkspaceConfig(string method, JsonElement parameters)
        {
            if (method == "config/read")
            {
                return new
                {
                    layers = new[] { new {
                        name = new { type = "user", file = layerPath }, version = $"v{current}",
                        config = new { desktop = preferences },
                    } },
                };
            }

            Assert.Equal("config/batchWrite", method);
            Assert.Equal($"v{current}", ReadString(parameters, "expectedVersion"));
            Assert.Equal(JsonValueKind.Undefined, Property(parameters, "filePath").ValueKind);
            Assert.Equal(JsonValueKind.False, Property(parameters, "reloadUserConfig").ValueKind);
            var batch = parameters.GetProperty("edits");
            writes.Add(batch);
            foreach (var edit in batch.EnumerateArray())
            {
                var key = edit.GetProperty("keyPath").GetString()!["desktop.".Length..];
                var value = edit.GetProperty("value");
                if (value.ValueKind == JsonValueKind.Null) preferences.Remove(key);
                else preferences[key] = value;
            }
            return new { status = "ok", version = $"v{++current}", filePath = path };
        }

        await using var fixture = new Fixture(withDefaults: true, workspaceConfigRpc: WorkspaceConfig);
        path = layerPath = fixture.WorkspaceConfigPath;
        await using var desktop = await fixture.OpenDesktopAsync();
        var thread = await desktop.StartThreadAsync();
        await desktop.CallAsync("turn/start", new { threadId = thread });
        var active = Assert.IsType<CodexMultiplexerExecutionStatus>(fixture.Router.GetExecution(thread));
        fixture.Router.SetDefaultProfile(fixture.B);
        var profile = fixture.PreparedFiles[fixture.A].ConfigurationPath;
        var originalProfile = await File.ReadAllTextAsync(profile, fixture.Token);
        static object Edit(string key, object? value) => new { keyPath = key, value, mergeStrategy = "replace" };
        const string write = "config/batchWrite";

        var ru = Edit("desktop.localeOverride", "ru");
        var light = Edit("desktop.appearanceTheme", "light");
        const string contextKey = "desktop.show-context-window-usage";
        await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.Router.RequestAsync(write,
            JsonSerializer.SerializeToElement(new { edits = new[] { ru } }), cancellationToken: fixture.Token));
        Assert.Null(await desktop.TryCallAsync(write, new { edits = new[] { ru, Edit("approval_policy", "never") } }));
        Assert.Null(await desktop.TryCallAsync(write, new { edits = new[] { ru, ru } }));
        Assert.Null(await desktop.TryCallAsync(write, new { edits = new[] { Edit("desktop.localeOverride", "../en-US") } }));
        Assert.Null(await desktop.TryCallAsync(write, new { edits = new[] { Edit("desktop.appearanceTheme", "sepia") } }));
        Assert.Null(await desktop.TryCallAsync(write, new { edits = new[] { ru }, filePath = profile }));
        Assert.Null(await desktop.TryCallAsync(write, new { edits = new[] { light }, reloadUserConfig = true }));
        Assert.Null(await desktop.TryCallAsync(write, new { edits = new[] { ru }, expectedVersion = "another-version" }));
        Assert.Null(await desktop.TryCallAsync(write, new { edits = new[] { Edit(contextKey, "true") } }));
        Assert.Null(await desktop.TryCallAsync(write, new { edits = new[] { Edit(contextKey, true), Edit("desktop.unreviewed", true) } }));
        Assert.Null(await desktop.TryCallAsync(write, new { edits = new[] { Edit(contextKey, true), Edit("model_provider", "fixture") } }));
        var unsupported = await desktop.CallFrameAsync(write, new
        {
            edits = new[] { Edit("desktop.sansFontSize", 15), Edit("desktop.ambient-suggestions-enabled", true) },
        });
        Assert.Equal("These native Codex settings cannot be saved in Managed mode. Use Native Codex to change them there.",
            ReadString(Property(unsupported, "error"), "message"));
        var mixed = await desktop.CallFrameAsync(write, new { edits = new[] { Edit(contextKey, true), Edit("approval_policy", "never") } });
        Assert.Equal(ReadString(Property(unsupported, "error"), "message"), ReadString(Property(mixed, "error"), "message"));

        layerPath = profile;
        Assert.Null(await desktop.TryCallAsync(write, new { edits = new[] { ru } }));
        Assert.Empty(writes);
        layerPath = path;

        var saved = await desktop.CallAsync(write, new { edits = new[] { ru, light, Edit(contextKey, true) } });
        Assert.Equal("v1", ReadString(saved, "version"));
        Assert.Equal("ru", preferences["localeOverride"].GetString());
        Assert.Equal("light", preferences["appearanceTheme"].GetString());
        Assert.True(preferences["show-context-window-usage"].GetBoolean());
        var reset = await desktop.CallAsync(write, new { edits = new[] { Edit("desktop.localeOverride", null), Edit(contextKey, false) } });
        Assert.Equal("v2", ReadString(reset, "version"));
        Assert.False(preferences.ContainsKey("localeOverride"));
        Assert.False(preferences["show-context-window-usage"].GetBoolean());
        Assert.Equal("keep", preferences["unrelated"].GetString());
        Assert.Equal(originalProfile, await File.ReadAllTextAsync(profile, fixture.Token));
        Assert.Equal(active, fixture.Router.GetExecution(thread));
        var worker = Assert.Single(fixture.Processes.Values);
        Assert.DoesNotContain(write, worker.Methods);
    }

    [Fact]
    public async Task DesktopDefaultsCannotGrantAComposerThatChangedWhileTheCatalogWasLoading()
    {
        await using var fixture = new Fixture(withDefaults: true);
        await using var desktop = await fixture.OpenDesktopAsync();
        var router = fixture.Router;
        var connection = Assert.IsType<Guid>(router.GetDesktopStatus().ConnectionId);
        var revision = router.ReadAdmission().Revision;
        var originalDraft = Guid.NewGuid().ToString("D");
        var otherDraft = Guid.NewGuid().ToString("D");
        router.SetDesktopComposer(connection, revision, null, null, originalDraft);
        var worker = fixture.Processes[fixture.A];
        await Assert.ThrowsAsync<CodexMultiplexerException>(() => router.OpenDesktopDefaultsAsync(connection, revision,
            fixture.A, null, otherDraft, composer: true, fixture.Token));
        Assert.DoesNotContain("model/list", worker.Methods);

        worker.BlockCatalog = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var load = router.OpenDesktopDefaultsAsync(connection, revision, fixture.A, null, originalDraft,
            composer: true, fixture.Token);
        try
        {
            await worker.CatalogReceived.Task.WaitAsync(fixture.Token);
            router.SetDesktopComposer(connection, revision, null, null, otherDraft);
            router.SetDesktopComposer(connection, revision, null, null, originalDraft);
        }
        finally { worker.BlockCatalog.TrySetResult(); }
        await Assert.ThrowsAsync<CodexMultiplexerException>(() => load);
    }

    [Fact]
    public async Task DesktopDefaultsCannotWriteAfterNavigatingToAnotherDraftOfTheSameProfile()
    {
        await using var fixture = new Fixture(withDefaults: true);
        await using var desktop = await fixture.OpenDesktopAsync();
        var router = fixture.Router;
        var connection = Assert.IsType<Guid>(router.GetDesktopStatus().ConnectionId);
        var revision = router.ReadAdmission().Revision;
        var originalDraft = Guid.NewGuid().ToString("D");
        router.SetDesktopComposer(connection, revision, null, null, originalDraft);
        var (ticket, _) = await router.OpenDesktopDefaultsAsync(connection, revision, fixture.A, null, originalDraft,
            composer: true, fixture.Token);
        var path = fixture.PreparedFiles[fixture.A].ConfigurationPath;
        var before = await File.ReadAllBytesAsync(path, fixture.Token);
        var worker = fixture.Processes[fixture.A];
        worker.CatalogReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.BlockCatalog = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = desktop.TryCallAsync("config/batchWrite", new
        {
            expectedVersion = ticket,
            edits = new[] { new { keyPath = "model_reasoning_effort", value = "max", mergeStrategy = "upsert" } },
        });
        try
        {
            await worker.CatalogReceived.Task.WaitAsync(fixture.Token);
            router.SetDesktopComposer(connection, revision, null, null, Guid.NewGuid().ToString("D"));
        }
        finally { worker.BlockCatalog.TrySetResult(); }
        Assert.Null(await write);
        Assert.Equal(before, await File.ReadAllBytesAsync(path, fixture.Token));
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
    public async Task LateCatalogFromAnotherAccountWithSameProviderIsNotPublishedToTheNewChat()
    {
        await using var fixture = new Fixture();
        await using var desktop = await fixture.OpenDesktopAsync();
        var a = await desktop.StartThreadAsync();
        fixture.Router.SetDefaultProfile(fixture.B);
        var b = await desktop.StartThreadAsync();
        var admission = fixture.Router.ReadAdmission().Revision;
        var connection = Assert.IsType<Guid>(fixture.Router.GetDesktopStatus().ConnectionId);
        var left = fixture.Processes[fixture.A];
        var right = fixture.Processes[fixture.B];

        fixture.Router.SetDesktopComposer(connection, admission, a, null);
        left.BlockCatalog = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new { modelProvider = "openai", limit = 1 };
        var pendingA = desktop.TryCallAsync("model/list", request);
        try
        {
            await left.CatalogReceived.Task.WaitAsync(fixture.Token);
            Assert.DoesNotContain("model/list", right.Methods);
            fixture.Router.SetDesktopComposer(connection, admission, b, null);
        }
        finally { left.BlockCatalog.TrySetResult(); }

        Assert.Null(await pendingA);
        var current = await desktop.CallAsync("model/list", request);
        Assert.Equal(JsonValueKind.String, current.GetProperty("nextCursor").ValueKind);
        Assert.Single(left.Methods, method => method == "model/list");
        Assert.Single(right.Methods, method => method == "model/list");
        Assert.Equal(fixture.B, fixture.Router.DefaultProfileId);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateAccountReplyIsRefusedEvenWhenTheDefaultReturnsToTheSameWorker(bool returnToA)
    {
        await using var fixture = new Fixture(officialProfiles: true);
        await using var desktop = await fixture.OpenDesktopAsync();
        var source = await desktop.StartThreadAsync();
        fixture.Router.SetDesktopThread(source);
        var left = fixture.Processes[fixture.A];
        left.BlockRate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = desktop.TryCallAsync("account/rateLimits/read", new { });
        try
        {
            await left.RateReceived.Task.WaitAsync(fixture.Token);
            fixture.Router.SetDefaultProfile(fixture.B);
            if (returnToA) fixture.Router.SetDefaultProfile(fixture.A);
        }
        finally { left.BlockRate.TrySetResult(); }

        Assert.Null(await late);
        var account = await desktop.CallAsync("account/read", new { refreshToken = true });
        var expected = returnToA ? fixture.A : fixture.B;
        Assert.Equal(expected.ToString("D"), ReadString(Property(account, "account"), "email"));
        var auth = await desktop.CallAsync("getAuthStatus", new { includeToken = true, refreshToken = true });
        Assert.Equal("chatgptAuthTokens", ReadString(auth, "authMethod"));
        Assert.False(auth.TryGetProperty("authToken", out _));
        var receivedAuth = Assert.Single(fixture.Processes[expected].AuthParameters);
        Assert.False(receivedAuth.GetProperty("includeToken").GetBoolean());
        Assert.False(receivedAuth.GetProperty("refreshToken").GetBoolean());
        Assert.Equal(fixture.A, fixture.Router.FindThreadOwner(source)!.ProfileId);
    }

    [Theory]
    [InlineData(true, "0.177.1", true, true)]
    [InlineData(false, "0.177.1", true, false)]
    [InlineData(true, NativeVersion, true, false)]
    [InlineData(true, "0.177.4", true, false)]
    [InlineData(true, "0.179.0-alpha.5.1", true, false)]
    [InlineData(true, "0.177.1", false, false)]
    public async Task OnlyVerifiedDecemberDesktopInternalAuthReadCanReceiveOfficialToken(
        bool verifiedDesktop, string protocolVersion, bool official, bool expectsToken)
    {
        await using var fixture = new Fixture(officialProfiles: official, protocolVersion: protocolVersion);
        await using var desktop = await fixture.OpenDesktopAsync(verifiedInstalledDesktop: verifiedDesktop);
        var thread = await desktop.StartThreadAsync();
        fixture.Router.SetDesktopThread(thread);
        var id = $"desktop-auth:{Guid.NewGuid():D}";
        await desktop.SendAsync(new { id, method = "getAuthStatus", @params = new { includeToken = true, refreshToken = true } });
        var response = await desktop.ReadAsync(frame => ReadString(frame, "id") == id);
        Assert.Equal(expectsToken, Property(response, "result").TryGetProperty("authToken", out _));
        var ordinary = await desktop.CallAsync("getAuthStatus", new { includeToken = true });
        Assert.False(ordinary.TryGetProperty("authToken", out _));
        var client = await fixture.Router.RequestAsync("getAuthStatus", JsonSerializer.SerializeToElement(new { includeToken = true }));
        Assert.False(client.TryGetProperty("authToken", out _));
        var worker = fixture.Processes[fixture.A];
        Assert.Equal(new[] { expectsToken, false, false }, worker.AuthParameters.Select(p => p.GetProperty("includeToken").GetBoolean()));
        Assert.All(worker.AuthParameters, p => Assert.False(p.GetProperty("refreshToken").GetBoolean()));
    }

    [Theory]
    [InlineData("0.177.1", true, true)]
    [InlineData("0.177.1", false, false)]
    [InlineData("0.177.4", true, false)]
    public async Task AccountDiagnosticContainsOnlyClassifiedStatesForTheResponseSentToDesktop(
        string protocolVersion, bool verifiedInstalledDesktop, bool qualified)
    {
        using var diagnostics = new AccountEventListener();
        await using var fixture = new Fixture(officialProfiles: true, protocolVersion: protocolVersion);
        await using var desktop = await fixture.OpenDesktopAsync(verifiedInstalledDesktop: verifiedInstalledDesktop);
        var id = $"desktop-auth:{Guid.NewGuid():D}";
        await desktop.SendAsync(new { id, method = "getAuthStatus", @params = new { includeToken = true } });
        var frame = await desktop.ReadAsync(reply => ReadString(reply, "id") == id);
        Assert.Equal(qualified, Property(frame, "result").TryGetProperty("authToken", out _));

        var observation = await diagnostics.NextAsync(fixture.Token);
        Assert.Equal(12, observation.Count);
        Assert.All(observation, value => Assert.True(value is int or long or bool));
        Assert.Equal((int)CodexDesktopAccountDiagnostics.Operation.AuthTokenRead, observation[2]);
        Assert.Equal(qualified, observation[3]);
        Assert.True(Assert.IsType<long>(observation[5]) > 0);
        Assert.Equal((int)CodexDesktopAccountDiagnostics.Response.Reply, observation[6]);
        Assert.Equal((int)CodexDesktopAccountDiagnostics.Delivery.Sent, observation[7]);
        Assert.Equal((int)CodexDesktopAccountDiagnostics.AuthMode.ChatGptExternalTokens, observation[8]);
        Assert.Equal(qualified, observation[9]);

        await desktop.CallAsync("account/read", new { });
        observation = await diagnostics.NextAsync(fixture.Token);
        Assert.Equal((int)CodexDesktopAccountDiagnostics.Operation.AccountRead, observation[2]);
        Assert.Equal((int)CodexDesktopAccountDiagnostics.AuthMode.ChatGpt, observation[8]);
        Assert.Equal(true, observation[10]);
        Assert.Equal(false, observation[9]);
    }

    [Theory]
    [InlineData(true, "0.177.1", true)]
    [InlineData(false, "0.177.1", false)]
    [InlineData(true, "0.177.4", true)]
    [InlineData(false, "0.177.4", false)]
    [InlineData(true, "0.178.0-alpha.5", false)]
    [InlineData(true, "0.179.0-alpha.5.1", true)]
    [InlineData(false, "0.179.0-alpha.5.1", false)]
    [InlineData(true, NativeVersion, false)]
    public async Task WorkspaceRoutingRequirementsFollowTheGlobalAccountOnlyForTheQualifiedDesktopRequest(
        bool verifiedDesktop, string protocolVersion, bool expectsGlobal)
    {
        await using var fixture = new Fixture(officialProfiles: true, protocolVersion: protocolVersion);
        await using var desktop = await fixture.OpenDesktopAsync(verifiedInstalledDesktop: verifiedDesktop);
        var connection = Assert.IsType<Guid>(fixture.Router.GetDesktopStatus().ConnectionId);
        fixture.Router.SetDesktopComposer(connection, fixture.Router.ReadAdmission().Revision, null, fixture.B);

        const string method = "configRequirements/read";
        var account = await desktop.CallAsync("account/read", new { refreshToken = false });
        Assert.Equal(fixture.A.ToString("D"), ReadString(Property(account, "account"), "email"));

        async Task ReadHostRequirementsAsync(bool includeParams, object? parameters = null)
        {
            var id = $"{method}:{Guid.NewGuid():D}";
            if (includeParams)
                await desktop.SendAsync(new { id, method, @params = parameters });
            else
                await desktop.SendAsync(new { id, method });
            var frame = await desktop.ReadAsync(message => ReadString(message, "id") == id);
            Assert.Equal(JsonValueKind.Object, Property(frame, "result").ValueKind);
        }

        await ReadHostRequirementsAsync(includeParams: true, new { });
        await ReadHostRequirementsAsync(includeParams: false);
        await ReadHostRequirementsAsync(includeParams: true);
        await desktop.CallAsync(method, new { });
        Assert.Equal(expectsGlobal ? 1 : 0, fixture.Processes[fixture.A].Methods.Count(value => value == method));
        Assert.Equal(expectsGlobal ? 3 : 4, fixture.Processes[fixture.B].Methods.Count(value => value == method));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentStoreWorkspaceDiscoveryKeepsGlobalChatGptSeparateFromApiDraft(bool apiDraft)
    {
        await using var fixture = new Fixture(officialProfiles: true, protocolVersion: "0.179.0-alpha.5.1", apiDraftProfile: true);
        await using var desktop = await fixture.OpenDesktopAsync(verifiedInstalledDesktop: true);
        var connection = Assert.IsType<Guid>(fixture.Router.GetDesktopStatus().ConnectionId);
        fixture.Router.SetDesktopComposer(connection, fixture.Router.ReadAdmission().Revision, null, apiDraft ? fixture.B : fixture.A);

        const string requirements = "configRequirements/read";
        async Task ReadRequirementsAsync(bool discovery)
        {
            var id = $"{requirements}:{Guid.NewGuid():D}";
            if (discovery) await desktop.SendAsync(new { id, method = requirements, @params = new { } });
            else await desktop.SendAsync(new { id, method = requirements });
            var response = await desktop.ReadAsync(frame => ReadString(frame, "id") == id);
            Assert.Equal(JsonValueKind.Object, Property(response, "result").ValueKind);
        }

        var statusId = $"desktop-auth:{Guid.NewGuid():D}";
        await desktop.SendAsync(new { id = statusId, method = "getAuthStatus", @params = new { includeToken = true } });
        var status = Property(await desktop.ReadAsync(frame => ReadString(frame, "id") == statusId), "result");
        Assert.Equal("chatgptAuthTokens", ReadString(status, "authMethod"));
        Assert.False(status.TryGetProperty("authToken", out _));
        Assert.False(Assert.Single(fixture.Processes[fixture.A].AuthParameters).GetProperty("includeToken").GetBoolean());

        // Probe the discovery routes independently of whether the native host elected to call them.
        var account = await desktop.CallAsync("account/read", new { refreshToken = false });
        Assert.Equal("chatgpt", ReadString(Property(account, "account"), "type"));
        Assert.Equal(fixture.A.ToString("D"), ReadString(Property(account, "account"), "email"));
        await ReadRequirementsAsync(discovery: true);
        Assert.False(fixture.Processes.ContainsKey(fixture.B));

        await ReadRequirementsAsync(discovery: false);
        await desktop.CallAsync("model/list", new { });
        var global = fixture.Processes[fixture.A];
        Assert.Single(global.Methods, method => method == "account/read");
        Assert.Equal(apiDraft ? 1 : 2, global.Methods.Count(method => method == requirements));
        if (apiDraft)
        {
            var api = fixture.Processes[fixture.B];
            Assert.Single(api.Methods, method => method == requirements);
            Assert.Single(api.Methods, method => method == "model/list");
            Assert.DoesNotContain(api.Methods, method => method is "account/read" or "getAuthStatus");
            Assert.DoesNotContain(global.Methods, method => method == "model/list");
        }
        else
        {
            Assert.Single(global.Methods, method => method == "model/list");
            Assert.False(fixture.Processes.ContainsKey(fixture.B));
        }
    }

    [Theory]
    [InlineData("0.177.1")]
    [InlineData("0.177.4")]
    public async Task WindowsSetupUsesTheStartupWorkerAndOnlyItsRealCompletion(string protocolVersion)
    {
        await using var fixture = new Fixture(protocolVersion: protocolVersion);
        await using var desktop = await fixture.OpenDesktopAsync();
        var left = fixture.Processes[fixture.A];
        await fixture.Router.RequestAsync("model/list", profileId: fixture.B, cancellationToken: fixture.Token);
        var right = fixture.Processes[fixture.B];
        var args = new { mode = "unelevated" };
        await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.Router.RequestAsync("windowsSandbox/setupStart",
            JsonSerializer.SerializeToElement(args), cancellationToken: fixture.Token));
        Assert.Null(await desktop.TryCallAsync("windowsSandbox/setupStart", new { mode = "disabled" }));
        Assert.True((await desktop.CallAsync("windowsSandbox/setupStart", args)).GetProperty("started").GetBoolean());
        Assert.Null(await desktop.TryCallAsync("windowsSandbox/setupStart", args));
        await right.EmitAsync("windowsSandbox/setupCompleted", new { mode = "unelevated", success = true });
        await left.EmitAsync("windowsSandbox/setupCompleted", new { mode = "elevated", success = true });
        await left.EmitAsync("windowsSandbox/setupCompleted", new { mode = "unelevated", success = false, error = "Fixture unsuccessful" });
        var completed = Property(await desktop.ReadAsync(frame => ReadString(frame, "method") == "windowsSandbox/setupCompleted"), "params");
        Assert.False(completed.GetProperty("success").GetBoolean());
        Assert.Equal("Fixture unsuccessful", ReadString(completed, "error"));
        Assert.True((await desktop.CallAsync("windowsSandbox/setupStart", args)).GetProperty("started").GetBoolean());
        Assert.Equal(2, left.Methods.Count(method => method == "windowsSandbox/setupStart"));
        Assert.DoesNotContain("windowsSandbox/setupStart", right.Methods);
    }

    [Theory]
    [InlineData("0.177.1", false)]
    [InlineData("0.177.1", true)]
    [InlineData("0.177.4", false)]
    [InlineData("0.177.4", true)]
    public async Task WindowsSetupPersistsOnlyTheModeConfirmedByTheCurrentStartupWorker(string protocolVersion, bool activeTurn)
    {
        var path = string.Empty;
        var version = 0;
        string? savedMode = null;
        object WorkspaceConfig(string method, JsonElement parameters)
        {
            if (method == "config/read")
                return new { layers = new[] { new {
                    name = new { type = "user", file = path }, version = $"v{version}",
                    config = new { windows = new { sandbox = savedMode } },
                } } };

            Assert.Equal("config/batchWrite", method);
            Assert.Equal($"v{version}", ReadString(parameters, "expectedVersion"));
            Assert.Equal(JsonValueKind.Undefined, Property(parameters, "filePath").ValueKind);
            Assert.Equal(JsonValueKind.False, Property(parameters, "reloadUserConfig").ValueKind);
            var edit = Assert.Single(parameters.GetProperty("edits").EnumerateArray());
            Assert.Equal("windows.sandbox", ReadString(edit, "keyPath"));
            Assert.Equal("upsert", ReadString(edit, "mergeStrategy"));
            savedMode = ReadString(edit, "value");
            return new { status = "ok", version = $"v{++version}", filePath = path };
        }

        await using var fixture = new Fixture(protocolVersion: protocolVersion, workspaceConfigRpc: WorkspaceConfig,
            durableRollouts: true, savedSandboxMode: () => savedMode);
        path = fixture.WorkspaceConfigPath;
        await using var desktop = await fixture.OpenDesktopAsync();
        await fixture.Router.RequestAsync("model/list", profileId: fixture.A, cancellationToken: fixture.Token);
        var worker = fixture.Processes[fixture.A];
        const string write = "config/batchWrite";
        static object Edit(string mode) => new { keyPath = "windows.sandbox", value = mode, mergeStrategy = "upsert" };
        static object Batch(string mode, string? path = null) => new { edits = new[] { Edit(mode) }, filePath = path, expectedVersion = (string?)null };
        Assert.Null(await desktop.TryCallAsync(write, Batch("unelevated")));
        const string setupStart = "windowsSandbox/setupStart";
        const string completed = "windowsSandbox/setupCompleted";
        var args = new { mode = "unelevated" };
        await desktop.CallAsync(setupStart, args);
        await worker.EmitAsync(completed, new { mode = "unelevated", success = false });
        await desktop.ReadAsync(frame => ReadString(frame, "method") == completed);
        Assert.Null(await desktop.TryCallAsync(write, Batch("unelevated")));
        await desktop.CallAsync(setupStart, args);
        await worker.EmitAsync(completed, new { mode = "unelevated", success = true });
        await desktop.ReadAsync(frame => ReadString(frame, "method") == completed);
        Assert.Null(await desktop.TryCallAsync(write, Batch("elevated")));
        Assert.Null(await desktop.TryCallAsync(write, Batch("disabled")));
        Assert.Null(await desktop.TryCallAsync(write, Batch("unelevated", path)));
        Assert.Equal(0, version);
        Assert.Equal("v1", ReadString(await desktop.CallAsync(write, Batch("unelevated")), "version"));
        Assert.Equal("unelevated", savedMode);
        Assert.Null(await desktop.TryCallAsync(write, Batch("unelevated")));
        Assert.Equal(1, version);
        Assert.DoesNotContain(write, worker.Methods);

        const string readiness = "windowsSandbox/readiness";
        Assert.Equal("notConfigured", ReadString(await desktop.CallAsync(readiness, new { }), "status"));
        Assert.Same(worker, fixture.Processes[fixture.A]);
        Guid? thread = null;
        if (activeTurn)
        {
            thread = await desktop.StartThreadAsync();
            await desktop.CallAsync("turn/start", new { threadId = thread });
        }
        await fixture.Router.RequestAsync("model/list", profileId: fixture.B, cancellationToken: fixture.Token);
        var neighbor = fixture.Processes[fixture.B];
        await desktop.DisposeAsync();
        await fixture.WaitForDesktopDisconnectAsync();
        await using var restarted = await fixture.OpenDesktopAsync();
        fixture.Router.SetDefaultProfile(fixture.B);
        await restarted.CallAsync(readiness, new { });
        Assert.Same(neighbor, fixture.Processes[fixture.B]);
        Assert.Same(worker, fixture.Processes[fixture.A]);
        fixture.Router.SetDefaultProfile(fixture.A);
        if (activeTurn)
        {
            var refused = await restarted.CallFrameAsync(readiness, new { });
            Assert.Contains("could not safely reload", ReadString(Property(refused, "error"), "message"));
            Assert.Same(worker, fixture.Processes[fixture.A]);
            await restarted.CallAsync("turn/interrupt", new { threadId = thread, turnId = "same-native-turn-id" });
            await restarted.ReadAsync(frame => ReadString(frame, "method") == "turn/completed");
        }
        Assert.Equal("ready", ReadString(await restarted.CallAsync(readiness, new { }), "status"));
        Assert.NotSame(worker, fixture.Processes[fixture.A]);
        Assert.True(worker.HasExited);
        if (thread is { } preserved)
            Assert.Equal(preserved, ReadThreadId(await restarted.CallAsync("thread/read", new { threadId = preserved })));
        Assert.Same(neighbor, fixture.Processes[fixture.B]);
        Assert.Equal(1, version);
    }

    [Fact]
    public async Task WindowsSetupDoesNotAdmitAnUnqualifiedProtocol()
    {
        await using var fixture = new Fixture(protocolVersion: "0.177.5");
        await using var desktop = await fixture.OpenDesktopAsync();
        Assert.Null(await desktop.TryCallAsync("windowsSandbox/setupStart", new { mode = "unelevated" }));
        Assert.All(fixture.Processes.Values, worker => Assert.DoesNotContain("windowsSandbox/setupStart", worker.Methods));
    }

    [Fact]
    public async Task OnlyCurrentOfficialWorkerPublishesVerifiedAccountNotifications()
    {
        await using var fixture = new Fixture(extraProfiles: 1, officialProfiles: true);
        await using var desktop = await fixture.OpenDesktopAsync();
        var source = await desktop.StartThreadAsync();
        fixture.Router.SetDesktopThread(source);
        var api = fixture.Registrations[2].ProfileId;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        async Task<NativeFixture> WorkerFor(Guid id)
        {
            _ = await fixture.Router.RequestAsync("account/read", profileId: id, cancellationToken: timeout.Token);
            return fixture.Processes[id];
        }
        var left = fixture.Processes[fixture.A];
        var right = await WorkerFor(fixture.B);
        await right.EmitAsync("account/rateLimits/updated", new { rateLimits = new { primary = new { usedPercent = 73 } } });
        _ = await WorkerFor(fixture.B); // Drain the preceding notification while B is not default.
        await left.EmitAsync("account/login/completed", new { success = true });
        await left.EmitAsync("account/updated", new { authMode = "chatgptAuthTokens", planType = "plus", accessToken = "fixture" });
        await left.EmitAsync("account/rateLimits/updated", new { rateLimits = new { primary = new { usedPercent = 17, token = "fixture" } } });
        await left.EmitAsync("account/updated", new { authMode = "chatgptAuthTokens", planType = "plus" });
        await left.EmitAsync("account/rateLimits/updated", new { rateLimits = new { primary = new { usedPercent = 17 } } });
        _ = await WorkerFor(fixture.A);

        var update = await desktop.ReadAsync(frame => ReadString(frame, "method") == "account/updated");
        Assert.False(Property(update, "params").TryGetProperty("accessToken", out _));
        Assert.Equal(17, LimitPercent(await desktop.ReadAsync(frame => ReadString(frame, "method") == "account/rateLimits/updated")));
        Assert.Empty(desktop.Buffered);

        fixture.Router.SetDefaultProfile(api);
        var apiWorker = await WorkerFor(api);
        await apiWorker.EmitAsync("account/rateLimits/updated", new { rateLimits = new { primary = new { usedPercent = 44 } } });
        _ = await WorkerFor(api);
        fixture.Router.SetDefaultProfile(fixture.B);
        right = await WorkerFor(fixture.B);
        await right.EmitAsync("account/rateLimits/updated", new { rateLimits = new { primary = new { usedPercent = 73 } } });
        Assert.Equal(73, LimitPercent(await desktop.ReadAsync(frame => ReadString(frame, "method") == "account/rateLimits/updated")));
        Assert.Empty(desktop.Buffered);
        Assert.Equal(fixture.A, fixture.Router.FindThreadOwner(source)!.ProfileId);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task NativeWorkspaceRoutingReadyFollowsDesktopInitialize(bool official, bool optOut, bool expected)
    {
        await using var fixture = new Fixture(officialProfiles: official, startupAccountUpdate: true);
        await using var desktop = await fixture.OpenDesktopAsync(optOut: optOut ? ["account/updated"] : []);
        var worker = fixture.Processes[fixture.A];
        Assert.Empty(desktop.Buffered); // The handshake reply precedes the early notification.
        await worker.EmitAsync("account/rateLimits/updated", new { rateLimits = new { primary = new { usedPercent = 19 } } });
        _ = await desktop.CallAsync("account/read", new { }); // The native reply follows both notifications on the same socket.
        Assert.Collection(desktop.Buffered, expected ?
        [
            update =>
            {
                Assert.Equal("account/updated", ReadString(update, "method"));
                Assert.Equal("workspaceRoutingReady", ReadString(Property(update, "params"), "reason"));
            },
            rate => Assert.Equal(19, LimitPercent(rate)),
        ] : official ? [rate => Assert.Equal(19, LimitPercent(rate))] : []);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ReconnectingDesktopReceivesNativeRoutingReadinessFromTheRetainedWorker(bool optOut, bool authorized)
    {
        await using var fixture = new Fixture(officialProfiles: true, startupAccountUpdate: true);
        await using (var first = await fixture.OpenDesktopAsync())
        {
            _ = await first.CallAsync("account/read", new { });
            Assert.Single(first.Buffered, IsWorkspaceRoutingReady);
        }
        await fixture.WaitForDesktopDisconnectAsync();
        var worker = fixture.Processes[fixture.A];
        if (!authorized) worker.AuthMethod = null;

        await using var reconnect = await fixture.OpenDesktopAsync(optOut: optOut ? ["account/updated"] : []);
        Assert.Empty(reconnect.Buffered);
        _ = await reconnect.CallAsync("account/read", new { });
        if (optOut || !authorized) Assert.Empty(reconnect.Buffered);
        else Assert.Single(reconnect.Buffered, IsWorkspaceRoutingReady);
        Assert.Same(worker, fixture.Processes[fixture.A]);
        Assert.Equal(optOut ? 0 : 1, worker.AuthParameters.Count);
        Assert.All(worker.AuthParameters, state =>
        {
            Assert.False(Property(state, "includeToken").GetBoolean());
            Assert.False(Property(state, "refreshToken").GetBoolean());
        });

        static bool IsWorkspaceRoutingReady(JsonElement frame) => ReadString(frame, "method") == "account/updated" &&
            ReadString(Property(frame, "params"), "reason") == "workspaceRoutingReady";
    }

    [Fact]
    public async Task OutboundAccountNotificationIsRecheckedAfterWaitingBehindThreadTraffic()
    {
        using var diagnostics = new AccountEventListener();
        await using var fixture = new Fixture(officialProfiles: true);
        var stall = new SendBarrier();
        await using var desktop = await fixture.OpenDesktopAsync(stall);
        var thread = await desktop.StartThreadAsync();
        var left = fixture.Processes[fixture.A];
        stall.Arm();
        try
        {
            await left.EmitAsync("thread/name/updated", new { threadId = thread, threadName = "held" });
            await stall.Reached.Task.WaitAsync(fixture.Token);
            await left.EmitAsync("account/updated", new { authMode = "chatgptAuthTokens", reason = "workspaceRoutingReady" });
            await left.EmitAsync("account/rateLimits/updated", new { rateLimits = new { primary = new { usedPercent = 17 } } });
            // Same worker transport: completing this response proves that its earlier event was handled.
            _ = await fixture.Router.RequestAsync("account/read", profileId: fixture.A, cancellationToken: fixture.Token);
            fixture.Router.SetDefaultProfile(fixture.B);
        }
        finally { stall.Release.TrySetResult(); }

        _ = await desktop.ReadAsync(frame => ReadString(frame, "method") == "thread/name/updated");
        _ = await desktop.CallAsync("account/read", new { });
        var observation = await diagnostics.NextAsync(fixture.Token);
        Assert.Equal((int)CodexDesktopAccountDiagnostics.Operation.AccountUpdated, observation[2]);
        Assert.Equal((int)CodexDesktopAccountDiagnostics.Delivery.Superseded, observation[7]);
        Assert.Equal(true, observation[11]);
        await fixture.Processes[fixture.B].EmitAsync("account/rateLimits/updated", new { rateLimits = new { primary = new { usedPercent = 73 } } });
        Assert.Equal(73, LimitPercent(await desktop.ReadAsync(frame => ReadString(frame, "method") == "account/rateLimits/updated")));
        Assert.Empty(desktop.Buffered);
    }

    private sealed class AccountEventListener : EventListener
    {
        private readonly Channel<IReadOnlyList<object?>> _events = Channel.CreateUnbounded<IReadOnlyList<object?>>();

        public AccountEventListener() => EnableEvents(CodexDesktopAccountDiagnostics.Log, EventLevel.Informational);

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventId == 1 && eventData.Payload is { } values) _events.Writer.TryWrite(values);
        }

        public ValueTask<IReadOnlyList<object?>> NextAsync(CancellationToken token) => _events.Reader.ReadAsync(token);
    }

    private static int LimitPercent(JsonElement notification) => notification.GetProperty("params").GetProperty("rateLimits")
        .GetProperty("primary").GetProperty("usedPercent").GetInt32();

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

    private sealed class DraftClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TemporaryDirectory _directory = new();
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(25));
        public Guid A { get; } = Guid.NewGuid();
        public Guid B { get; } = Guid.NewGuid();
        public ConcurrentDictionary<Guid, Guid> Threads { get; } = [];
        public ConcurrentDictionary<Guid, string> Goals { get; } = [];
        public ConcurrentDictionary<Guid, NativeFixture> Processes { get; } = [];
        public ConcurrentDictionary<Guid, int> Prepared { get; } = [];
        public ConcurrentDictionary<Guid, CodexProfileFiles> PreparedFiles { get; } = [];
        public CodexMultiplexerRegistration[] Registrations { get; }
        public CancellationToken Token => _stop.Token;
        public string Project => _directory.Path;
        public string WorkspaceConfigPath => Path.Combine(_directory.Path, "native", "config.toml");
        public CodexAppServerMultiplexer Router { get; }
        private Task? _front;

        public Fixture(int extraProfiles = 0, bool allEnabled = true, bool withDefaults = false, bool officialProfiles = false,
            bool apiUsage = false, Func<string, JsonElement, object>? workspaceConfigRpc = null,
            TimeProvider? draftTimeProvider = null, bool durableRollouts = false, string protocolVersion = NativeVersion,
            Func<string?>? savedSandboxMode = null, bool startupAccountUpdate = false, bool apiDraftProfile = false)
        {
            var profileRoot = Path.Combine(_directory.Path, "profiles");
            var catalogRoot = Path.Combine(_directory.Path, "catalogs");
            var store = new CodexProfileRevisionStore(Path.Combine(_directory.Path, "revisions"),
                catalogRoot, new TestConfigFileSystem());
            var handshakeProfile = apiUsage ? Guid.NewGuid() : A;
            bool IsFixtureApi(Guid id) => (apiUsage && (id == A || id == B)) || (apiDraftProfile && id == B);
            CodexProfileFiles Files(Guid id) => new(profileRoot, id, IsFixtureApi(id));
            CodexMultiplexerProfile Profile(Guid id)
            {
                Prepared.AddOrUpdate(id, 1, (_, count) => count + 1);
                var files = Files(id);
                files.EnsureConfiguration();
                if (IsFixtureApi(id))
                {
                    PreparedFiles[id] = files;
                    var folder = Directory.CreateDirectory(Path.Combine(catalogRoot, id.ToString("D"), "fixture"));
                    var catalog = Path.Combine(folder.FullName, "models.json");
                    var format = CodexModelCatalogFormat.OpenReasoningModelInfo;
                    var model = new CodexCatalogModel("api-fixture", "Fixture", ["medium"], "medium");
                    var catalogText = CodexModelCatalog.Serialize([CodexModelCatalog.BuildEntry(model, format)], format);
                    File.WriteAllText(files.CatalogPath!, catalogText);
                    File.WriteAllText(catalog, catalogText);
                    var route = new CodexIsolatedProviderRoute("fixture", "Fixture", "http://127.0.0.1:1234/v1", "responses", string.Empty)
                    {
                        CredentialCommand = new(Path.Combine(_directory.Path, "broker"), ["--fixture"]),
                    };
                    CodexProfileRevision ReadApi() => store.Prepare(files, new(model.Slug, route, CatalogPath: catalog), id,
                        CodexProfileRevisionStore.Hash("credential"u8), CodexProfileRevisionStore.Hash("route"u8),
                        CodexProfileRevisionStore.Hash("runtime"u8));
                    return new(ReadApi(), ReadApi) { Files = files };
                }
                if (withDefaults)
                {
                    File.WriteAllText(files.ConfigurationPath, "model = \"default-fixture\"\nmodel_reasoning_effort = \"medium\"\n");
                    PreparedFiles[id] = files;
                    CodexProfileRevision ReadSource() => store.Prepare(files, new("default-fixture"), id,
                        CodexProfileRevisionStore.Hash("credential"u8), CodexProfileRevisionStore.Hash("route"u8),
                        CodexProfileRevisionStore.Hash("runtime"u8));
                    return new(ReadSource(), ReadSource) { Files = files };
                }
                var initial = store.Prepare(files, new(null), id, CodexProfileRevisionStore.Hash("credential"u8),
                    CodexProfileRevisionStore.Hash("route"u8), CodexProfileRevisionStore.Hash("runtime"u8));
                return new(initial, () => initial)
                {
                    BindAuthorizationAsync = (officialProfiles && (id == A || id == B)) || (apiUsage && id == handshakeProfile)
                        ? (_, _, _) => Task.CompletedTask : null,
                };
            }
            CodexMultiplexerRegistration Register(Guid id, bool enabled) =>
                new(id, enabled, _ => Task.FromResult(Profile(id))) { Files = IsFixtureApi(id) ? Files(id) : null };
            var others = Enumerable.Range(0, extraProfiles).Select(index => Register(Guid.NewGuid(), allEnabled || index % 2 == 0));
            if (apiUsage) others = others.Append(Register(handshakeProfile, true));
            Registrations = [Register(A, true), Register(B, true), .. others];
            var workspace = new CodexManagedWorkspace(Path.Combine(_directory.Path, "native"));
            Router = new(workspace, store,
                Registrations, handshakeProfile, _directory.Path, Path.Combine(_directory.Path, "private"),
                (profile, revision, _, _) =>
                {
                    NativeFixture Start(Guid id) => new(id, Threads, withDefaults, protocolVersion: protocolVersion)
                    {
                        LaunchSettings = CodexProfileConfiguration.ReadModelSettings(store.ReadEffectiveConfiguration(revision)),
                        RolloutDirectory = durableRollouts ? workspace.SessionsDirectory : null,
                        Goals = durableRollouts ? Goals : null,
                        WindowsSandboxModeAtStart = savedSandboxMode?.Invoke(),
                        StartupAccountUpdate = startupAccountUpdate,
                    };
                    return Task.FromResult<ICodexMultiplexerProcess>(Processes.AddOrUpdate(profile.ProfileId, Start,
                        (id, current) => current.HasExited ? Start(id) : current));
                }, workerCapacity: 2,
                startWorkspaceReader: workspaceConfigRpc is null ? null : (_, _) =>
                    Task.FromResult<ICodexMultiplexerProcess>(new NativeFixture(Guid.Empty, Threads, false, workspaceConfigRpc, protocolVersion)),
                draftTimeProvider: draftTimeProvider, protocolVersion: protocolVersion);
        }

        public async Task<DesktopFixture> OpenDesktopAsync(SendBarrier? barrier = null, bool verifiedInstalledDesktop = false, string[]? optOut = null)
        {
            var pair = await SocketPairAsync(Token);
            _front = Router.RunDesktopAsync(barrier is null ? pair.Server : new PausedSendSocket(pair.Server, barrier), Token, verifiedInstalledDesktop);
            var desktop = new DesktopFixture(pair.Client, Token);
            await desktop.CallAsync("initialize", new
            {
                clientInfo = new { name = "fixture", version = "1" },
                capabilities = new { optOutNotificationMethods = optOut ?? [] },
            });
            await desktop.SendAsync(new { method = "initialized" });
            return desktop;
        }

        public Task WaitForDesktopDisconnectAsync() => (_front ?? throw new InvalidOperationException()).WaitAsync(Token);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            if (_front is not null) await _front;
            await Router.DisposeAsync();
            _stop.Dispose();
            _directory.Dispose();
        }
    }

    private sealed class NativeFixture(Guid profile, ConcurrentDictionary<Guid, Guid> threads, bool withDefaults,
        Func<string, JsonElement, object>? workspaceConfigRpc = null, string protocolVersion = NativeVersion) : ICodexMultiplexerProcess
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly SemaphoreSlim _send = new(1, 1);
        private WebSocket? _server;
        private readonly ConcurrentDictionary<WebSocket, Task> _servers = [];
        private int _disposed;
        public int ProcessId { get; } = Random.Shared.Next(1, int.MaxValue);
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public string ExecutablePath { get; } = Environment.ProcessPath!;
        public bool HasExited => Volatile.Read(ref _disposed) != 0;
        public CodexProfileModelSettings? LaunchSettings { get; init; }
        public string? RolloutDirectory { get; init; }
        public string? WindowsSandboxModeAtStart { get; init; }
        public bool StartupAccountUpdate { get; init; }
        public ConcurrentDictionary<Guid, string>? Goals { get; init; }
        public TaskCompletionSource ActiveGoalRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource GoalReadReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? BlockGoalRead { get; set; }
        public bool GatewayRequired { get; set; }
        public ConcurrentQueue<string> Methods { get; } = new();
        public ConcurrentQueue<JsonElement> ThreadStarts { get; } = new();
        public ConcurrentQueue<JsonElement> TurnStarts { get; } = new();
        public Channel<JsonElement> ApprovalReplies { get; } = Channel.CreateUnbounded<JsonElement>();
        public TaskCompletionSource StartReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? BlockStart { get; set; }
        public TaskCompletionSource CatalogReceived { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? BlockCatalog { get; set; }
        public ConcurrentQueue<JsonElement> AuthParameters { get; } = new();
        public string? AuthMethod { get; set; } = "chatgptAuthTokens";
        public TaskCompletionSource RateReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? BlockRate { get; set; }

        public async Task<WebSocket> ConnectAsync(CancellationToken cancellationToken)
        {
            var pair = await SocketPairAsync(cancellationToken);
            Interlocked.CompareExchange(ref _server, pair.Server, null);
            _servers.TryAdd(pair.Server, RunAsync(pair.Server));
            return StartupAccountUpdate ? new StartupAccountSocket(pair.Client) : pair.Client;
        }

        public void Disconnect() => _server?.Abort();

        public Task ApprovalAsync(Guid threadId, string turnId) => SendAsync(_server!, new
        {
            id = 0,
            method = "item/commandExecution/requestApproval",
            @params = new { threadId, turnId, itemId = "same-native-item-id" },
        });

        public Task EmitAsync(string method, object parameters) => SendAsync(_server!, new { method, @params = parameters });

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
                        ThreadStarts.Enqueue(parameters.Clone());
                        StartReceived.TrySetResult();
                        if (BlockStart is { } block) await block.Task.WaitAsync(_stop.Token);
                        thread = Guid.NewGuid();
                        threads[thread] = profile;
                        if (RolloutDirectory is { } directory)
                        {
                            Directory.CreateDirectory(directory);
                            File.WriteAllText(Path.Combine(directory, $"rollout-{thread:D}.jsonl"), "{}\n");
                        }
                    }
                    else if (method == "turn/start") TurnStarts.Enqueue(parameters.Clone());
                    else if (method == "model/list")
                    {
                        CatalogReceived.TrySetResult();
                        if (BlockCatalog is { } block) await block.Task.WaitAsync(_stop.Token);
                    }
                    else if (method == "account/rateLimits/read")
                    {
                        RateReceived.TrySetResult();
                        if (BlockRate is { } block) await block.Task.WaitAsync(_stop.Token);
                    }
                    else if (method == "thread/goal/get" && BlockGoalRead is { } barrier)
                    {
                        GoalReadReceived.TrySetResult();
                        await barrier.Task.WaitAsync(_stop.Token);
                    }
                    else if (method == "getAuthStatus") AuthParameters.Enqueue(parameters.Clone());
                    object result = method switch
                    {
                        "initialize" => new { userAgent = "fixture/" + protocolVersion },
                        "windowsSandbox/setupStart" => new { started = true },
                        "windowsSandbox/readiness" => new { status = WindowsSandboxModeAtStart is null ? "notConfigured" : "ready" },
                        _ when workspaceConfigRpc is not null && (method.StartsWith("project/", StringComparison.Ordinal) ||
                            method == "thread/metadata/update") => workspaceConfigRpc(method, parameters),
                        "thread/start" or "thread/read" or "thread/resume" when RolloutDirectory is { } rollouts => new
                        {
                            thread = new { id = thread, path = Path.Combine(rollouts, $"rollout-{thread:D}.jsonl"),
                                status = new { type = "idle" }, turns = Array.Empty<object>() },
                        },
                        "thread/start" or "thread/read" or "thread/resume" => new { thread = new { id = thread, status = new { type = "idle" } } },
                        "thread/queue/list" when RolloutDirectory is not null => new { data = Array.Empty<object>() },
                        "thread/goal/get" when Goals is not null => ReadGoal(thread),
                        "thread/list" => new { data = threads.Keys.Select(id => new { id }).ToArray(), nextCursor = "fixture-cursor" },
                        "thread/loaded/list" => new
                        {
                            data = threads.Where(item => item.Value == profile).Select(item => item.Key.ToString("D"))
                                .Where(key => string.CompareOrdinal(key, ReadString(parameters, "cursor")) > 0).ToArray(),
                            nextCursor = (string?)null,
                        },
                        "model/list" when withDefaults => new
                        {
                            data = new[] { new { id = "default-fixture", model = "default-fixture", isDefault = true,
                                supportedReasoningEfforts = new[] { new { reasoningEffort = "medium" }, new { reasoningEffort = "max" } } } },
                            nextCursor = (string?)null,
                        },
                        "model/list" => new { data = Array.Empty<object>(), nextCursor = "native-cursor" },
                        "account/gatewayOAuth/read" => new { providerId = "openai", providerName = profile.ToString("D"), required = GatewayRequired },
                        "account/read" => new { account = new { type = "chatgpt", email = profile.ToString("D"), planType = "plus" }, requiresOpenaiAuth = true },
                        "account/rateLimits/read" => new { rateLimits = new { primary = new { usedPercent = 17 } } },
                        "getAuthStatus" => new { authMethod = AuthMethod, authToken = "do-not-return-fixture", requiresOpenaiAuth = true },
                        "config/read" or "config/batchWrite" when workspaceConfigRpc is not null => workspaceConfigRpc(method, parameters),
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
                    await SendAsync(socket, new { id, result });
                    if (method == "turn/interrupt")
                        await EmitAsync("turn/completed", new { threadId = thread, turn = new { id = "same-native-turn-id", status = "interrupted" } });
                }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or WebSocketException) { }
        }

        private async Task SendAsync(WebSocket socket, object frame)
        {
            await _send.WaitAsync(_stop.Token);
            try { await SendFrameAsync(socket, frame, _stop.Token); }
            finally { _send.Release(); }
        }

        private object ReadGoal(Guid thread)
        {
            var status = Goals?.GetValueOrDefault(thread);
            if (status == "active") ActiveGoalRead.TrySetResult();
            return new { goal = status is null ? null : new { threadId = thread, status } };
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            await _stop.CancelAsync();
            await Task.WhenAll(_servers.Values);
            foreach (var socket in _servers.Keys) socket.Dispose();
            _send.Dispose();
            _stop.Dispose();
        }
    }

    private sealed class DesktopFixture(WebSocket socket, CancellationToken token) : IAsyncDisposable
    {
        private int _next;
        private readonly List<JsonElement> _events = [];
        public IReadOnlyList<JsonElement> Buffered => _events;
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

        public async Task<JsonElement> CallFrameAsync(string method, object parameters)
        {
            var id = $"client-{++_next}";
            await SendAsync(new { id, method, @params = parameters });
            return await ReadAsync(frame => ReadString(frame, "id") == id && ReadString(frame, "method") is null);
        }

        public async Task<JsonElement?> TryCallAsync(string method, object parameters)
        {
            var response = await CallFrameAsync(method, parameters);
            return response.TryGetProperty("result", out var result) ? result : null;
        }

        public async Task<JsonElement> CallAsync(string method, object parameters) =>
            await TryCallAsync(method, parameters) ?? throw new InvalidOperationException($"Fixture RPC failed: {method}");

        public async Task<Guid> StartThreadAsync(object? parameters = null) =>
            ReadThreadId(await CallAsync("thread/start", parameters ?? new { })) ?? throw new InvalidDataException();

        public ValueTask DisposeAsync()
        {
            socket.Abort();
            socket.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SendBarrier
    {
        private int _armed;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        public Task WaitAsync(CancellationToken token)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0) return Task.CompletedTask;
            Reached.TrySetResult();
            return Release.Task.WaitAsync(token);
        }
    }

    private sealed class PausedSendSocket(WebSocket socket, SendBarrier barrier) : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => socket.CloseStatus;
        public override string? CloseStatusDescription => socket.CloseStatusDescription;
        public override WebSocketState State => socket.State;
        public override string? SubProtocol => socket.SubProtocol;
        public override void Abort() => socket.Abort();
        public override void Dispose() => socket.Dispose();
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            socket.CloseAsync(status, description, token);
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            socket.CloseOutputAsync(status, description, token);
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token) =>
            socket.ReceiveAsync(buffer, token);
        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken token)
        {
            await barrier.WaitAsync(token);
            await socket.SendAsync(buffer, type, end, token);
        }
    }

    // Make the native notification readable synchronously at the socket handoff, before the worker
    // could be installed by its caller. The actual CLI emits it after the initialized notification.
    private sealed class StartupAccountSocket(WebSocket socket) : WebSocket
    {
        private static readonly byte[] Update = """{"method":"account/updated","params":{"authMode":"chatgptAuthTokens","reason":"workspaceRoutingReady"}}"""u8.ToArray();
        private bool _ready;
        public override WebSocketCloseStatus? CloseStatus => socket.CloseStatus;
        public override string? CloseStatusDescription => socket.CloseStatusDescription;
        public override WebSocketState State => socket.State;
        public override string? SubProtocol => socket.SubProtocol;
        public override void Abort() => socket.Abort();
        public override void Dispose() => socket.Dispose();
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token) => socket.CloseAsync(status, description, token);
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token) => socket.CloseOutputAsync(status, description, token);
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
        {
            if (!_ready) return socket.ReceiveAsync(buffer, token);
            _ready = false;
            Update.CopyTo(buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(Update.Length, WebSocketMessageType.Text, true));
        }

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken token)
        {
            using var frame = JsonDocument.Parse(buffer.AsMemory());
            if (ReadString(frame.RootElement, "method") == "initialized") _ready = true;
            await socket.SendAsync(buffer, type, end, token);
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

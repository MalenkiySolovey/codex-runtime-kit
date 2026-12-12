using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Lifecycle;
using Codex.RuntimeKit.Tests.TestSupport;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexAppServerMultiplexerMigrationTests
{
    [Fact]
    public async Task ProjectAssignmentTargetsTheReplacementAndPublishesTheLogicalChat()
    {
        await using var fixture = new MigrationFixture(targetApi: true, protocolVersion: "0.177.1");
        var thread = await fixture.StartThreadAsync();
        fixture.SeedPortableCheckpoint(thread, withResponseId: true);
        var binding = await fixture.ReplaceAsync(thread);
        Assert.NotEqual(thread, binding.ThreadId);
        await using var desktop = await fixture.ConnectDesktopAsync();
        var projectId = Guid.NewGuid();
        await desktop.SendAsync(new { id = 2, method = "thread/metadata/update", @params = new { threadId = thread, projectId } });
        var notification = await desktop.ReceiveAsync();
        Assert.Equal("thread/project/updated", ReadString(notification, "method"));
        Assert.Equal(thread, ReadThreadId(notification.GetProperty("params")));
        Assert.Equal(projectId, ReadGuid(notification.GetProperty("params"), "projectId"));
        Assert.Equal(thread, ReadThreadId((await desktop.ReceiveAsync()).GetProperty("result")));
        Assert.Equal(binding.ThreadId, fixture.Current(Guid.Empty).AssignedThread);
        Assert.Equal(binding, fixture.Router.FindThreadOwner(thread));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CrossProviderReplacementRoutesTheSameLogicalChatToTheAuthorizedTarget(bool sourceApi, bool targetApi)
    {
        await using var fixture = new MigrationFixture(sourceApi, targetApi);
        var thread = await fixture.StartThreadAsync();
        fixture.SeedPortableCheckpoint(thread, withResponseId: true);
        var history = await fixture.CallAsync("thread/read", thread);
        var goal = await fixture.CallAsync("thread/goal/get", thread);
        await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.CallAsync("thread/fork", thread, fixture.Target));
        Assert.Equal(0, fixture.TargetPreparationCount);
        var proposal = await fixture.Router.ProposeMigrationAsync(thread, fixture.Target, fixture.Token);
        Assert.False(proposal.PreservesNativeThread);
        await Assert.ThrowsAsync<CodexMultiplexerException>(() =>
            fixture.Router.MigrateIdleThreadAsync(proposal, (_, _) => Task.FromResult(false), fixture.Token));
        Assert.DoesNotContain("thread/fork", fixture.Methods(fixture.Target));

        var binding = await fixture.Router.MigrateIdleThreadAsync(proposal, (exact, _) => Task.FromResult(exact == proposal), fixture.Token);

        Assert.NotEqual(thread, binding.ThreadId);
        Assert.Equal(thread, binding.LogicalThreadId);
        Assert.Equal(fixture.Target, binding.ProfileId);
        Assert.Equal(2, binding.Generation);
        Assert.True(fixture.IsArchived(thread));
        Assert.False(fixture.IsArchived(binding.ThreadId));
        Assert.Equal(binding, fixture.Router.FindThreadOwner(thread));
        Assert.Null(fixture.Bindings.ReadLogicalThread(thread)?.Pending);
        var migration = Assert.Single(fixture.Router.ReadThreadMigrationHistory(thread));
        Assert.Equal(thread, migration.SourceNativeId);
        Assert.Equal(binding.ThreadId, migration.TargetNativeId);
        Assert.True(migration.Committed);
        Assert.Equal(migration, Assert.Single(fixture.Router.ReadThreadMigrationHistory(binding.ThreadId)));
        var listed = await fixture.Router.RequestAsync("thread/list", cancellationToken: fixture.Token);
        var row = Assert.Single(listed.GetProperty("data").EnumerateArray());
        Assert.Equal(thread, ReadGuid(row, "id"));
        Assert.Null(ReadGuid(row, "forkedFromId"));
        Assert.Equal("migration-fixture", ReadString(row, "name"));
        var createdAt = history.GetProperty("thread").GetProperty("createdAt").GetInt64();
        Assert.Equal(createdAt, row.GetProperty("createdAt").GetInt64());
        var continued = (await fixture.CallAsync("thread/read", binding.ThreadId)).GetProperty("thread");
        Assert.Equal(thread, ReadGuid(continued, "id"));
        Assert.Equal(createdAt, continued.GetProperty("createdAt").GetInt64());
        Assert.True(JsonElement.DeepEquals(history.GetProperty("thread").GetProperty("turns"), continued.GetProperty("turns")));
        Assert.True(JsonElement.DeepEquals(goal, await fixture.CallAsync("thread/goal/get", thread)));
        Assert.DoesNotContain("turn/start", fixture.Methods(fixture.Source).Concat(fixture.Methods(fixture.Target)));

        _ = await fixture.CallAsync("turn/start", thread);
        Assert.DoesNotContain("turn/start", fixture.Methods(fixture.Source));
        Assert.Equal(binding.ThreadId, ReadThreadId(Assert.Single(fixture.Current(fixture.Target).Selections)));
    }

    [Fact]
    public async Task ApiUsageRetainsNativeExecutionAttributionAcrossLogicalReplacement()
    {
        await using var fixture = new MigrationFixture(sourceApi: true, targetApi: true);
        var logical = await fixture.StartThreadAsync();
        fixture.SeedPortableCheckpoint(logical);
        var observed = new System.Collections.Concurrent.ConcurrentQueue<Codex.RuntimeKit.AppServer.Usage.CodexApiTokenObservation>();
        fixture.Router.ApiTokenUsageObserved += observed.Enqueue;

        fixture.Current(fixture.Source).NextUsage = 13;
        await fixture.CallAsync("turn/start", logical);
        await fixture.WaitUntilAsync(() => observed.Count == 1);
        await fixture.WaitUntilAsync(() => fixture.Router.GetWorkers().All(worker => worker.ActiveExecutions == 0));
        Assert.DoesNotContain("turn/start", fixture.Methods(fixture.Target));

        var replacement = await fixture.ReplaceAsync(logical);
        Assert.Single(observed);
        Assert.DoesNotContain("turn/start", fixture.Methods(fixture.Target));

        fixture.Current(fixture.Target).NextUsage = 37;
        await fixture.CallAsync("turn/start", logical);
        await fixture.WaitUntilAsync(() => observed.Count == 2);
        var samples = observed.ToArray();
        Assert.Equal(fixture.Source, samples[0].ProfileId);
        Assert.Equal(fixture.Target, samples[1].ProfileId);
        Assert.All(samples, sample => Assert.Equal(logical, sample.LogicalThreadId));
        Assert.Equal(logical, samples[0].NativeThreadId);
        Assert.Equal(replacement.ThreadId, samples[1].NativeThreadId);
        Assert.NotEqual(samples[0].CredentialReference, samples[1].CredentialReference);
        Assert.NotEqual(samples[0].ProfileRevision, samples[1].ProfileRevision);
        Assert.NotEqual(samples[0].ExecutionId, samples[1].ExecutionId);
        Assert.Equal(13, samples[0].Last.Input);
        Assert.Equal(37, samples[1].Last.Input);
        Assert.Single(fixture.Methods(fixture.Source), method => method == "turn/start");
        Assert.Single(fixture.Methods(fixture.Target), method => method == "turn/start");
    }

    [Fact]
    public async Task ArchivedCheckpointAndEveryAliasSurviveRestartAndASecondMigration()
    {
        await using var fixture = new MigrationFixture(sourceApi: true, targetApi: true);
        var first = await fixture.StartThreadAsync();
        fixture.SeedPortableCheckpoint(first);
        var createdAt = (await fixture.CallAsync("thread/read", first)).GetProperty("thread").GetProperty("createdAt").GetInt64();
        var second = await fixture.ReplaceAsync(first);
        await fixture.RestartAsync();

        Assert.Equal(second, fixture.Router.FindThreadOwner(first));
        Assert.Equal(first, ReadGuid((await fixture.CallAsync("thread/read", first)).GetProperty("thread"), "id"));
        var third = await fixture.Router.ReplaceIdleThreadConnectionAsync(second.ThreadId, fixture.Source,
            fixture.Router.ReadAdmission().Revision, fixture.Token);

        Assert.Equal(3, third.Generation);
        Assert.Equal(first, third.LogicalThreadId);
        Assert.Equal(fixture.Source, third.ProfileId);
        Assert.True(fixture.IsArchived(first));
        Assert.True(fixture.IsArchived(second.ThreadId));
        Assert.False(fixture.IsArchived(third.ThreadId));
        foreach (var alias in new[] { first, second.ThreadId, third.ThreadId })
        {
            Assert.Equal(third, fixture.Router.FindThreadOwner(alias));
            var row = (await fixture.CallAsync("thread/read", alias)).GetProperty("thread");
            Assert.Equal(first, ReadGuid(row, "id"));
            Assert.Equal(createdAt, row.GetProperty("createdAt").GetInt64());
        }
        Assert.Equal(2, fixture.Router.ReadThreadMigrationHistory(first).Count);
        await fixture.CallAsync("turn/start", first);
        Assert.Equal(third.ThreadId, ReadThreadId(Assert.Single(fixture.Current(fixture.Source).Selections)));
    }

    [Fact]
    public async Task ReplacementOfAnOlderMappingUsesTheOriginalArchivedCreationTime()
    {
        await using var fixture = new MigrationFixture(sourceApi: true, targetApi: true);
        var first = await fixture.StartThreadAsync();
        var createdAt = (await fixture.CallAsync("thread/read", first)).GetProperty("thread").GetProperty("createdAt").GetInt64();
        var second = await fixture.ReplaceAsync(first);
        await fixture.RestartAsync();

        var journal = Path.Combine(fixture.Workspace.LogicalReplacementsDirectory, $"{first:D}.json");
        var legacy = JsonNode.Parse(File.ReadAllText(journal))!.AsObject();
        Assert.True(legacy.Remove("OriginalCreatedAt"));
        File.WriteAllText(journal, legacy.ToJsonString());

        Assert.Equal(second, fixture.Router.FindThreadOwner(first));
        var third = await fixture.Router.ReplaceIdleThreadConnectionAsync(first, fixture.Source,
            fixture.Router.ReadAdmission().Revision, fixture.Token);
        Assert.Equal(3, third.Generation);
        Assert.True(fixture.IsArchived(first));
        var row = (await fixture.CallAsync("thread/read", first)).GetProperty("thread");
        Assert.Equal(createdAt, row.GetProperty("createdAt").GetInt64());
        Assert.Equal(createdAt, fixture.Bindings.ReadLogicalThread(first)?.OriginalCreatedAt);
    }

    [Fact]
    public async Task OpaqueCheckpointInAnArchivedHistoryBaseRefusesTheNextMigration()
    {
        await using var fixture = new MigrationFixture(sourceApi: true, targetApi: true);
        var first = await fixture.StartThreadAsync();
        fixture.SeedPortableCheckpoint(first);
        var second = await fixture.ReplaceAsync(first);
        fixture.SeedPortableCheckpoint(first, opaque: true);
        await fixture.RestartAsync();

        var error = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.Router.ReplaceIdleThreadConnectionAsync(first,
            fixture.Source, fixture.Router.ReadAdmission().Revision, fixture.Token));

        Assert.Contains("encrypted model context", error.Message);
        Assert.Equal(second, fixture.Router.FindThreadOwner(first));
        Assert.Single(fixture.Router.ReadThreadMigrationHistory(first));
    }

    [Fact]
    public async Task SpawnedThreadPreventsArchivingOrForkingTheSource()
    {
        await using var fixture = new MigrationFixture(sourceApi: true, targetApi: true);
        var source = await fixture.StartThreadAsync();
        var related = fixture.CreateSpawnedThread(source);

        var error = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.ReplaceAsync(source));

        Assert.Contains("related native chat", error.Message);
        Assert.DoesNotContain("thread/fork", fixture.Methods(fixture.Target));
        Assert.DoesNotContain("thread/archive", fixture.Methods(fixture.Source));
        Assert.False(fixture.IsArchived(source));
        Assert.False(fixture.IsArchived(related));
    }

    [Fact]
    public async Task DefiniteForkRejectionKeepsSourceWritableWithoutRetiringTarget()
    {
        await using var fixture = new MigrationFixture(sourceApi: true, targetApi: true) { ForkError = -32602 };
        var source = await fixture.StartThreadAsync();

        var failure = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.ReplaceAsync(source));

        Assert.False(failure.OutcomeUncertain);
        Assert.Null(fixture.Bindings.ReadLogicalThread(source)?.Pending);
        Assert.Single(fixture.SavedThreads);
        Assert.False(fixture.Current(fixture.Target).HasExited);
        await fixture.CallAsync("turn/start", source);
        Assert.Contains("turn/start", fixture.Methods(fixture.Source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostForkReplyRecoversOnlyTheMarkedDestinationAfterWriterExit(bool omitThreadLineageFromList)
    {
        await using var fixture = new MigrationFixture(sourceApi: true, targetApi: true)
        {
            LoseForkReply = true,
            OmitThreadLineageFromList = omitThreadLineageFromList,
        };
        var source = await fixture.StartThreadAsync();

        var failure = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.ReplaceAsync(source));

        Assert.True(failure.OutcomeUncertain);
        var unknown = Assert.Single(fixture.SavedThreads, id => id != source);
        Assert.Null(fixture.Bindings.ReadLogicalThread(source)?.Pending?.DestinationId);
        Assert.False(fixture.IsArchived(unknown));

        var unresolved = await fixture.Router.RequestAsync("thread/list", cancellationToken: fixture.Token);
        Assert.Equal(source, ReadGuid(Assert.Single(unresolved.GetProperty("data").EnumerateArray()), "id"));
        Assert.NotNull(fixture.Bindings.ReadLogicalThread(source)?.Pending);
        Assert.False(fixture.IsArchived(unknown));

        await fixture.RestartAsync();
        var rows = await fixture.Router.RequestAsync("thread/list", cancellationToken: fixture.Token);
        Assert.Equal(source, ReadGuid(Assert.Single(rows.GetProperty("data").EnumerateArray()), "id"));
        Assert.Null(fixture.Bindings.ReadLogicalThread(source)?.Pending);
        Assert.True(fixture.IsArchived(unknown));
        Assert.False(fixture.IsArchived(source));
        Assert.Equal(fixture.Source, fixture.Router.FindThreadOwner(source)?.ProfileId);
        Assert.DoesNotContain("turn/start", fixture.Methods(fixture.Source).Concat(fixture.Methods(fixture.Target)));
        Assert.Single(fixture.Methods(fixture.Target), method => method == "thread/fork");
    }

    [Fact]
    public async Task SameThreadReplacementPublishesOneOwnerAndLeavesTargetWorkerUsable()
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var proposal = await fixture.Router.ProposeMigrationAsync(thread, fixture.Target, fixture.Token);

        Assert.True(proposal.PreservesNativeThread);
        var binding = await fixture.Router.MigrateIdleThreadAsync(proposal, (_, _) => Task.FromResult(true), fixture.Token);

        Assert.Equal(thread, binding.ThreadId);
        Assert.Equal(fixture.Target, binding.ProfileId);
        Assert.Equal(2, binding.Generation);
        Assert.Contains("thread/unsubscribe", fixture.Methods(fixture.Source));
        Assert.Contains("thread/resume", fixture.Methods(fixture.Target));
        Assert.DoesNotContain("thread/unsubscribe", fixture.Methods(fixture.Target));
        Assert.True(fixture.Current(fixture.Source).HasExited);
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));

        var read = await fixture.Router.RequestAsync("thread/read",
            JsonSerializer.SerializeToElement(new { threadId = thread, includeTurns = true }),
            cancellationToken: fixture.Token);
        Assert.Equal(thread, read.GetProperty("thread").GetProperty("id").GetGuid());
        Assert.Equal(fixture.Target, fixture.Router.FindThreadOwner(thread)?.ProfileId);
        await fixture.Router.RequestAsync("turn/start", JsonSerializer.SerializeToElement(new { threadId = thread }),
            cancellationToken: fixture.Token);
        Assert.Contains("turn/start", fixture.Methods(fixture.Target));
        Assert.DoesNotContain("turn/start", fixture.Methods(fixture.Source));
    }

    [Fact]
    public async Task DesktopGetsCommittedSettingsForTheSameThreadAndKeepsNewExplicitSelections()
    {
        await using var fixture = new MigrationFixture();
        await using var desktop = await fixture.ConnectDesktopAsync();
        var thread = await fixture.StartThreadAsync();
        await fixture.Router.RequestAsync("model/list", profileId: fixture.Target, cancellationToken: fixture.Token);
        var target = fixture.Current(fixture.Target);
        target.EmitStagedSettings = true;

        var binding = await fixture.ReplaceAsync(thread);
        var notification = await desktop.ReceiveAsync();
        Assert.Equal(ThreadSettingsUpdated, ReadString(notification, "method"));
        var update = notification.GetProperty("params");
        Assert.Equal(thread, update.GetProperty("threadId").GetGuid());
        Assert.Equal(binding, fixture.Router.FindThreadOwner(thread));
        Assert.Equal(2, binding.Generation);
        var settings = update.GetProperty("threadSettings");
        Assert.Equal("target-model", ReadString(settings, "model"));
        Assert.Equal("openai", ReadString(settings, "modelProvider"));
        Assert.Equal("medium", ReadString(settings, "effort"));
        Assert.Equal("readOnly", ReadString(settings.GetProperty("sandboxPolicy"), "type"));
        var mode = settings.GetProperty("collaborationMode");
        Assert.Equal("default", ReadString(mode, "mode"));
        Assert.Equal("target-model", ReadString(mode.GetProperty("settings"), "model"));
        Assert.DoesNotContain("thread/settings/update", target.Methods);

        var chosen = new { mode = "plan", settings = new { model = "user-choice", reasoning_effort = "high" } };
        await desktop.SendAsync(new { id = 2, method = "thread/settings/update", @params = new { threadId = thread, collaborationMode = chosen } });
        Assert.Equal(2, (await desktop.ReceiveAsync()).GetProperty("id").GetInt32());
        await desktop.SendAsync(new { id = 3, method = "turn/start", @params = new { threadId = thread, collaborationMode = chosen } });
        Assert.Equal(3, (await desktop.ReceiveAsync()).GetProperty("id").GetInt32());
        Assert.Collection(target.Selections, settingsRequest => VerifySelection(settingsRequest),
            turnRequest => VerifySelection(turnRequest));
        Assert.DoesNotContain("turn/start", fixture.Methods(fixture.Source));
        Assert.Equal(fixture.Source, fixture.Router.DefaultProfileId);

        void VerifySelection(JsonElement parameters) =>
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(chosen), parameters.GetProperty("collaborationMode")));
    }

    [Fact]
    public async Task TargetWithInconsistentComposerSettingsCannotPublishTheOwner()
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var before = fixture.Router.FindThreadOwner(thread);
        await fixture.Router.RequestAsync("model/list", profileId: fixture.Target, cancellationToken: fixture.Token);
        fixture.Current(fixture.Target).InconsistentResumeSettings = true;

        var error = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.ReplaceAsync(thread));

        Assert.Contains("consistent composer settings", error.Message);
        Assert.False(error.OutcomeUncertain);
        Assert.Equal(before, fixture.Router.FindThreadOwner(thread));
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));
    }

    [Fact]
    public async Task QueuedDesktopResumeReplyCannotRestoreThePreviousOwnersSettings()
    {
        await using var fixture = new MigrationFixture();
        await using var desktop = await fixture.ConnectDesktopAsync();
        var thread = await fixture.StartThreadAsync();
        var source = fixture.Current(fixture.Source);
        source.BlockResume = true;
        await desktop.SendAsync(new { id = 2, method = "thread/resume", @params = new { threadId = thread } });
        await source.WaitingForResume.Task.WaitAsync(fixture.Token);

        // Reproduce the delayed reply against a committed journal boundary. A live replacement
        // would additionally require that the old worker no longer has any pending requests.
        var moved = await fixture.PersistInterruptedReplacementAsync(thread, armed: true, committed: true);
        source.FinishResume.TrySetResult();

        var response = await desktop.ReceiveAsync();
        Assert.Equal(2, response.GetProperty("id").GetInt32());
        Assert.False(response.TryGetProperty("result", out _));
        Assert.Contains("connection changed", response.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(moved.Target, fixture.Router.FindThreadOwner(thread));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisabledSourceUsesOnlyNeutralHistoryAndNeverReauthorizesEvenAfterRestart(bool restart)
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var source = fixture.Current(fixture.Source);
        var before = fixture.Bindings.Find(thread);
        var retired = await fixture.DisableSourceAndWaitAsync();
        if (restart) await fixture.RestartAsync();

        Assert.True(source.HasExited);
        Assert.Equal(source.Identity, retired.Writer);
        Assert.Equal(Guid.Empty, fixture.Router.DefaultProfileId);
        Assert.Empty(fixture.Router.GetWorkers());
        Assert.Equal(thread, (await fixture.CallAsync("thread/read", thread, fixture.Source)).GetProperty("thread").GetProperty("id").GetGuid());
        var goal = (await fixture.CallAsync("thread/goal/get", thread)).GetProperty("goal");
        var originalMethods = fixture.Methods(fixture.Source);
        var proposal = await fixture.Router.ProposeMigrationAsync(thread, fixture.Target, fixture.Token);
        Assert.True(proposal.PreservesNativeThread);
        Assert.Equal(before?.InitialProfileRevisionId, proposal.SourceRevisionId);

        await Assert.ThrowsAsync<CodexMultiplexerException>(() =>
            fixture.Router.MigrateIdleThreadAsync(proposal, (_, _) => Task.FromResult(false), fixture.Token));
        Assert.Equal(before, fixture.Bindings.Find(thread));
        Assert.DoesNotContain("thread/resume", fixture.Methods(fixture.Target));

        var replaced = await fixture.ReplaceAsync(thread);
        Assert.Equal(thread, replaced.ThreadId);
        Assert.Equal(fixture.Target, replaced.ProfileId);
        Assert.Equal(2, replaced.Generation);
        Assert.Single(fixture.SavedThreads);
        Assert.Single((await fixture.CallAsync("thread/read", thread)).GetProperty("thread").GetProperty("turns").EnumerateArray());
        Assert.True(JsonElement.DeepEquals(goal, (await fixture.CallAsync("thread/goal/get", thread)).GetProperty("goal")));
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));
        await fixture.CallAsync("turn/start", thread);
        Assert.Single(fixture.Methods(fixture.Target), method => method == "turn/start");
        Assert.Equal(originalMethods, fixture.Methods(fixture.Source));
        Assert.Same(source, fixture.Current(fixture.Source));
        Assert.Equal(1, fixture.SourcePreparationCount);
        Assert.Contains("thread/queue/list", fixture.Methods(Guid.Empty));
        Assert.DoesNotContain("thread/resume", fixture.Methods(Guid.Empty));
    }

    [Fact]
    public async Task DisabledSourceIsNotMovableWhileItIsStillDrainingAcceptedWork()
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        await fixture.CallAsync("turn/start", thread);
        var source = fixture.Current(fixture.Source);
        await fixture.SetSourceEnabledAsync(false);

        Assert.Equal(CodexMultiplexerAvailability.Draining, fixture.Router.ReadAdmission().Profiles[fixture.Source]);
        await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.ReplaceAsync(thread));
        Assert.False(source.HasExited);
        Assert.Equal(fixture.Source, fixture.Router.GetExecution(thread)?.ProfileId);
        Assert.Empty(fixture.Methods(fixture.Target));
        Assert.Null(fixture.Bindings.ReadIdleRetirement(fixture.Source));
    }

    [Fact]
    public async Task DisabledSourceForcesAConfirmedExitAndRetainsTheBindingOnNativeTargetRefusal()
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var before = fixture.Bindings.Find(thread);
        var retired = await fixture.DisableSourceAndWaitAsync();
        var originalMethods = fixture.Methods(fixture.Source);
        fixture.UnverifiableWriter = retired.Writer;
        var blocked = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.ReplaceAsync(thread));
        Assert.True(blocked.OutcomeUncertain);
        Assert.Empty(fixture.Methods(fixture.Target));

        fixture.UnverifiableWriter = null;
        fixture.RejectTargetResume = true;
        await Assert.ThrowsAsync<CodexAppServerRpcException>(() => fixture.ReplaceAsync(thread));
        Assert.Equal(before, fixture.Bindings.Find(thread));
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));
        Assert.Equal(thread, (await fixture.CallAsync("thread/read", thread)).GetProperty("thread").GetProperty("id").GetGuid());
        Assert.Equal(originalMethods, fixture.Methods(fixture.Source));
        Assert.Equal(1, fixture.SourcePreparationCount);
        Assert.DoesNotContain("turn/start", fixture.Methods(fixture.Target));
    }

    [Fact]
    public async Task CancelAfterColdTargetDispatchReleasesItWithoutRestoringOrStartingTheDisabledSource()
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var original = fixture.Bindings.Find(thread);
        var retired = await fixture.DisableSourceAndWaitAsync();
        var proposal = await fixture.Router.ProposeMigrationAsync(thread, fixture.Target, fixture.Token);
        var target = fixture.Current(fixture.Target);
        target.BlockResume = true;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        var replacement = fixture.Router.MigrateIdleThreadAsync(proposal, (_, _) => Task.FromResult(true), cancellation.Token);
        await target.WaitingForResume.Task.WaitAsync(fixture.Token);

        var staged = fixture.Bindings.ReadReplacementIntent(thread);
        Assert.NotNull(staged);
        Assert.True(staged.SourceAlreadyReleased);
        Assert.Equal(retired.Writer, staged.SourceWriter);
        Assert.Equal(target.Identity, staged.TargetWriter);
        Assert.Equal(original, fixture.Bindings.Find(thread));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replacement);

        Assert.True(target.HasExited);
        Assert.Equal(original, fixture.Bindings.Find(thread));
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));
        Assert.Equal(1, fixture.SourcePreparationCount);
        Assert.DoesNotContain("thread/resume", fixture.Methods(fixture.Source));
        Assert.DoesNotContain("turn/start", fixture.Methods(fixture.Source).Concat(fixture.Methods(fixture.Target)));
    }

    [Theory]
    [InlineData(ColdHistoryFault.QueuedInput)]
    [InlineData(ColdHistoryFault.ActiveGoal)]
    [InlineData(ColdHistoryFault.IncompleteTurn)]
    [InlineData(ColdHistoryFault.WrongProvider)]
    public async Task DisabledSourceRejectsAnUnverifiedNativeHistoryBoundary(ColdHistoryFault fault)
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var before = fixture.Bindings.Find(thread);
        await fixture.DisableSourceAndWaitAsync();
        fixture.ReaderFault = fault;

        await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.ReplaceAsync(thread));
        Assert.Equal(before, fixture.Bindings.Find(thread));
        Assert.Empty(fixture.Methods(fixture.Target));
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));
        Assert.Equal(1, fixture.SourcePreparationCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EncryptedContextRefusesBeforeStartingTheTargetOrChangingTheSource(bool disabledSource, bool checkpoint)
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var path = fixture.Rollout(thread);
        // Put the sensitive item after a full read buffer, as in a large native checkpoint.
        File.AppendAllText(path, NativeRolloutLine("response_item", new { type = "message", text = new string('x', 16_384) }));
        var reasoning = new { type = "reasoning", encrypted_content = "synthetic-opaque" };
        var record = checkpoint
            ? NativeRolloutLine("compacted", new
            {
                message = "",
                replacement_history = new[] { new { type = "compaction", reasoning.encrypted_content } },
                compaction_response_id = "synthetic-remote-id",
            })
            : NativeRolloutLine("response_item", reasoning);
        File.AppendAllText(path, record);
        var before = fixture.Bindings.Find(thread);
        var file = File.ReadAllBytes(path);
        var source = fixture.Current(fixture.Source);
        if (disabledSource)
        {
            await fixture.DisableSourceAndWaitAsync();
            await fixture.RestartAsync();
        }
        var sourceMethods = fixture.Methods(fixture.Source);
        var history = await fixture.CallAsync("thread/read", thread);
        var goal = await fixture.CallAsync("thread/goal/get", thread);

        var failure = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.ReplaceAsync(thread));

        Assert.False(failure.OutcomeUncertain);
        Assert.Contains("encrypted model context", failure.Message);
        Assert.DoesNotContain("synthetic-opaque", failure.Message);
        Assert.Equal(before, fixture.Bindings.Find(thread));
        Assert.Equal(file, File.ReadAllBytes(path));
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));
        Assert.False(fixture.HasStarted(fixture.Target));
        Assert.Equal(disabledSource, source.HasExited);
        Assert.Same(source, fixture.Current(fixture.Source));
        Assert.Equal(1, fixture.SourcePreparationCount);
        Assert.Single(fixture.SavedThreads);
        Assert.True(JsonElement.DeepEquals(history, await fixture.CallAsync("thread/read", thread)));
        Assert.True(JsonElement.DeepEquals(goal, await fixture.CallAsync("thread/goal/get", thread)));
        if (disabledSource)
        {
            Assert.Equal(sourceMethods, fixture.Methods(fixture.Source));
            Assert.Empty(fixture.Router.GetWorkers());
        }
        else
        {
            Assert.DoesNotContain("thread/unsubscribe", fixture.Methods(fixture.Source));
            Assert.Equal(source.ProcessId, fixture.Writers[thread]);
            fixture.Router.SetDefaultProfile(fixture.Target);
            await fixture.CallAsync("turn/start", thread);
            Assert.Single(fixture.Methods(fixture.Source), method => method == "turn/start");
            Assert.False(fixture.HasStarted(fixture.Target));
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-thread")]
    [InlineData("unknown-record")]
    [InlineData("truncated-tail")]
    [InlineData("remote-checkpoint")]
    [InlineData("remote-checkpoint-without-history")]
    [InlineData("remote-checkpoint-with-reference")]
    [InlineData("remote-checkpoint-without-saved-summary")]
    [InlineData("mismatched-checkpoint-metadata")]
    public async Task UnverifiedRolloutCannotAuthorizeReplacement(string fault)
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var path = fixture.Rollout(thread);
        var original = fixture.Router.FindThreadOwner(thread);
        switch (fault)
        {
            case "missing": File.Delete(path); break;
            case "wrong-thread": File.WriteAllText(path, NativeRolloutLine("session_meta", new { id = Guid.NewGuid() })); break;
            case "unknown-record": File.AppendAllText(path, NativeRolloutLine("future_context", new { })); break;
            case "truncated-tail": File.AppendAllText(path, "{\"type\":\"response_item\""); break;
            case "remote-checkpoint" or "remote-checkpoint-without-history" or "remote-checkpoint-with-reference" or
                "remote-checkpoint-without-saved-summary" or "mismatched-checkpoint-metadata":
                const string summary = "fixture summary";
                object[]? history = fault switch
                {
                    "remote-checkpoint-without-history" => null,
                    "remote-checkpoint-with-reference" => [LocalSummary(summary), new { type = "context_compaction" }],
                    "remote-checkpoint-without-saved-summary" => [LocalSummary("another message")],
                    "mismatched-checkpoint-metadata" => [LocalSummary(summary)],
                    _ => [],
                };
                File.AppendAllText(path, NativeRolloutLine("compacted", new
                {
                    message = summary,
                    replacement_history = history,
                    replacement_history_metadata = fault == "mismatched-checkpoint-metadata" ? Array.Empty<object>() : null,
                    compaction_response_id = "synthetic-remote-id",
                }));
                break;
        }

        var failure = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.ReplaceAsync(thread));

        Assert.Contains("could not be verified for transfer", failure.Message);
        Assert.False(failure.OutcomeUncertain);
        Assert.Equal(original, fixture.Router.FindThreadOwner(thread));
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));
        Assert.False(fixture.HasStarted(fixture.Target));
        Assert.DoesNotContain("thread/unsubscribe", fixture.Methods(fixture.Source));
    }

    private static object LocalSummary(string text) => new
    {
        type = "message",
        role = "user",
        content = new[] { new { type = "input_text", text } },
    };

    [Theory]
    [InlineData("provider-image")]
    [InlineData("external-audio")]
    [InlineData("response-handle")]
    [InlineData("encrypted-arguments")]
    public async Task ReferencesBoundToTheSourceCannotBeTransferred(string reference)
    {
        await using var fixture = new MigrationFixture(sourceApi: false, targetApi: true);
        var thread = await fixture.StartThreadAsync();
        var original = fixture.Router.FindThreadOwner(thread);
        object record = reference switch
        {
            "provider-image" => new { type = "message", content = new[] { new { type = "input_image", file_id = "fixture-remote-file" } } },
            "external-audio" => new { type = "function_call_output", output = new[] { new { type = "input_audio", audio_url = "https://example.invalid/file" } } },
            "response-handle" => new { type = "message", previous_response_id = "fixture-previous-response" },
            _ => new { type = "function_call", encrypted_function_args = new[] { "fixture-encrypted" } },
        };
        File.AppendAllText(fixture.Rollout(thread), NativeRolloutLine("response_item", record));

        var error = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.ReplaceAsync(thread));

        Assert.Contains(reference == "encrypted-arguments" ? "encrypted model context" : "depends on an external file or response", error.Message);
        Assert.Equal(original, fixture.Router.FindThreadOwner(thread));
        Assert.False(fixture.HasStarted(fixture.Target));
        Assert.DoesNotContain("thread/archive", fixture.Methods(fixture.Source));
    }

    [Fact]
    public async Task LocalCompactionAndUnencryptedReasoningDoNotBlockReplacement()
    {
        await using var fixture = new MigrationFixture { TargetModalities = ["text", "image"] };
        var thread = await fixture.StartThreadAsync();
        var path = fixture.Rollout(thread);
        File.AppendAllText(path, NativeRolloutLine("response_item", new { type = "reasoning", encrypted_content = (string?)null }));
        File.AppendAllText(path, NativeRolloutLine("response_item", new
        {
            type = "message",
            content = new[] { new { type = "input_image", image_url = "data:image/png;base64,eA==" } },
        }));
        File.AppendAllText(path, NativeRolloutLine("compacted", new
        {
            message = "local summary discussing the encrypted_content field",
            replacement_history = new[] { new { type = "message", text = new string('x', 16_384) } },
            compaction_response_id = (string?)null,
        }));

        var binding = await fixture.ReplaceAsync(thread);

        Assert.Equal(thread, binding.ThreadId);
        Assert.Equal(fixture.Target, binding.ProfileId);
    }

    [Theory]
    [InlineData(false, "text")]
    [InlineData(true, "text")]
    [InlineData(true, null)]
    public async Task UnverifiedTargetImageSupportLeavesTheOriginalChatAndGoalUnchanged(bool targetApi, string? modality)
    {
        await using var fixture = new MigrationFixture(targetApi: targetApi)
        {
            TargetModalities = modality is null ? null : [modality],
        };
        var chat = await fixture.StartThreadAsync();
        var source = fixture.Router.FindThreadOwner(chat);
        var goal = await fixture.CallAsync("thread/goal/get", chat);
        File.AppendAllText(fixture.Rollout(chat), NativeRolloutLine("response_item", new
        {
            type = "message",
            content = new[] { new { type = "input_image", image_url = "data:image/png;base64,eA==" } },
        }));

        var refusal = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.ReplaceAsync(chat));

        Assert.Contains("support for the media", refusal.Message);
        Assert.False(refusal.OutcomeUncertain);
        Assert.Equal(source, fixture.Router.FindThreadOwner(chat));
        Assert.True(JsonElement.DeepEquals(goal, await fixture.CallAsync("thread/goal/get", chat)));
        Assert.Single(fixture.SavedThreads);
        Assert.Empty(fixture.Router.ReadThreadMigrationHistory(chat));
        Assert.DoesNotContain("thread/unsubscribe", fixture.Methods(fixture.Source));
        Assert.DoesNotContain("thread/archive", fixture.Methods(fixture.Source));
        Assert.DoesNotContain("thread/fork", fixture.Methods(fixture.Target));
        Assert.DoesNotContain("thread/resume", fixture.Methods(fixture.Target));
    }

    [Fact]
    public async Task TargetMediaCapabilityIsRecheckedAfterConsentIsProposed()
    {
        await using var fixture = new MigrationFixture(targetApi: true) { TargetModalities = ["text", "audio"] };
        var chat = await fixture.StartThreadAsync();
        File.AppendAllText(fixture.Rollout(chat), NativeRolloutLine("response_item", new
        {
            type = "function_call_output",
            output = new[] { new { type = "input_audio", audio_url = "data:audio/wav;base64,eA==" } },
        }));
        var proposal = await fixture.Router.ProposeMigrationAsync(chat, fixture.Target, fixture.Token);
        fixture.TargetModalities = ["text", "image"];

        var refusal = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.Router.MigrateIdleThreadAsync(proposal,
            (exact, _) => Task.FromResult(exact == proposal), fixture.Token));

        Assert.Contains("support for the media", refusal.Message);
        Assert.Equal(fixture.Source, fixture.Router.FindThreadOwner(chat)?.ProfileId);
        Assert.DoesNotContain("thread/fork", fixture.Methods(fixture.Target));
    }

    [Fact]
    public async Task ExistingConsentCannotSkipRecheckingTheDurableContext()
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var proposal = await fixture.Router.ProposeMigrationAsync(thread, fixture.Target, fixture.Token);
        File.AppendAllText(fixture.Rollout(thread), NativeRolloutLine("response_item",
            new { type = "reasoning", encrypted_content = "synthetic-late-reasoning" }));
        var targetRequests = fixture.Methods(fixture.Target);

        var failure = await Assert.ThrowsAsync<CodexMultiplexerException>(() =>
            fixture.Router.MigrateIdleThreadAsync(proposal, (_, _) => Task.FromResult(true), fixture.Token));

        Assert.Contains("encrypted model context", failure.Message);
        Assert.Equal(fixture.Source, fixture.Router.FindThreadOwner(thread)?.ProfileId);
        Assert.Equal(targetRequests, fixture.Methods(fixture.Target));
        Assert.DoesNotContain("thread/unsubscribe", fixture.Methods(fixture.Source));
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task UnverifiedStoredResourceLinksCannotMove(bool targetApi, bool attachedAfterProposal)
    {
        await using var fixture = new MigrationFixture(targetApi: targetApi);
        var thread = await fixture.StartThreadAsync();
        var original = fixture.Router.FindThreadOwner(thread);
        var goal = await fixture.CallAsync("thread/goal/get", thread);
        var proposal = attachedAfterProposal ? await fixture.Router.ProposeMigrationAsync(thread, fixture.Target, fixture.Token) : null;
        fixture.AddStoredResourceLink(thread);

        var refusal = await Assert.ThrowsAsync<CodexMultiplexerException>(() => proposal is null
            ? fixture.ReplaceAsync(thread)
            : fixture.Router.MigrateIdleThreadAsync(proposal, (_, _) => Task.FromResult(true), fixture.Token));

        Assert.Contains("stored resource links", refusal.Message);
        Assert.False(refusal.OutcomeUncertain);
        Assert.Equal(attachedAfterProposal, fixture.HasStarted(fixture.Target));
        Assert.Equal(original, fixture.Router.FindThreadOwner(thread));
        Assert.True(JsonElement.DeepEquals(goal, await fixture.CallAsync("thread/goal/get", thread)));
        Assert.Single(fixture.SavedThreads);
        Assert.Empty(fixture.Router.ReadThreadMigrationHistory(thread));
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));
        Assert.DoesNotContain("thread/unsubscribe", fixture.Methods(fixture.Source));
        Assert.DoesNotContain("thread/archive", fixture.Methods(fixture.Source));
        Assert.DoesNotContain("thread/fork", fixture.Methods(fixture.Target));
        Assert.DoesNotContain("thread/resume", fixture.Methods(fixture.Target));
    }

    [Fact]
    public async Task ANewWorkerInvalidatesThePreviousIdleExitBeforeAcceptingWork()
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var retired = await fixture.DisableSourceAndWaitAsync();
        await fixture.SetSourceEnabledAsync(true);
        await fixture.Router.RequestAsync("model/list", JsonSerializer.SerializeToElement(new { }),
            profileId: fixture.Source, cancellationToken: fixture.Token);
        var replacement = fixture.Current(fixture.Source);
        Assert.NotEqual(retired.Writer, replacement.Identity);
        Assert.Null(fixture.Bindings.ReadIdleRetirement(fixture.Source));
        await replacement.DisposeAsync(); // An abrupt exit cannot prove the last admitted state was idle.
        await fixture.SetSourceEnabledAsync(false);
        await fixture.WaitUntilAsync(() => fixture.Router.ReadAdmission().Profiles[fixture.Source] == CodexMultiplexerAvailability.Disabled);

        var blocked = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.ReplaceAsync(thread));
        Assert.True(blocked.OutcomeUncertain);
        Assert.Equal(fixture.Source, fixture.Bindings.Find(thread)?.ProfileId);
        Assert.Equal(thread, (await fixture.CallAsync("thread/read", thread)).GetProperty("thread").GetProperty("id").GetGuid());
        Assert.Empty(fixture.Methods(fixture.Target));
    }

    [Fact]
    public async Task NativeReplacementAcceptsAnAlternateSpellingOfTheSameRollout()
    {
        await using var fixture = new MigrationFixture();
        fixture.RewriteTargetRolloutPath = path => OperatingSystem.IsWindows() ? @"\\?\" + path :
            Path.Combine(Path.GetDirectoryName(path)!, ".", Path.GetFileName(path));
        var thread = await fixture.StartThreadAsync();

        var binding = await fixture.Router.ReplaceIdleThreadConnectionAsync(thread, fixture.Target,
            fixture.Router.ReadAdmission().Revision, fixture.Token);

        Assert.Equal(thread, binding.ThreadId);
        Assert.Equal(fixture.Target, binding.ProfileId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativeReplacementRejectsADifferentExistingRollout(bool insideWorkspace)
    {
        await using var fixture = new MigrationFixture();
        fixture.RewriteTargetRolloutPath = source =>
        {
            var other = Path.Combine(Path.GetDirectoryName(source)!, insideWorkspace ? "other.jsonl" : "../other.jsonl");
            File.WriteAllText(other, "{}");
            return other;
        };
        var thread = await fixture.StartThreadAsync();

        var failure = await Assert.ThrowsAsync<CodexMultiplexerException>(() =>
            fixture.Router.ReplaceIdleThreadConnectionAsync(thread, fixture.Target, fixture.Router.ReadAdmission().Revision, fixture.Token));

        Assert.Contains("(path)", failure.Message);
        Assert.False(failure.OutcomeUncertain);
        Assert.Equal(fixture.Source, fixture.Router.FindThreadOwner(thread)?.ProfileId);
    }

    [Fact]
    public async Task NativeReplacementDoesNotPublishWithAnUnverifiedCreationTime()
    {
        await using var fixture = new MigrationFixture();
        fixture.TargetCreationTimeOffset = 1;
        var thread = await fixture.StartThreadAsync();
        var original = fixture.Router.FindThreadOwner(thread);

        var failure = await Assert.ThrowsAsync<CodexMultiplexerException>(() =>
            fixture.Router.ReplaceIdleThreadConnectionAsync(thread, fixture.Target, fixture.Router.ReadAdmission().Revision, fixture.Token));

        Assert.Contains("(createdAt)", failure.Message);
        Assert.False(failure.OutcomeUncertain);
        Assert.Equal(original, fixture.Router.FindThreadOwner(thread));
        Assert.Equal(fixture.Current(fixture.Source).ProcessId, fixture.Writers[thread]);
    }

    [Fact]
    public async Task ExplicitTargetResumeFailureDoesNotAttemptUnadmittedRollbackAndCleansAdmission()
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var proposal = await fixture.Router.ProposeMigrationAsync(thread, fixture.Target, fixture.Token);
        fixture.RejectTargetResume = true;

        await Assert.ThrowsAsync<CodexAppServerRpcException>(() =>
            fixture.Router.MigrateIdleThreadAsync(proposal, (_, _) => Task.FromResult(true), fixture.Token));

        Assert.Equal(fixture.Source, fixture.Router.FindThreadOwner(thread)?.ProfileId);
        Assert.DoesNotContain("thread/unsubscribe", fixture.Methods(fixture.Target));

        fixture.RejectTargetResume = false;
        var retry = await fixture.Router.ProposeMigrationAsync(thread, fixture.Target, fixture.Token);
        var binding = await fixture.Router.MigrateIdleThreadAsync(retry, (_, _) => Task.FromResult(true), fixture.Token);
        Assert.Equal(fixture.Target, binding.ProfileId);
    }

    [Fact]
    public async Task ExplicitSourceUnsubscribeFailureDoesNotPoisonTheNextMigrationAttempt()
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var proposal = await fixture.Router.ProposeMigrationAsync(thread, fixture.Target, fixture.Token);
        fixture.RejectSourceUnsubscribe = true;

        await Assert.ThrowsAsync<CodexAppServerRpcException>(() =>
            fixture.Router.MigrateIdleThreadAsync(proposal, (_, _) => Task.FromResult(true), fixture.Token));

        Assert.Equal(fixture.Source, fixture.Router.FindThreadOwner(thread)?.ProfileId);
        Assert.DoesNotContain("thread/resume", fixture.Methods(fixture.Target));

        fixture.RejectSourceUnsubscribe = false;
        var binding = await fixture.Router.MigrateIdleThreadAsync(proposal, (_, _) => Task.FromResult(true), fixture.Token);
        Assert.Equal(fixture.Target, binding.ProfileId);
    }

    [Fact]
    public async Task VerificationFailureReleasesTargetWriterBeforeRestoringSource()
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var proposal = await fixture.Router.ProposeMigrationAsync(thread, fixture.Target, fixture.Token);
        var original = fixture.Router.FindThreadOwner(thread);
        var source = fixture.Current(fixture.Source);
        var target = fixture.Current(fixture.Target);
        fixture.ChangeTargetHistory = true;

        var failure = await Assert.ThrowsAsync<CodexMultiplexerException>(() =>
            fixture.Router.MigrateIdleThreadAsync(proposal, (_, _) => Task.FromResult(true), fixture.Token));

        Assert.False(failure.OutcomeUncertain);
        Assert.Contains("(title)", failure.Message);
        Assert.DoesNotContain("incorrect-title", failure.Message);
        Assert.Equal(original, fixture.Router.FindThreadOwner(thread));
        Assert.True(source.HasExited);
        Assert.Contains("thread/unsubscribe", target.Methods);
        Assert.True(target.HasExited);
        Assert.Contains("thread/resume", fixture.Current(fixture.Source).Methods);
        Assert.Equal(fixture.Current(fixture.Source).ProcessId, fixture.Writers[thread]);
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));
    }

    [Fact]
    public async Task CancellationAfterDispatchReleasesAnUnconfirmedWriterWithoutReplayingARequest()
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var proposal = await fixture.Router.ProposeMigrationAsync(thread, fixture.Target, fixture.Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        var target = fixture.Current(fixture.Target);
        target.BlockResume = true;
        var replacement = fixture.Router.MigrateIdleThreadAsync(proposal, (_, _) => Task.FromResult(true), cancellation.Token);
        await target.WaitingForResume.Task.WaitAsync(fixture.Token);
        var staged = fixture.Bindings.ReadReplacementIntent(thread);
        Assert.NotNull(staged);
        Assert.Equal(target.Identity, staged.TargetWriter);
        Assert.Equal(staged.Source, fixture.Router.FindThreadOwner(thread));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replacement);

        Assert.True(target.HasExited);
        Assert.DoesNotContain("thread/unsubscribe", target.Methods);
        Assert.Equal(fixture.Current(fixture.Source).ProcessId, fixture.Writers[thread]);
        Assert.Equal(fixture.Source, fixture.Router.FindThreadOwner(thread)?.ProfileId);
        Assert.DoesNotContain("turn/start", fixture.Methods(fixture.Source).Concat(fixture.Methods(fixture.Target)));
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));
    }

    [Fact]
    public async Task UnconfirmedRollbackDoesNotStopAnotherChatOrReadmitTheSourceWriter()
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var other = await fixture.StartThreadAsync(fixture.Target);
        await fixture.Router.RequestAsync("turn/start", JsonSerializer.SerializeToElement(new { threadId = other }),
            cancellationToken: fixture.Token);
        var proposal = await fixture.Router.ProposeMigrationAsync(thread, fixture.Target, fixture.Token);
        var target = fixture.Current(fixture.Target);
        fixture.ChangeTargetHistory = true;

        var failure = await Assert.ThrowsAsync<CodexMultiplexerException>(() =>
            fixture.Router.MigrateIdleThreadAsync(proposal, (_, _) => Task.FromResult(true), fixture.Token));

        Assert.True(failure.OutcomeUncertain);
        Assert.False(target.HasExited);
        Assert.Equal(fixture.Target, fixture.Router.GetExecution(other)?.ProfileId);
        Assert.Equal(fixture.Source, fixture.Router.FindThreadOwner(thread)?.ProfileId);
        var refused = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.Router.RequestAsync("turn/start",
            JsonSerializer.SerializeToElement(new { threadId = thread }), cancellationToken: fixture.Token));
        Assert.True(refused.OutcomeUncertain);
        Assert.DoesNotContain("thread/resume", fixture.Methods(fixture.Source));
        Assert.Equal(target.Identity, fixture.Bindings.ReadReplacementIntent(thread)?.TargetWriter);
    }

    [Theory]
    [InlineData(false, false)] // Prepared, before target dispatch.
    [InlineData(true, false)]  // Target may have received resume, before owner publication.
    [InlineData(true, true)]   // Binding rename committed, before cleanup.
    public async Task RestartUsesTheCommittedBindingOnlyAndNeverReplaysWork(bool armed, bool committed)
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var intent = await fixture.PersistInterruptedReplacementAsync(thread, armed, committed);
        var expected = committed ? intent.Target : intent.Source;
        await fixture.RestartAsync();

        Assert.Equal(fixture.Source, fixture.Router.DefaultProfileId);
        Assert.Equal(expected, fixture.Router.FindThreadOwner(thread));
        var read = await fixture.CallAsync("thread/read", thread);
        var goal = (await fixture.CallAsync("thread/goal/get", thread)).GetProperty("goal");
        Assert.Equal(thread, read.GetProperty("thread").GetProperty("id").GetGuid());
        Assert.Single(read.GetProperty("thread").GetProperty("turns").EnumerateArray());
        Assert.Equal("paused", goal.GetProperty("status").GetString());
        Assert.Equal(205, goal.GetProperty("tokensUsed").GetInt32());
        Assert.Equal(5000, goal.GetProperty("tokenBudget").GetInt32());
        Assert.Equal(7, goal.GetProperty("timeUsedSeconds").GetInt32());
        Assert.Single(fixture.SavedThreads);
        Assert.Empty(fixture.Router.GetWorkers());
        Assert.Equal(intent, fixture.Bindings.ReadReplacementIntent(thread));

        var sent = await fixture.CallAsync("turn/start", thread);
        Assert.Equal("next-turn", sent.GetProperty("turn").GetProperty("id").GetString());
        Assert.Equal(fixture.Current(expected.ProfileId).ProcessId, fixture.Writers[thread]);
        Assert.Single(fixture.Methods(expected.ProfileId), method => method == "turn/start");
        Assert.DoesNotContain("turn/start", fixture.Methods(committed ? fixture.Source : fixture.Target));
        Assert.DoesNotContain("thread/goal/set", fixture.Methods(fixture.Source).Concat(fixture.Methods(fixture.Target)));
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));
        Assert.Equal(expected, fixture.Router.FindThreadOwner(thread));
    }

    [Fact]
    public async Task UnverifiableWriterAfterRestartBlocksMutationsButNeverBlocksStoredHistory()
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var intent = await fixture.PersistInterruptedReplacementAsync(thread, armed: true, committed: false);
        fixture.UnverifiableWriter = intent.TargetWriter;
        await fixture.RestartAsync();

        foreach (var method in new[] { "turn/start", "thread/resume", "thread/archive", "thread/compact/start", "thread/goal/set", "thread/queue/add" })
        {
            var blocked = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.CallAsync(method, thread));
            Assert.True(blocked.OutcomeUncertain);
        }
        var history = await fixture.CallAsync("thread/read", thread, fixture.Source);
        Assert.Equal(thread, history.GetProperty("thread").GetProperty("id").GetGuid());
        Assert.Empty(fixture.Router.GetWorkers());
        Assert.Equal(intent, fixture.Bindings.ReadReplacementIntent(thread));
        Assert.Equal(intent.Source, fixture.Router.FindThreadOwner(thread));

        fixture.UnverifiableWriter = null;
        await fixture.CallAsync("turn/start", thread);
        Assert.Contains("turn/start", fixture.Methods(fixture.Source));
        Assert.DoesNotContain("turn/start", fixture.Methods(fixture.Target));
        Assert.Null(fixture.Bindings.ReadReplacementIntent(thread));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownIntentVersionOrUnmatchedOwnerCanNeverAuthorizeAWriter(bool unknownVersion)
    {
        await using var fixture = new MigrationFixture();
        var thread = await fixture.StartThreadAsync();
        var intent = await fixture.PersistInterruptedReplacementAsync(thread, armed: true, committed: true);
        await fixture.RestartAsync();
        var incompatible = unknownVersion ? intent with { Version = intent.Version + 1 } :
            intent with
            {
                Source = intent.Source with { Generation = intent.Source.Generation + 3 },
                Target = intent.Target with { Generation = intent.Target.Generation + 3 },
            };
        File.WriteAllBytes(Path.Combine(fixture.Workspace.ReplacementIntentsDirectory, $"{thread:D}.json"),
            JsonSerializer.SerializeToUtf8Bytes(incompatible));

        var refused = await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.CallAsync("turn/start", thread));
        Assert.True(refused.OutcomeUncertain);
        Assert.True(fixture.Bindings.HasPendingReplacement(thread));
        Assert.Equal(intent.Target, fixture.Router.FindThreadOwner(thread));
        Assert.Equal(thread, (await fixture.CallAsync("thread/read", thread)).GetProperty("thread").GetProperty("id").GetGuid());
        Assert.Empty(fixture.Router.GetWorkers());
    }

    [Fact]
    public async Task MainWindowAdoptsAStoredNativeChatOnlyAfterAnExplicitConnectionChoice()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var fixture = new MigrationFixture(targetApi: true, useMainStorage: true);
        var original = await fixture.StartThreadAsync();
        await fixture.RestartAsync();
        File.Delete(Path.Combine(fixture.Workspace.BindingsDirectory, $"{original:D}.json"));
        var before = (await fixture.CallAsync("thread/read", original)).GetProperty("thread");
        Assert.Null(fixture.Router.FindThreadOwner(original));
        await Assert.ThrowsAsync<CodexMultiplexerException>(() => fixture.CallAsync("turn/start", original));

        var adopted = await fixture.ReplaceAsync(original);

        Assert.Equal(fixture.Target, adopted.ProfileId);
        Assert.Equal(original, adopted.LogicalThreadId);
        Assert.True(fixture.IsArchived(original));
        Assert.Contains("thread/fork", fixture.Methods(fixture.Target));
        Assert.DoesNotContain("turn/start", fixture.Methods(fixture.Target));
        var after = (await fixture.CallAsync("thread/read", original)).GetProperty("thread");
        Assert.Equal(original, after.GetProperty("id").GetGuid());
        Assert.True(JsonElement.DeepEquals(before.GetProperty("turns"), after.GetProperty("turns")));
    }

    private sealed class MigrationFixture : IAsyncDisposable
    {
        private readonly TemporaryDirectory _directory = new();
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
        private readonly ConcurrentDictionary<Guid, NativeThread> _threads = [];
        private readonly Dictionary<Guid, List<NativeMigrationProcess>> _processes = [];
        private readonly string _project;
        private readonly string _sessions;
        private readonly CodexProfileRevisionStore _store;
        private readonly CodexMultiplexerProfile _sourceProfile;
        private readonly CodexMultiplexerProfile _targetProfile;
        private CodexAppServerMultiplexer _router;
        private int _sourcePreparations;
        private int _targetPreparations;
        private bool _sourceEnabled = true;

        private readonly string _protocolVersion;
        public MigrationFixture(bool sourceApi = false, bool targetApi = false, bool useMainStorage = false,
            string protocolVersion = NativeVersion)
        {
            _protocolVersion = protocolVersion;
            Source = Guid.NewGuid();
            Target = Guid.NewGuid();
            _project = Path.Combine(_directory.Path, "project");
            _sessions = Path.Combine(_directory.Path, "native", "sessions");
            Directory.CreateDirectory(_project);
            Directory.CreateDirectory(_sessions);

            var native = Path.Combine(_directory.Path, "native");
            Workspace = useMainStorage ? new(Path.Combine(_directory.Path, "managed"), native, native) : new(native);
            Bindings = new(Workspace);
            _store = new(Path.Combine(_directory.Path, "revisions"),
                Path.Combine(_directory.Path, "catalogs"), new TestConfigFileSystem());
            _sourceProfile = PrepareProfile(_store, Source, "source-model", sourceApi);
            _targetProfile = PrepareProfile(_store, Target, "target-model", targetApi);
            _router = OpenRouter();
        }

        private CodexMultiplexerRegistration[] Registrations(bool sourceEnabled) =>
        [
            new(Source, sourceEnabled, _ =>
            {
                Interlocked.Increment(ref _sourcePreparations);
                return Task.FromResult(_sourceProfile);
            }) { Files = _sourceProfile.Files },
            new(Target, true, _ =>
            {
                Interlocked.Increment(ref _targetPreparations);
                return Task.FromResult(_targetProfile);
            }) { Files = _targetProfile.Files },
        ];

        private CodexAppServerMultiplexer OpenRouter() =>
            new(Workspace, _store, Registrations(_sourceEnabled), _sourceEnabled ? Source : null, _project, Path.Combine(_directory.Path, "private"),
                (profile, _, _, _) => Task.FromResult<ICodexMultiplexerProcess>(CreateProcess(profile.ProfileId)), workerCapacity: 2,
                hasReplacementWriterExited: writer => writer != UnverifiableWriter &&
                    _processes.Values.SelectMany(group => group).Any(process => process.Identity == writer && process.HasExited),
                startWorkspaceReader: (_, _) => Task.FromResult<ICodexMultiplexerProcess>(CreateProcess(Guid.Empty)),
                protocolVersion: _protocolVersion);

        public Guid Source { get; }
        public Guid Target { get; }
        public bool RejectSourceUnsubscribe { get; set; }
        public bool RejectTargetResume { get; set; }
        public bool ChangeTargetHistory { get; set; }
        public Func<string, string>? RewriteTargetRolloutPath { get; set; }
        public long TargetCreationTimeOffset { get; set; }
        public string[]? TargetModalities { get; set; } = ["text"];
        public int? ForkError { get; set; }
        public bool LoseForkReply { get; set; }
        public bool OmitThreadLineageFromList { get; set; }
        public CodexManagedWorkspace Workspace { get; }
        public CodexThreadBindings Bindings { get; }
        public CodexThreadWriterIdentity? UnverifiableWriter { get; set; }
        public ColdHistoryFault ReaderFault { get; set; }
        public int SourcePreparationCount => Volatile.Read(ref _sourcePreparations);
        public int TargetPreparationCount => Volatile.Read(ref _targetPreparations);
        public ConcurrentDictionary<Guid, int> Writers { get; } = [];
        public ICollection<Guid> SavedThreads => _threads.Keys;
        public CancellationToken Token => _stop.Token;
        public CodexAppServerMultiplexer Router => _router;

        public async Task<MigrationDesktop> ConnectDesktopAsync()
        {
            var pair = await SocketPairAsync(Token);
            var desktop = new MigrationDesktop(pair.Client, _router.RunDesktopAsync(pair.Server, Token), Token);
            try
            {
                await desktop.SendAsync(new { id = 1, method = "initialize", @params = new { clientInfo = new { name = "fixture" } } });
                Assert.Equal(1, (await desktop.ReceiveAsync()).GetProperty("id").GetInt32());
                return desktop;
            }
            catch { await desktop.DisposeAsync(); throw; }
        }

        public async Task RestartAsync()
        {
            await _router.DisposeAsync();
            _router = OpenRouter();
        }

        public Task<JsonElement> CallAsync(string method, Guid thread, Guid? profile = null) =>
            _router.RequestAsync(method, JsonSerializer.SerializeToElement(new { threadId = thread, includeTurns = true }),
                profileId: profile, cancellationToken: Token);

        public Task<CodexThreadBinding> ReplaceAsync(Guid thread) =>
            _router.ReplaceIdleThreadConnectionAsync(thread, Target, _router.ReadAdmission().Revision, Token);

        public async Task SetSourceEnabledAsync(bool enabled)
        {
            await _router.UpdateAdmissionAsync(_router.ReadAdmission().Revision, Registrations(enabled), cancellationToken: Token);
            _sourceEnabled = enabled;
        }

        public async Task<CodexRetiredProfile> DisableSourceAndWaitAsync()
        {
            await SetSourceEnabledAsync(false);
            await WaitUntilAsync(() => Bindings.ReadIdleRetirement(Source) is not null);
            return Bindings.ReadIdleRetirement(Source)!;
        }

        public async Task WaitUntilAsync(Func<bool> condition)
        {
            while (!condition()) await Task.Delay(15, Token);
        }

        public async Task<CodexThreadReplacementIntent> PersistInterruptedReplacementAsync(Guid thread, bool armed, bool committed)
        {
            if (armed) await _router.RequestAsync("model/list", JsonSerializer.SerializeToElement(new { }),
                profileId: Target, cancellationToken: Token);
            using var writer = Bindings.AcquireThreadWriter(thread, Source);
            var source = _sourceProfile.InitialRevision;
            var target = _targetProfile.InitialRevision;
            var intent = Bindings.BeginNativeReplacement(thread, Bindings.Resolve(thread, source), source, target,
                Current(Source).Identity, writer);
            if (armed) intent = Bindings.ArmReplacementTarget(intent, Current(Target).Identity, writer);
            if (committed) Bindings.CommitNativeReplacement(intent, writer);
            // Exit without clearing the intent to reconstruct the next host's durable input at this boundary.
            return intent;
        }

        public async Task<Guid> StartThreadAsync(Guid? profile = null)
        {
            var result = await _router.RequestAsync("thread/start", JsonSerializer.SerializeToElement(new { }),
                profileId: profile, cancellationToken: Token);
            return result.GetProperty("thread").GetProperty("id").GetGuid();
        }

        public string[] Methods(Guid profile) => _processes.TryGetValue(profile, out var processes)
            ? processes.SelectMany(process => process.Methods).ToArray()
            : [];
        public bool HasStarted(Guid profile) => _processes.ContainsKey(profile);
        public bool IsArchived(Guid thread) => _threads[thread].Archived;
        public void AddStoredResourceLink(Guid thread) => _threads[thread] = _threads[thread] with { HasStoredResourceLink = true };
        public string Rollout(Guid thread) => _threads[thread].Path;
        public NativeMigrationProcess Current(Guid profile) => _processes[profile][^1];

        public void SeedPortableCheckpoint(Guid thread, bool opaque = false, bool withResponseId = false)
        {
            const string summary = "fixture local summary";
            object item = withResponseId ? LocalSummary(summary) : new { type = "reasoning", encrypted_content = opaque ? "xx" : null };
            var checkpoint = JsonSerializer.Serialize(new
            {
                ordinal = 1,
                type = "compacted",
                timestamp = "2026-12-02T02:16:54Z",
                // A two-character value serializes to the same four bytes as null. Keep the inherited byte boundary intact.
                payload = new { message = summary, replacement_history = new[] { item }, compaction_response_id = withResponseId ? "fixture-compaction-response" : null }
            });
            File.WriteAllText(Rollout(thread), NativeRolloutLine("session_meta", new { id = thread }, ordinal: 0) + checkpoint + "\n");
        }

        public Guid CreateSpawnedThread(Guid parent)
        {
            var id = Guid.NewGuid();
            var path = Path.Combine(_sessions, id.ToString("D") + ".jsonl");
            File.WriteAllText(path, NativeRolloutLine("session_meta", new { id }));
            _threads[id] = new(id, path, _project, _threads[parent].ModelProvider, Parent: parent);
            return id;
        }

        private NativeMigrationProcess CreateProcess(Guid profile)
        {
            var model = profile == Source ? "source-model" : "target-model";
            var files = profile == Source ? _sourceProfile.Files : _targetProfile.Files;
            var provider = profile != Guid.Empty && files?.CatalogPath is not null ? ApiProviderId(profile) : "openai";
            var process = new NativeMigrationProcess(model, provider, _project, _sessions, _threads, Writers,
                () => profile == Source && RejectSourceUnsubscribe,
                () => profile == Target && RejectTargetResume, () => profile == Target && ChangeTargetHistory,
                path => profile == Target && RewriteTargetRolloutPath is { } rewrite ? rewrite(path) : path,
                () => profile == Target ? TargetCreationTimeOffset : 0,
                profile == Guid.Empty, () => profile == Guid.Empty ? ReaderFault : ColdHistoryFault.None,
                () => profile == Target ? ForkError : null, () => profile == Target && LoseForkReply,
                () => profile == Target ? TargetModalities : ["text"], () => OmitThreadLineageFromList)
                { ProtocolVersion = _protocolVersion };
            if (!_processes.TryGetValue(profile, out var processes))
                _processes.Add(profile, processes = []);
            processes.Add(process);
            return process;
        }

        private static string ApiProviderId(Guid profile) => "fixture_" + profile.ToString("N");

        private CodexMultiplexerProfile PrepareProfile(CodexProfileRevisionStore store, Guid profile, string model, bool api)
        {
            var files = new CodexProfileFiles(Path.Combine(_directory.Path, "profiles"), profile, api);
            files.EnsureConfiguration();
            File.WriteAllText(files.ConfigurationPath, "model_reasoning_effort = \"medium\"\nmodel_context_window = 10000\n" +
                (api ? "model_catalog_json = \"models.json\"\n" : string.Empty));
            var launch = new CodexIsolatedConfig(model);
            if (files.CatalogPath is { } canonical)
            {
                var folder = Directory.CreateDirectory(Path.Combine(_directory.Path, "catalogs", profile.ToString("D"), "fixture"));
                var catalog = Path.Combine(folder.FullName, "models.json");
                const CodexModelCatalogFormat format = CodexModelCatalogFormat.OpenReasoningModelInfo;
                var entry = CodexModelCatalog.BuildEntry(new(model, "Fixture", ["medium"], "medium"), format);
                var serialized = CodexModelCatalog.Serialize([entry], format);
                File.WriteAllText(canonical, serialized);
                File.WriteAllText(catalog, serialized);
                var route = new CodexIsolatedProviderRoute(ApiProviderId(profile), "Fixture", "http://127.0.0.1:1234/v1", "responses", string.Empty)
                {
                    CredentialCommand = new(Path.Combine(_directory.Path, "broker"), ["--fixture"]),
                };
                launch = new(model, route, CatalogPath: catalog);
            }
            var revision = store.Prepare(files, launch, Guid.NewGuid(),
                CodexProfileRevisionStore.Hash("credential"u8), CodexProfileRevisionStore.Hash("route"u8),
                CodexProfileRevisionStore.Hash("runtime"u8));
            return new(revision, () => revision) { Files = files };
        }

        public async ValueTask DisposeAsync()
        {
            await _router.DisposeAsync();
            _stop.Dispose();
            if (Workspace.UsesMainHistory)
            {
                Directory.Delete(Workspace.SessionsDirectory);
                Directory.Delete(Workspace.ArchivedSessionsDirectory);
                Directory.Delete(Workspace.NativeWriterLocksDirectory);
            }
            _directory.Dispose();
        }
    }

    public enum ColdHistoryFault { None, QueuedInput, ActiveGoal, IncompleteTurn, WrongProvider }

    private sealed class NativeMigrationProcess(string model, string provider, string project, string sessions,
        ConcurrentDictionary<Guid, NativeThread> threads, ConcurrentDictionary<Guid, int> writers,
        Func<bool> rejectUnsubscribe, Func<bool> rejectResume, Func<bool> changeHistory, Func<string, string> rolloutPath,
        Func<long> creationTimeOffset, bool neutral, Func<ColdHistoryFault> coldFault, Func<int?> forkError, Func<bool> loseForkReply,
        Func<string[]?> inputModalities, Func<bool> omitThreadLineageFromList)
        : ICodexMultiplexerProcess
    {
        private static int _nextProcessId = 50000;
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<WebSocket, Task> _servers = [];
        private int _disposed;

        public int ProcessId { get; } = Interlocked.Increment(ref _nextProcessId);
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public string ExecutablePath { get; } = Environment.ProcessPath!;
        public CodexThreadWriterIdentity Identity => new(ProcessId, StartedAt, ExecutablePath);
        public bool HasExited => Volatile.Read(ref _disposed) != 0;
        public ConcurrentQueue<string> Methods { get; } = new();
        public string ProtocolVersion { get; init; } = NativeVersion;
        public Guid? AssignedThread { get; private set; }
        public ConcurrentQueue<JsonElement> Selections { get; } = new();
        public long? NextUsage { get; set; }
        public bool BlockResume { get; set; }
        public bool EmitStagedSettings { get; set; }
        public bool InconsistentResumeSettings { get; set; }
        public TaskCompletionSource WaitingForResume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishResume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<WebSocket> ConnectAsync(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(HasExited, this);
            var pair = await SocketPairAsync(cancellationToken);
            var run = RunAsync(pair.Server);
            _servers.TryAdd(pair.Server, run);
            _ = run.ContinueWith(completed => _servers.TryRemove(pair.Server, out _), TaskScheduler.Default);
            return pair.Client;
        }

        private async Task RunAsync(WebSocket socket)
        {
            try
            {
                while (await ReadFrameAsync(socket, _stop.Token) is { } frame)
                {
                    var method = ReadString(frame, "method");
                    if (method is null) continue;
                    Methods.Enqueue(method);
                    var id = Property(frame, "id");
                    if (id.ValueKind == JsonValueKind.Undefined) continue;
                    var parameters = Property(frame, "params");
                    var thread = ReadThreadId(parameters) ?? Guid.Empty;
                    if (method == "thread/metadata/update")
                    {
                        AssignedThread = thread;
                        await SendFrameAsync(socket, new { method = "thread/project/updated", @params = parameters }, _stop.Token);
                    }
                    if (method == "thread/unsubscribe" && rejectUnsubscribe())
                    {
                        await SendFrameAsync(socket, new { id, error = new { code = -32600, message = "unsubscribe rejected" } }, _stop.Token);
                        continue;
                    }
                    if (method == "thread/resume" && rejectResume())
                    {
                        await SendFrameAsync(socket, new { id, error = new { code = -32600, message = "resume rejected" } }, _stop.Token);
                        continue;
                    }
                    if (method == "thread/fork" && forkError() is { } code)
                    {
                        await SendFrameAsync(socket, new { id, error = new { code, message = "fork rejected" } }, _stop.Token);
                        continue;
                    }
                    if (method == "thread/resume")
                    {
                        if (writers.GetOrAdd(thread, ProcessId) != ProcessId)
                        {
                            await SendFrameAsync(socket, new { id, error = new { code = -32600, message = "active writer" } }, _stop.Token);
                            continue;
                        }
                        if (BlockResume)
                        {
                            WaitingForResume.TrySetResult();
                            await FinishResume.Task.WaitAsync(_stop.Token);
                        }
                        if (EmitStagedSettings)
                            await SendFrameAsync(socket, new
                            {
                                method = ThreadSettingsUpdated,
                                @params = new { threadId = thread, threadSettings = new { model = "uncommitted-model" } },
                            }, _stop.Token);
                    }
                    if (method is "thread/settings/update" or "turn/start") Selections.Enqueue(parameters);

                    object result = method switch
                    {
                        "initialize" => new { userAgent = "fixture/" + ProtocolVersion },
                        "thread/metadata/update" => ReadThread(thread),
                        "model/list" => new
                        {
                            data = new object[]
                            {
                                new { id = model, model, inputModalities = inputModalities() },
                                new { id = "other-model", model = "other-model", inputModalities = new[] { "text", "image", "audio" } }
                            }
                        },
                        "thread/start" => StartThread(),
                        "thread/read" => ReadThread(thread),
                        "thread/fork" => ForkThread(thread, parameters),
                        "thread/list" => ListThreads(parameters),
                        "thread/archive" => ArchiveThread(thread, true),
                        "thread/unarchive" => ArchiveThread(thread, false),
                        "thread/attachment/list" => new
                        {
                            data = threads.TryGetValue(thread, out var chat) && chat.HasStoredResourceLink
                                ? [new { attachmentType = "pull_request", identityKey = "fixture", payload = new { url = "https://example.test/private/pull/1" } }]
                                : Array.Empty<object>(),
                            nextCursor = (string?)null
                        },
                        "thread/resume" => ResumeThread(thread),
                        "thread/unsubscribe" => new { status = "unsubscribed" },
                        "thread/loaded/list" => new
                        {
                            data = writers.Where(entry => entry.Value == ProcessId)
                            .Select(entry => entry.Key.ToString("D")).ToArray(),
                            nextCursor = (string?)null
                        },
                        "thread/queue/list" => new { data = coldFault() == ColdHistoryFault.QueuedInput ? [new { id = "queued" }] : Array.Empty<object>(), nextCursor = (string?)null },
                        "thread/goal/get" => new
                        {
                            goal = new
                            {
                                threadId = thread,
                                objective = "Fixture Goal",
                                status = coldFault() == ColdHistoryFault.ActiveGoal ? "active" : "paused",
                                tokensUsed = 205,
                                tokenBudget = 5000,
                                timeUsedSeconds = 7,
                                createdAt = 1796169728L,
                            }
                        },
                        "turn/start" => new { turn = new { id = "next-turn", status = "inProgress" } },
                        _ => new { },
                    };
                    if (method == "thread/fork" && loseForkReply()) return;
                    await SendFrameAsync(socket, new { id, result }, _stop.Token);
                    if (method == "turn/start" && NextUsage is { } usage)
                    {
                        NextUsage = null;
                        var counts = new
                        {
                            inputTokens = usage,
                            outputTokens = 2,
                            cachedInputTokens = 1,
                            reasoningOutputTokens = 1,
                            totalTokens = usage + 2,
                        };
                        await SendFrameAsync(socket, new
                        {
                            method = "thread/tokenUsage/updated",
                            @params = new { threadId = thread, turnId = "next-turn", tokenUsage = new { total = counts, last = counts } },
                        }, _stop.Token);
                        await SendFrameAsync(socket, new
                        {
                            method = "turn/completed",
                            @params = new { threadId = thread, turn = new { id = "next-turn", status = "completed" } },
                        }, _stop.Token);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or WebSocketException) { }
            finally { socket.Dispose(); }
        }

        private object StartThread()
        {
            var id = Guid.NewGuid();
            var path = Path.Combine(sessions, id.ToString("D") + ".jsonl");
            File.WriteAllText(path, NativeRolloutLine("session_meta", new { id }));
            var thread = new NativeThread(id, path, project, provider);
            threads[id] = thread;
            writers[id] = ProcessId;
            return ReadThread(id);
        }

        private object ReadThread(Guid id) => new { thread = ThreadBody(id) };

        private object ForkThread(Guid source, JsonElement parameters)
        {
            Assert.True(parameters.GetProperty("deferGoalContinuation").GetBoolean());
            Assert.Equal(provider, ReadString(parameters, "modelProvider"));
            Assert.Equal(model, ReadString(parameters, "model"));
            var id = Guid.NewGuid();
            var original = threads[source];
            var path = Path.Combine(sessions, id.ToString("D") + ".jsonl");
            var sourceLines = File.ReadAllLines(original.Path);
            using var last = JsonDocument.Parse(sourceLines[^1]);
            if (Property(last.RootElement, "ordinal") is { ValueKind: JsonValueKind.Number } ordinal)
            {
                var end = ordinal.GetInt64() + 1;
                File.WriteAllText(path, NativeRolloutLine("session_meta", new
                {
                    id,
                    forked_from_id = source,
                    history_base = new { thread_id = source, end_ordinal_exclusive = end, end_byte_offset = new FileInfo(original.Path).Length }
                }, ordinal: end));
            }
            else
                File.WriteAllText(path, NativeRolloutLine("session_meta", new { id, forked_from_id = source }) +
                    string.Concat(sourceLines.Skip(1).Select(line => line + "\n")));
            threads[id] = new(id, path, original.Cwd, provider, ForkedFrom: source,
                ThreadSource: ReadString(parameters, "threadSource"), CreatedAt: original.CreatedAt + 60);
            writers[id] = ProcessId;
            return ResumeThread(id);
        }

        private object ListThreads(JsonElement parameters)
        {
            var archived = Property(parameters, "archived").ValueKind == JsonValueKind.True;
            var parent = ReadGuid(parameters, "ancestorThreadId");
            var attached = ReadGuid(parameters, "attachedToThreadId");
            var included = Property(parameters, "includedThreadIds");
            var providers = Property(parameters, "modelProviders");
            var data = threads.Values.Where(thread => thread.Archived == archived &&
                (parent is null || thread.Parent == parent) && attached is null &&
                (included.ValueKind != JsonValueKind.Array || included.EnumerateArray().Any(id => id.GetGuid() == thread.Id)) &&
                (providers.ValueKind != JsonValueKind.Array || providers.GetArrayLength() == 0 ||
                    providers.EnumerateArray().Any(value => value.ValueEquals(thread.ModelProvider))))
                .Select(thread => ThreadBody(thread.Id)).ToArray();
            if (omitThreadLineageFromList())
                data = data.Select(row =>
                {
                    var projection = JsonSerializer.SerializeToNode(row)!.AsObject();
                    projection.Remove("forkedFromId");
                    projection.Remove("threadSource");
                    return (object)projection;
                }).ToArray();
            return new { data, nextCursor = (string?)null };
        }

        private object ArchiveThread(Guid id, bool archived)
        {
            var thread = threads[id];
            if (thread.Archived == archived) return new { };
            var archiveDirectory = Path.Combine(Path.GetDirectoryName(sessions)!, "archived_sessions");
            Directory.CreateDirectory(archiveDirectory);
            var path = Path.Combine(archived ? archiveDirectory : sessions, Path.GetFileName(thread.Path));
            File.Move(thread.Path, path);
            threads[id] = thread with { Path = path, Archived = archived };
            if (archived) writers.TryRemove(id, out _);
            return new { };
        }

        private object ResumeThread(Guid id) => new
        {
            thread = ThreadBody(id),
            model,
            modelProvider = provider,
            reasoningEffort = "medium",
            cwd = project,
            approvalPolicy = "on-request",
            approvalsReviewer = "user",
            sandbox = new { type = "readOnly" },
            collaborationMode = new
            {
                mode = "default",
                settings = new { model = InconsistentResumeSettings ? "wrong-model" : model, reasoning_effort = "medium" },
            },
        };

        private object ThreadBody(Guid id)
        {
            var stored = threads[id];
            return new
            {
                id,
                forkedFromId = stored.ForkedFrom,
                threadSource = stored.ThreadSource,
                status = new { type = neutral ? "notLoaded" : "idle" },
                path = rolloutPath(stored.Path),
                cwd = stored.Cwd,
                createdAt = stored.CreatedAt + creationTimeOffset(),
                modelProvider = coldFault() == ColdHistoryFault.WrongProvider ? "other" : stored.ModelProvider,
                name = "migration-fixture",
                title = changeHistory() ? "incorrect-title" : "migration-fixture",
                turns = new[] { new { id = "completed-turn", status = coldFault() == ColdHistoryFault.IncompleteTurn ? "inProgress" : "completed" } },
            };
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            await _stop.CancelAsync();
            foreach (var socket in _servers.Keys) socket.Abort();
            if (_servers.Count != 0) await Task.WhenAll(_servers.Values);
            foreach (var socket in _servers.Keys) socket.Dispose();
            _servers.Clear();
            foreach (var writer in writers.Where(entry => entry.Value == ProcessId)) writers.TryRemove(writer);
            _stop.Dispose();
        }
    }

    private sealed record NativeThread(Guid Id, string Path, string Cwd, string ModelProvider, Guid? ForkedFrom = null,
        bool Archived = false, Guid? Parent = null, string? ThreadSource = null, bool HasStoredResourceLink = false,
        long CreatedAt = 1796169728L);

    private sealed class MigrationDesktop(WebSocket socket, Task host, CancellationToken token) : IAsyncDisposable
    {
        public Task SendAsync(object frame) => SendFrameAsync(socket, frame, token);

        public async Task<JsonElement> ReceiveAsync() =>
            await ReadFrameAsync(socket, token) ?? throw new EndOfStreamException();

        public async ValueTask DisposeAsync()
        {
            socket.Abort();
            socket.Dispose();
            await host;
        }
    }

    private static string NativeRolloutLine(string type, object payload, long? ordinal = null) =>
        JsonSerializer.Serialize(new { timestamp = "2026-12-02T02:16:54Z", type, payload, ordinal }) + "\n";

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

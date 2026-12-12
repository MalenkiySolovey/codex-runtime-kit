using System.Text.Json;
using System.Text.Json.Nodes;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Lifecycle;
using Codex.RuntimeKit.Lifecycle;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

/// <summary>Exact completed history boundary and two verified revisions requiring host authorization.</summary>
public sealed record CodexThreadMigrationProposal(Guid ThreadId, Guid SourceProfileId, Guid TargetProfileId,
    string SourceRevisionId, string TargetRevisionId, string LastTurnId, string Model)
{
    public bool PreservesNativeThread { get; init; }
    public string? TargetModel { get; init; }
    public string? TargetEffort { get; init; }
    public int SourceBindingGeneration { get; init; }
    internal string? PortableContextDigest { get; init; }
}

public sealed partial class CodexAppServerMultiplexer
{
    // The main store can contain native chats created before connection ownership was recorded.
    // This identity has no registration or worker. It can only be the source of a verified native continuation.
    private static readonly Guid UnboundMainThreadOwner = new("9fa96fa1-7325-43bd-9ccf-f4f45fd57bd4");
    private readonly SemaphoreSlim _logicalViewGate = new(1, 1);

    public Task<CodexThreadBinding> ReplaceIdleThreadConnectionAsync(Guid threadId, Guid targetProfileId, long admissionRevision,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_selection)
        {
            VerifyMembershipRevision(admissionRevision);
            RequireEnabled(targetProfileId);
        }
        var binding = FindThreadOwner(threadId);
        if (binding is null && !_workspace.UsesMainHistory)
            throw new CodexMultiplexerException("The selected chat has no verified owner.");
        if (binding is not null && binding.ProfileId == targetProfileId) return Task.FromResult(binding);
        if (GetExecution(threadId) is not null)
            throw new CodexMultiplexerException("Stop this chat and wait for its current work to finish.");
        return ReplaceIdleThreadConnectionCoreAsync(threadId, targetProfileId, admissionRevision, cancellationToken);
    }

    private async Task<CodexThreadBinding> ReplaceIdleThreadConnectionCoreAsync(Guid threadId, Guid targetProfileId,
        long admissionRevision, CancellationToken cancellationToken)
    {
        return await ExecuteReplacementAsync(threadId, targetProfileId, async (boundary, token) =>
        {
            lock (_selection) VerifyMembershipRevision(admissionRevision);
            return await CompleteReplacementAsync(boundary, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CodexThreadMigrationProposal> ProposeMigrationAsync(Guid threadId, Guid targetProfileId,
        CancellationToken cancellationToken = default)
    {
        using var admission = EnterShutdownAdmission();
        var owner = FindThreadOwner(threadId);
        if (owner is null || owner.ProfileId == UnboundMainThreadOwner)
            throw new CodexMultiplexerException("The selected chat has no verified owner.");
        return await WithMigrationBoundaryAsync(threadId, targetProfileId,
            (boundary, _) => Task.FromResult(boundary.Proposal), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Replaces the connection of the same managed chat after authorization for the exact proposal.</summary>
    public async Task<CodexThreadBinding> MigrateIdleThreadAsync(CodexThreadMigrationProposal proposal,
        Func<CodexThreadMigrationProposal, CancellationToken, Task<bool>> authorizeTransfer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(authorizeTransfer);
        cancellationToken.ThrowIfCancellationRequested();
        if (proposal.SourceBindingGeneration <= 0 || string.IsNullOrWhiteSpace(proposal.TargetModel))
            throw new CodexMultiplexerException("The selected chat has no current proposal. Review the selected connection again.");
        if (!await authorizeTransfer(proposal, cancellationToken).ConfigureAwait(false))
            throw new CodexMultiplexerException("Transfer to the selected connection was declined.");

        return await ExecuteReplacementAsync(proposal.ThreadId, proposal.TargetProfileId, async (boundary, token) =>
        {
            if (boundary.Proposal != proposal)
                throw new CodexMultiplexerException("The thread or connection changed. Review the new migration proposal.");
            return await CompleteReplacementAsync(boundary, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CodexThreadBinding> ExecuteReplacementAsync(Guid threadId, Guid targetProfileId,
        Func<MigrationBoundary, CancellationToken, Task<CodexThreadBinding>> action, CancellationToken token)
    {
        using var admission = EnterShutdownAdmission();
        await _logicalViewGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _logicalListingMayHavePending = true;
            await RecoverLogicalReplacementAsync(threadId, token).ConfigureAwait(false);
            return await WithMigrationBoundaryAsync(threadId, targetProfileId, action, token).ConfigureAwait(false);
        }
        finally { _logicalViewGate.Release(); }
    }

    private Task<CodexThreadBinding> CompleteReplacementAsync(MigrationBoundary boundary, CancellationToken token) =>
        boundary.Proposal.PreservesNativeThread
            ? CompleteNativeThreadReplacementAsync(boundary, token)
            : CompleteLogicalThreadReplacementAsync(boundary, token);

    private async Task<T> WithMigrationBoundaryAsync<T>(Guid threadId, Guid targetProfileId,
        Func<MigrationBoundary, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        threadId = _bindings.CurrentNativeIdOf(threadId);
        var binding = _bindings.Find(threadId);
        if (_workspace.UsesMainHistory && (binding is null || binding.ProfileId == UnboundMainThreadOwner))
            return await WithUnboundMainThreadAsync(threadId, targetProfileId, action, cancellationToken).ConfigureAwait(false);
        var source = GetProfile((binding ?? throw new CodexMultiplexerException("The thread has unknown ownership.")).ProfileId);
        var target = GetProfile(targetProfileId);
        if (source == target) throw new CodexMultiplexerException("Select a different connection for this chat.");
        // Acquiring in profile order prevents opposite-direction migrations from blocking one another.
        var (first, second) = source.Id.CompareTo(target.Id) < 0 ? (source, target) : (target, source);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        await first.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            await second.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                using var boundary = await ReadMigrationBoundaryAsync(threadId, source, target, lifetime.Token)
                    .ConfigureAwait(false);
                return await action(boundary, lifetime.Token).ConfigureAwait(false);
            }
            finally { second.Gate.Release(); }
        }
        finally { first.Gate.Release(); }
    }

    private async Task<MigrationBoundary> ReadMigrationBoundaryAsync(Guid threadId, ProfileEntry source, ProfileEntry target,
        CancellationToken cancellationToken)
    {
        _workspace.ValidateCredentialStorage();
        _bindings.RequireCurrentLogicalWriter(threadId);
        VerifyReplacementResolved(threadId);
        RequireEnabled(target.Id);
        if (source.Worker?.HasThreadWork(threadId) == true)
            throw new CodexMultiplexerException("The source thread has active, queued, pending, or unconfirmed work.");
        CodexRetiredProfile? retired = null;
        if (IsProfileEnabled(source.Id))
            await source.PrepareAsync(cancellationToken).ConfigureAwait(false);
        else
        {
            if (source.Worker is not null || source.WarmProcess is not null)
                throw new CodexMultiplexerException("Wait for the disabled connection's worker to finish and exit.");
            retired = _bindings.ReadIdleRetirement(source.Id);
            if (retired is null || !_hasReplacementWriterExited(retired.Writer))
                throw new CodexMultiplexerException("The disabled connection has no confirmed idle worker exit. Its saved history remains readable.", true);
        }
        await target.PrepareAsync(cancellationToken).ConfigureAwait(false);
        using var liveRevision = retired is null ? await source.Revisions.AcquireExecutionAsync(cancellationToken).ConfigureAwait(false) : null;
        var sourceRevision = liveRevision?.Revision ?? retired!.Revision;
        using var targetRevision = await target.Revisions.AcquireExecutionAsync(cancellationToken).ConfigureAwait(false);
        var sourceConfig = _store.ReadEffectiveConfiguration(sourceRevision);
        var targetConfig = _store.ReadEffectiveConfiguration(targetRevision.Revision);
        var sourceProvider = CodexProfileConfiguration.ReadProvider(sourceConfig);
        var targetProvider = CodexProfileConfiguration.ReadProvider(targetConfig);
        var sameKind = (sourceRevision.CatalogPath is null) == (targetRevision.Revision.CatalogPath is null);
        if (sourceProvider == targetProvider && !sameKind)
            throw new CodexMultiplexerException("These connections have conflicting definitions of the saved provider.");
        var preservesNativeThread = sourceProvider == targetProvider &&
            (sourceRevision.CatalogPath is null || sourceRevision.RouteRevision == targetRevision.Revision.RouteRevision);
        var writer = _bindings.AcquireThreadWriter(threadId, source.Id);
        try
        {
            var sourceBinding = _bindings.Resolve(threadId, sourceRevision);
            Worker? original = null;
            (StoredMigrationThread Stored, PortableMigrationContext Context) verified;
            CodexDesktopThreadScope.ModelSelection selection;
            if (retired is not null)
            {
                verified = await WithWorkspaceReaderAsync((reader, token) => ReadContextAsync(reader, requireCold: true, token),
                    cancellationToken).ConfigureAwait(false);
                selection = retired.Selections.GetValueOrDefault(threadId);
            }
            else
            {
                original = await GetWorkerAsync(source, cancellationToken).ConfigureAwait(false);
                if (preservesNativeThread && (!original.IsSubscribed(threadId) ||
                    original.SnapshotSubscriptions() is not [var only] || only != threadId))
                    throw new CodexMultiplexerException("Same-thread replacement requires the source worker to own only this chat.");
                using var control = await CodexVerifiedNativeWorker.OpenControlAsync(original.Native, cancellationToken).ConfigureAwait(false);
                verified = await ReadContextAsync(control, requireCold: false, cancellationToken).ConfigureAwait(false);
                selection = original.Scope.GetSelection(threadId);
            }

            var stored = verified.Stored;
            var from = CodexProfileConfiguration.ReadModelSettings(sourceConfig);
            var to = CodexProfileConfiguration.ReadModelSettings(targetConfig);
            var model = selection.Model ?? from.Model;
            if (model is null || to.Model is not { Length: > 0 } targetModel ||
                (!preservesNativeThread && model != targetModel && (from.ContextWindow is null || to.ContextWindow is null)) ||
                (from.ContextWindow is { } sourceWindow && to.ContextWindow is { } targetWindow && sourceWindow > targetWindow))
                throw new CodexMultiplexerException("The replacement requires a verified target model and sufficient context on the target connection.");
            var proposed = new CodexThreadMigrationProposal(threadId, source.Id, target.Id, sourceRevision.RevisionId,
                targetRevision.Revision.RevisionId, stored.LastTurnId, model)
            {
                PreservesNativeThread = preservesNativeThread,
                TargetModel = targetModel,
                TargetEffort = to.ReasoningEffort,
                SourceBindingGeneration = sourceBinding.Generation,
                PortableContextDigest = verified.Context.Digest,
            };
            var destination = await GetWorkerAsync(target, cancellationToken).ConfigureAwait(false);
            await RequireTargetMediaSupportAsync(destination, targetModel, verified.Context.Media, cancellationToken).ConfigureAwait(false);
            return new(proposed, source, target, original, destination, stored.Cwd, writer, sourceBinding, sourceRevision,
                original?.WriterIdentity ?? retired!.Writer, selection, stored.Thread, stored.Goal);
        }
        catch
        {
            writer.Dispose();
            throw;
        }

        async Task<(StoredMigrationThread, PortableMigrationContext)> ReadContextAsync(ICodexAppServerRequests reader, bool requireCold, CancellationToken token)
        {
            var history = await ReadStoredMigrationThreadAsync(reader, threadId, sourceProvider, token, requireCold).ConfigureAwait(false);
            await RequireNoUnverifiedMigrationAttachmentsAsync(reader, threadId, token).ConfigureAwait(false);
            var context = await ReadPortableMigrationContextAsync(reader, history.RolloutPath, threadId, token).ConfigureAwait(false);
            return (history, context);
        }
    }

    private async Task<T> WithUnboundMainThreadAsync<T>(Guid threadId, Guid targetProfileId,
        Func<MigrationBoundary, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        _workspace.ValidateCredentialStorage();
        _bindings.RequireCurrentLogicalWriter(threadId);
        VerifyReplacementResolved(threadId);
        var target = GetProfile(targetProfileId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        var token = lifetime.Token;
        await target.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            RequireEnabled(target.Id);
            await target.PrepareAsync(token).ConfigureAwait(false);
            using var targetRevision = await target.Revisions.AcquireExecutionAsync(token).ConfigureAwait(false);
            var worker = await GetWorkerAsync(target, token).ConfigureAwait(false);
            var settings = CodexProfileConfiguration.ReadModelSettings(_store.ReadEffectiveConfiguration(targetRevision.Revision));
            var (model, effort) = (settings.Model, settings.ReasoningEffort);
            if (string.IsNullOrWhiteSpace(model))
            {
                using var control = await CodexVerifiedNativeWorker.OpenControlAsync(worker.Native, token).ConfigureAwait(false);
                var catalog = await control.RequestAsync("model/list", new { limit = 100 }, cancellationToken: token).ConfigureAwait(false);
                var data = Property(catalog, "data");
                var defaults = data.ValueKind == JsonValueKind.Array
                    ? data.EnumerateArray().Where(item => Property(item, "isDefault").ValueKind == JsonValueKind.True).ToArray() : [];
                if (defaults is [var choice])
                {
                    model = ReadString(choice, "model");
                    effort ??= ReadString(choice, "defaultReasoningEffort");
                }
            }

            if (string.IsNullOrWhiteSpace(model))
                throw new CodexMultiplexerException("The selected connection has no verified default model.");

            // Read only from the verified native store. The old chat never obtains credentials
            // or executes on behalf of the selected connection before the native fork is verified.
            var (stored, context) = await WithWorkspaceReaderAsync(async (reader, ct) =>
            {
                var history = await ReadStoredMigrationThreadAsync(reader, threadId, null, ct, requireCold: true).ConfigureAwait(false);
                await RequireNoUnverifiedMigrationAttachmentsAsync(reader, threadId, ct).ConfigureAwait(false);
                var portable = await ReadPortableMigrationContextAsync(reader, history.RolloutPath, threadId, ct).ConfigureAwait(false);
                return (history, portable);
            }, token).ConfigureAwait(false);
            await RequireTargetMediaSupportAsync(worker, model, context.Media, token).ConfigureAwait(false);
            var source = _bindings.BindNativeThread(threadId, UnboundMainThreadOwner);
            var proposal = new CodexThreadMigrationProposal(threadId, UnboundMainThreadOwner, target.Id,
                string.Empty, targetRevision.Revision.RevisionId, stored.LastTurnId, model)
            {
                TargetModel = model,
                TargetEffort = effort,
                SourceBindingGeneration = source.Generation,
                PortableContextDigest = context.Digest,
            };
            using var boundary = new MigrationBoundary(proposal, null, target, null, worker, stored.Cwd,
                _bindings.AcquireThreadWriter(threadId, UnboundMainThreadOwner), source, null, null, default, stored.Thread, stored.Goal);
            _bindings.RequireCurrentLogicalWriter(threadId);
            return await action(boundary, token).ConfigureAwait(false);
        }
        finally { target.Gate.Release(); }
    }

    private async Task<StoredMigrationThread> ReadStoredMigrationThreadAsync(ICodexAppServerRequests control, Guid threadId,
        string? expectedProvider, CancellationToken token, bool requireCold = false)
    {
        var response = await control.RequestAsync("thread/read", new { threadId, includeTurns = true },
            cancellationToken: token).ConfigureAwait(false);
        var thread = Property(response, "thread");
        var status = ReadString(Property(thread, "status"), "type");
        if (ReadGuid(thread, "id") != threadId || status is not ("idle" or "notLoaded") ||
            (requireCold && status != "notLoaded") || ReadString(thread, "modelProvider") is not { Length: > 0 } provider ||
            (expectedProvider is not null && provider != expectedProvider) ||
            ReadString(thread, "path") is not { } nativePath ||
            ReadString(thread, "cwd") is not { } cwd || !IsMigrationDirectory(cwd))
            throw new CodexMultiplexerException("The source thread has no verified idle, durable boundary in this project.");

        var turns = Property(thread, "turns");
        var last = turns.ValueKind == JsonValueKind.Array ? turns.EnumerateArray().LastOrDefault() : default;
        if (!IsTerminal(last) || ReadString(last, "id") is not { } lastTurn ||
            turns.EnumerateArray().Any(turn => !IsTerminal(turn)))
            throw new CodexMultiplexerException("The source thread has no confirmed completed turn boundary.");

        var queue = await control.RequestAsync("thread/queue/list", new { threadId, limit = 1 }, cancellationToken: token)
            .ConfigureAwait(false);
        var goal = await ReadGoalSnapshotAsync(control, threadId, token, allowFeatureDisabled: !requireCold)
            .ConfigureAwait(false);
        if (Property(queue, "data") is not { ValueKind: JsonValueKind.Array } queued || queued.GetArrayLength() != 0 ||
            Property(queue, "nextCursor").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            !IsStoredGoalIdle(goal, threadId, allowStoredGoals: true))
            throw new CodexMultiplexerException("The source has queued input or a goal requiring its original connection.");
        return new(cwd, lastTurn, nativePath, thread, goal);
    }

    private bool IsMigrationDirectory(string directory)
    {
        if (!_workspace.UsesMainHistory)
            return CodexProfileRevisionStore.PathEquals(Path.GetFullPath(directory), _project);
        CodexProfileFiles.ValidateLocalPath(directory);
        return Directory.Exists(directory);
    }

    private async Task<CodexThreadBinding> CompleteNativeThreadReplacementAsync(MigrationBoundary boundary,
        CancellationToken cancellationToken)
    {
        var proposal = boundary.Proposal;
        if (!proposal.PreservesNativeThread || proposal.TargetModel is not { Length: > 0 } targetModel)
            throw new CodexMultiplexerException("The selected connection pair has no verified same-thread replacement path.");
        var thread = proposal.ThreadId;
        var original = boundary.Source;
        var sourceEntry = boundary.SourceEntry ?? throw new InvalidOperationException("Native replacement requires an authorized source.");
        var sourceRevision = boundary.SourceRevision ?? throw new InvalidOperationException("Native replacement requires a source revision.");
        var sourceWriter = boundary.SourceWriter ?? throw new InvalidOperationException("Native replacement requires a source writer.");
        if ((original is not null && (original.SnapshotSubscriptions() is not [var only] || only != thread ||
                !original.CanRetire || original.HasThreadWork(thread))) ||
            boundary.Target.IsSubscribed(thread) || boundary.Target.HasThreadWork(thread))
            throw new CodexMultiplexerException("Both connections must be idle and the source worker may own only this chat.");

        if (original is not null && ((await ReadMigrationLoadedPageAsync(original, cancellationToken).ConfigureAwait(false))
            is not [var loaded] || loaded != thread))
            throw new CodexMultiplexerException("The source App Server has other loaded work or its writer could not be verified.");

        var detach = new Worker.MigrationAdmission(thread, subscribe: false);
        var attach = new Worker.MigrationAdmission(thread, subscribe: true);
        var detached = new JsonObject { ["threadId"] = thread.ToString("D") };
        var intent = _bindings.BeginNativeReplacement(thread, boundary.SourceBinding, sourceRevision,
            boundary.Target.Revision, sourceWriter, boundary.WriterLease, sourceAlreadyReleased: original is null);
        var phase = "source detachment";
        CodexThreadBinding published;
        try
        {
            if (original is not null)
            {
                await original.SendMigrationControlAsync(detach, detached, cancellationToken).ConfigureAwait(false);
                phase = "source process exit";
                await RetireReplacementWorkerAsync(sourceEntry, original, thread, cancellationToken).ConfigureAwait(false);
            }

            phase = "target resume";
            var resume = new JsonObject
            {
                ["threadId"] = thread.ToString("D"),
                ["cwd"] = boundary.Cwd,
                ["modelProvider"] = boundary.Target.ProviderId,
                ["model"] = targetModel,
                ["excludeTurns"] = false,
            };
            if (proposal.TargetEffort is { Length: > 0 } effort)
                resume["config"] = new JsonObject { ["model_reasoning_effort"] = effort };

            intent = _bindings.ArmReplacementTarget(intent, boundary.Target.WriterIdentity, boundary.WriterLease);
            var resumed = await boundary.Target.SendMigrationControlAsync(attach, resume, cancellationToken).ConfigureAwait(false);
            if (ReadString(resumed, "model") != targetModel || ReadString(resumed, "modelProvider") != boundary.Target.ProviderId ||
                (proposal.TargetEffort is { } selectedEffort && ReadString(resumed, "reasoningEffort") != selectedEffort))
                throw new CodexMultiplexerException("The target App Server did not confirm its selected model and provider.");
            phase = "target composer verification";
            var composerSettings = ReplacementSettings(thread, resumed);
            var targetSelection = new CodexDesktopThreadScope.ModelSelection(targetModel, ReadString(resumed, "reasoningEffort"));

            phase = "target history verification";
            using var control = await CodexVerifiedNativeWorker.OpenControlAsync(boundary.Target.Native, cancellationToken)
                .ConfigureAwait(false);
            var read = await control.RequestAsync("thread/read", new { threadId = thread, includeTurns = true },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var targetThread = Property(read, "thread");
            if (FindNativeThreadMismatch(boundary.SourceThread, targetThread, boundary.Cwd, boundary.Target.ProviderId) is { } mismatch)
                throw new CodexMultiplexerException($"The target App Server did not confirm the same durable thread ({mismatch}).");
            await RequireNoUnverifiedMigrationAttachmentsAsync(control, thread, cancellationToken).ConfigureAwait(false);

            phase = "target Goal verification";
            var targetGoal = await ReadGoalSnapshotAsync(control, thread, cancellationToken, allowFeatureDisabled: original is not null)
                .ConfigureAwait(false);
            if (!MatchesGoal(boundary.SourceGoal, targetGoal))
                throw new CodexMultiplexerException("The target App Server did not preserve the thread Goal state.");

            cancellationToken.ThrowIfCancellationRequested();
            phase = "owner publication";
            published = boundary.Target.PublishReplacement(thread, targetSelection, composerSettings,
                () => _bindings.CommitNativeReplacement(intent, boundary.WriterLease));
        }
        catch (Exception failure) when (IsManagedFailure(failure) || failure is OperationCanceledException)
        {
            // A caller cancellation cannot also cancel verification and cleanup of an admitted transfer.
            using var rollback = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            rollback.CancelAfter(TimeSpan.FromSeconds(100));
            try
            {
                // A failure must never restore the source against a binding that was already committed.
                if (_bindings.Find(thread) != intent.Source)
                    throw new InvalidDataException("The original binding could not be confirmed for rollback.");
                if (attach.State != Worker.MigrationRequestState.NotDispatched)
                    await ReleaseReplacementTargetAsync(boundary, attach, detached, rollback.Token).ConfigureAwait(false);

                if (original is not null && detach.State is Worker.MigrationRequestState.Confirmed or Worker.MigrationRequestState.AwaitingResponse)
                {
                    await RetireReplacementWorkerAsync(sourceEntry, original, thread, rollback.Token).ConfigureAwait(false);
                    var restored = await GetWorkerAsync(sourceEntry, rollback.Token).ConfigureAwait(false);
                    restored.Scope.RecordSelection(thread, boundary.SourceSelection);
                    intent = _bindings.ArmReplacementRollback(intent, restored.WriterIdentity, boundary.WriterLease);
                    await EnsureSubscribedAsync(restored, thread, rollback.Token, restoringReplacement: true).ConfigureAwait(false);
                }
                _bindings.ClearReplacementIntent(intent, boundary.WriterLease);
            }
            catch (Exception error) when (IsManagedFailure(error) || error is OperationCanceledException)
            {
                throw new CodexMultiplexerException($"The native replacement failed during {phase}. Restoring the source could not be confirmed.", true);
            }

            if (failure is CodexMultiplexerException { OutcomeUncertain: false } or CodexAppServerRpcException or OperationCanceledException)
                throw;
            throw new CodexMultiplexerException($"The native replacement failed during {phase}. The original owner was retained.");
        }

        // Publication is final even if the cleanup fails. The same intent remains recoverable on the next host.
        try { _bindings.ClearReplacementIntent(intent, boundary.WriterLease); }
        catch (Exception error) when (IsManagedFailure(error)) { }
        return published;
    }

    private void VerifyReplacementResolved(Guid thread)
    {
        if (!_bindings.HasPendingReplacement(thread)) return;
        try
        {
            using var writer = _bindings.AcquireReplacementRecoveryWriter(thread);
            if (_bindings.ReadReplacementIntent(thread) is not { } intent) return;
            if (_bindings.Find(thread) is not { } binding || !CodexThreadBindings.MatchesReplacementOwner(intent, binding))
                throw new InvalidDataException("The persisted owner does not match the replacement intent.");

            // The managed lock was released when the host exited. It is not proof that a native writer exited.
            if (!_hasReplacementWriterExited(intent.SourceWriter) ||
                (intent.TargetWriter is { } target && !_hasReplacementWriterExited(target)) ||
                (intent.RestoringSourceWriter is { } restoring && !_hasReplacementWriterExited(restoring)))
                throw new CodexMultiplexerException("A previous replacement has an unconfirmed writer. Read the saved history or retry after recovery.", true);

            _bindings.ClearReplacementIntent(intent, writer);
        }
        catch (Exception error) when (error is not CodexMultiplexerException && IsManagedFailure(error))
        {
            throw new CodexMultiplexerException("The previous replacement could not be verified. The saved history is read-only until recovery.", true);
        }
    }

    private async Task ReleaseReplacementTargetAsync(MigrationBoundary boundary, Worker.MigrationAdmission attach,
        JsonObject detached, CancellationToken token)
    {
        var target = boundary.Target;
        var thread = attach.Thread;
        if (attach.State == Worker.MigrationRequestState.Rejected && target.IsConnected &&
            (await ReadMigrationLoadedPageAsync(target, token).ConfigureAwait(false)) is { } rejected && !rejected.Contains(thread))
            return;

        if (attach.State == Worker.MigrationRequestState.Confirmed && target.IsConnected)
        {
            try
            {
                var undo = new Worker.MigrationAdmission(thread, subscribe: false);
                var result = await target.SendMigrationControlAsync(undo, detached, token).ConfigureAwait(false);
                if (ReadString(result, "status") == "notLoaded") return;
            }
            catch (Exception error) when (!token.IsCancellationRequested && IsManagedFailure(error)) { }
        }

        await RetireReplacementWorkerAsync(boundary.TargetEntry, target, thread, token).ConfigureAwait(false);
    }

    private async Task RetireReplacementWorkerAsync(ProfileEntry entry, Worker worker, Guid thread, CancellationToken token)
    {
        if (entry.Worker != worker)
        {
            if (worker.Native.HasExited) return;
            throw new CodexMultiplexerException("The writer process changed before its exit could be confirmed.", true);
        }
        if (!worker.Native.HasExited && (!worker.CanRetireForReplacement(thread) ||
            (await ReadMigrationLoadedPageAsync(worker, token).ConfigureAwait(false)) is not { } loaded ||
            loaded.Any(id => id != thread) || !worker.CanRetireForReplacement(thread)))
            throw new CodexMultiplexerException("The writer process may own other work and cannot be stopped for replacement.", true);
        await RetireWorkerAsync(entry).ConfigureAwait(false);
        if (!worker.Native.HasExited)
            throw new CodexMultiplexerException("The writer process exit could not be confirmed.", true);
        entry.Revisions.PermitRevalidationAfterOwnedExit();
    }

    private static async Task<Guid[]?> ReadMigrationLoadedPageAsync(Worker worker, CancellationToken token)
    {
        using var control = await CodexVerifiedNativeWorker.OpenControlAsync(worker.Native, token).ConfigureAwait(false);
        var result = await control.RequestAsync("thread/loaded/list", new { limit = 2 }, cancellationToken: token).ConfigureAwait(false);
        if (Property(result, "nextCursor").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            Property(result, "data") is not { ValueKind: JsonValueKind.Array } data || data.GetArrayLength() > 2)
            return null;
        var threads = new HashSet<Guid>();
        foreach (var item in data.EnumerateArray())
            if (item.ValueKind != JsonValueKind.String || !item.TryGetGuid(out var id) || id == Guid.Empty || !threads.Add(id)) return null;
        return threads.ToArray();
    }

    private static async Task<JsonElement> ReadGoalSnapshotAsync(ICodexAppServerRequests control, Guid thread,
        CancellationToken cancellationToken, bool allowFeatureDisabled = true)
    {
        try
        {
            var response = await control.RequestAsync("thread/goal/get", new { threadId = thread },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var goal = Property(response, "goal");
            return goal.ValueKind != JsonValueKind.Undefined ? goal :
                throw new CodexMultiplexerException("The native App Server did not confirm whether this thread has a Goal.");
        }
        catch (CodexAppServerRpcException exception) when (allowFeatureDisabled && exception.Message == "goals feature is disabled")
        {
            return JsonSerializer.SerializeToElement<object?>(null);
        }
    }

    private string? FindNativeThreadMismatch(JsonElement source, JsonElement target, string cwd, string provider)
    {
        if (source.ValueKind != JsonValueKind.Object || target.ValueKind != JsonValueKind.Object) return "thread";
        if (ReadGuid(source, "id") != ReadGuid(target, "id")) return "id";
        if (ReadString(target, "cwd") != cwd) return "cwd";
        if (!MatchesDurableRollout(ReadString(source, "path"), ReadString(target, "path"))) return "path";
        foreach (var name in new[] { "name", "title", "createdAt", "archived", "isArchived" })
        {
            var expected = Property(source, name);
            if (expected.ValueKind != JsonValueKind.Undefined &&
                !JsonElement.DeepEquals(expected, Property(target, name))) return name;
        }

        if (FindTurnsMismatch(source, target) is { } mismatch) return mismatch;
        if (ReadString(target, "modelProvider") != provider) return "modelProvider";
        return ReadString(Property(target, "status"), "type") is "idle" or "notLoaded" ? null : "status";
    }

    private static string? FindTurnsMismatch(JsonElement source, JsonElement target)
    {
        var sourceTurns = Property(source, "turns");
        var targetTurns = Property(target, "turns");
        if (sourceTurns.ValueKind != JsonValueKind.Array || targetTurns.ValueKind != JsonValueKind.Array) return "turns";
        if (sourceTurns.GetArrayLength() != targetTurns.GetArrayLength()) return "turns.length";
        for (var index = 0; index < sourceTurns.GetArrayLength(); index++)
        {
            var sourceTurn = sourceTurns[index];
            var targetTurn = targetTurns[index];
            if (JsonElement.DeepEquals(sourceTurn, targetTurn)) continue;
            if (ReadString(sourceTurn, "id") != ReadString(targetTurn, "id")) return "turns.id";
            if (ReadString(sourceTurn, "status") != ReadString(targetTurn, "status")) return "turns.status";
            var sourceItems = Property(sourceTurn, "items");
            var targetItems = Property(targetTurn, "items");
            if (sourceItems.ValueKind != targetItems.ValueKind ||
                (sourceItems.ValueKind != JsonValueKind.Undefined && !JsonElement.DeepEquals(sourceItems, targetItems)))
                return "turns.items";
            return "turns.metadata";
        }
        return null;
    }

    private bool MatchesDurableRollout(string? source, string? target)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target)) return false;
        // A resumed Windows thread can return the extended-length spelling of its rollout path.
        try
        {
            var sourcePath = _workspace.ResolveRolloutPath(source);
            var targetPath = _workspace.ResolveRolloutPath(target);
            return CodexProfileRevisionStore.PathEquals(sourcePath, targetPath) &&
                File.Exists(sourcePath) && File.Exists(targetPath);
        }
        catch (Exception error) when (error is ArgumentException || IsManagedFailure(error)) { return false; }
    }

    private static bool MatchesGoal(JsonElement source, JsonElement target)
    {
        if (source.ValueKind == JsonValueKind.Null) return target.ValueKind == JsonValueKind.Null;
        if (source.ValueKind != JsonValueKind.Object || target.ValueKind != JsonValueKind.Object) return false;
        foreach (var name in new[] { "threadId", "objective", "status", "tokensUsed", "tokenBudget", "timeUsedSeconds" })
        {
            var expected = Property(source, name);
            if (expected.ValueKind != JsonValueKind.Undefined &&
                !JsonElement.DeepEquals(expected, Property(target, name))) return false;
        }
        return true;
    }

    private static bool IsStoredGoalIdle(JsonElement goal, Guid thread, bool allowStoredGoals) =>
        goal.ValueKind == JsonValueKind.Null || (ReadGuid(goal, "threadId") == thread &&
            (ReadString(goal, "status") == "complete" || (allowStoredGoals &&
                ReadString(goal, "status") is "paused" or "blocked" or "usageLimited" or "budgetLimited")));

    private static async Task<bool> IsGoalIdleAsync(Worker worker, Guid thread, CancellationToken cancellationToken,
        bool allowStoredGoals = true)
    {
        var pending = await worker.SendRequestAsync("thread/goal/get", new JsonObject { ["threadId"] = thread.ToString("D") },
            thread, CodexRpcScope.Thread, null, cancellationToken).ConfigureAwait(false);
        var response = await AwaitResponseAsync(pending, cancellationToken).ConfigureAwait(false);
        var goal = Property(Property(response, "result"), "goal");
        return IsStoredGoalIdle(goal, thread, allowStoredGoals) ||
            ReadString(Property(response, "error"), "message") == "goals feature is disabled";
    }

    private sealed record StoredMigrationThread(string Cwd, string LastTurnId, string RolloutPath, JsonElement Thread, JsonElement Goal);

    private sealed class MigrationBoundary(CodexThreadMigrationProposal proposal, ProfileEntry? sourceEntry,
        ProfileEntry targetEntry, Worker? source, Worker target, string cwd, IDisposable writer,
        CodexThreadBinding sourceBinding, CodexProfileRevision? sourceRevision, CodexThreadWriterIdentity? sourceWriter,
        CodexDesktopThreadScope.ModelSelection sourceSelection,
        JsonElement sourceThread, JsonElement sourceGoal) : IDisposable
    {
        private IDisposable? _writer = writer;
        public CodexThreadMigrationProposal Proposal { get; } = proposal;
        public ProfileEntry? SourceEntry { get; } = sourceEntry;
        public ProfileEntry TargetEntry { get; } = targetEntry;
        public Worker? Source { get; } = source;
        public CodexProfileRevision? SourceRevision { get; } = sourceRevision;
        public CodexThreadWriterIdentity? SourceWriter { get; } = sourceWriter;
        public Worker Target { get; } = target;
        public string Cwd { get; } = cwd;
        public CodexThreadBinding SourceBinding { get; } = sourceBinding;
        public CodexDesktopThreadScope.ModelSelection SourceSelection { get; } = sourceSelection;
        public JsonElement SourceThread { get; } = sourceThread;
        public JsonElement SourceGoal { get; } = sourceGoal;
        public IDisposable WriterLease => Volatile.Read(ref _writer) ?? throw new InvalidOperationException("The migration writer was already transferred.");
        public void Dispose() => Interlocked.Exchange(ref _writer, null)?.Dispose();
    }
}

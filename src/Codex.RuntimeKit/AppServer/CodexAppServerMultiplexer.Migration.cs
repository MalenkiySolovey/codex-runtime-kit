using System.Text.Json;
using System.Text.Json.Nodes;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Lifecycle;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

/// <summary>Exact completed history boundary and two verified revisions requiring host authorization.</summary>
public sealed record CodexThreadMigrationProposal(Guid ThreadId, Guid SourceProfileId, Guid TargetProfileId,
    string SourceRevisionId, string TargetRevisionId, string LastTurnId, string Model);

public sealed partial class CodexAppServerMultiplexer
{
    public Task<CodexThreadBinding> ReplaceIdleThreadConnectionAsync(Guid threadId, Guid targetProfileId, long admissionRevision,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_selection)
        {
            VerifyMembershipRevision(admissionRevision);
            RequireEnabled(targetProfileId);
        }
        var binding = _bindings.Find(threadId) ?? throw new CodexMultiplexerException("The selected chat has no verified owner.");
        if (binding.ProfileId == targetProfileId) return Task.FromResult(binding);
        if (GetExecution(threadId) is not null)
            throw new CodexMultiplexerException("Stop this chat and wait for its current work to finish.");
        throw new CodexMultiplexerException("The installed App Server does not yet have a verified replacement path for this chat.");
    }

    public Task<CodexThreadMigrationProposal> ProposeMigrationAsync(Guid threadId, Guid targetProfileId,
        CancellationToken cancellationToken = default) =>
        WithMigrationBoundaryAsync(threadId, targetProfileId,
            (boundary, _) => Task.FromResult(boundary.Proposal), cancellationToken);

    /// <summary>Forks through the native App Server after the host authorizes transfer to the named connection.</summary>
    public async Task<CodexThreadBinding> MigrateIdleThreadAsync(CodexThreadMigrationProposal proposal,
        Func<CodexThreadMigrationProposal, CancellationToken, Task<bool>> authorizeTransfer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(authorizeTransfer);
        if (!await authorizeTransfer(proposal, cancellationToken).ConfigureAwait(false))
            throw new CodexMultiplexerException("Transfer to the selected connection was declined.");

        return await WithMigrationBoundaryAsync(proposal.ThreadId, proposal.TargetProfileId, async (boundary, token) =>
        {
            if (boundary.Proposal != proposal)
                throw new CodexMultiplexerException("The thread or connection changed. Review the new migration proposal.");
            var parameters = JsonSerializer.SerializeToNode(new
            {
                threadId = proposal.ThreadId,
                lastTurnId = proposal.LastTurnId,
                model = proposal.Model,
                modelProvider = boundary.Target.ProviderId,
                cwd = boundary.Cwd,
                deferGoalContinuation = true,
                excludeTurns = true,
            })!.AsObject();
            var sourceWriter = boundary.TakeWriter();
            Task<JsonElement> pending;
            try
            {
                pending = await boundary.Target.SendRequestAsync("thread/fork", parameters, proposal.ThreadId, CodexRpcScope.Thread,
                    null, token, new(boundary.Source.Revision, proposal.ThreadId, sourceWriter)).ConfigureAwait(false);
            }
            catch
            {
                sourceWriter.Dispose();
                throw;
            }
            var response = await AwaitResponseAsync(pending, token).ConfigureAwait(false);
            if (Property(response, "error") is { ValueKind: JsonValueKind.Object } error)
                throw new CodexAppServerRpcException(ReadString(error, "message") ?? "The native App Server declined this fork.", null, null);
            var newId = ReadThreadId(Property(response, "result")) ??
                throw new CodexMultiplexerException("The native server did not confirm the fork ID.", true);
            return _bindings.Resolve(newId, boundary.Target.Revision);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> WithMigrationBoundaryAsync<T>(Guid threadId, Guid targetProfileId,
        Func<MigrationBoundary, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        var binding = _bindings.Find(threadId) ?? throw new CodexMultiplexerException("The thread has unknown ownership.");
        var source = GetProfile(binding.ProfileId);
        var target = GetProfile(targetProfileId);
        if (source == target) throw new CodexMultiplexerException("Select a different connection for the native fork.");
        // Acquiring in profile order prevents opposite-direction migrations from blocking one another.
        var (first, second) = source.Id.CompareTo(target.Id) < 0 ? (source, target) : (target, source);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        await first.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            await second.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                using var boundary = await ReadMigrationBoundaryAsync(threadId, source, target, lifetime.Token).ConfigureAwait(false);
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
        RequireEnabled(source.Id);
        RequireEnabled(target.Id);
        if (source.Worker?.HasThreadWork(threadId) == true)
            throw new CodexMultiplexerException("The source thread has active, queued, pending, or unconfirmed work.");
        await source.PrepareAsync(cancellationToken).ConfigureAwait(false);
        await target.PrepareAsync(cancellationToken).ConfigureAwait(false);
        using var sourceRevision = await source.Revisions.AcquireExecutionAsync(cancellationToken).ConfigureAwait(false);
        using var targetRevision = await target.Revisions.AcquireExecutionAsync(cancellationToken).ConfigureAwait(false);
        _bindings.Resolve(threadId, sourceRevision.Revision);
        var writer = _bindings.AcquireThreadWriter(threadId, source.Id);
        try
        {
            var original = await GetWorkerAsync(source, cancellationToken).ConfigureAwait(false);
            using var control = await CodexVerifiedNativeWorker.OpenControlAsync(original.Native, cancellationToken).ConfigureAwait(false);
            var response = await control.RequestAsync("thread/read", new { threadId, includeTurns = true },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var thread = Property(response, "thread");
            if (ReadGuid(thread, "id") != threadId || ReadString(Property(thread, "status"), "type") is not ("idle" or "notLoaded") ||
                ReadString(thread, "path") is not { } nativePath || !File.Exists(_workspace.ResolveRolloutPath(nativePath)) ||
                ReadString(thread, "cwd") is not { } cwd || !CodexProfileRevisionStore.PathEquals(Path.GetFullPath(cwd), _project))
                throw new CodexMultiplexerException("The source thread has no verified idle, durable boundary in this project.");

            var turns = Property(thread, "turns");
            var last = turns.ValueKind == JsonValueKind.Array ? turns.EnumerateArray().LastOrDefault() : default;
            if (!IsTerminal(last) || ReadString(last, "id") is not { } lastTurn)
                throw new CodexMultiplexerException("The source thread has no confirmed completed turn boundary.");

            var queue = await control.RequestAsync("thread/queue/list", new { threadId, limit = 1 },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (Property(queue, "data") is not { ValueKind: JsonValueKind.Array } queued || queued.GetArrayLength() != 0 ||
                ReadString(queue, "nextCursor") is not null || !await HasNoGoalAsync(original, threadId, cancellationToken).ConfigureAwait(false))
                throw new CodexMultiplexerException("The source has queued input or a goal requiring its original connection.");

            var destination = await GetWorkerAsync(target, cancellationToken).ConfigureAwait(false);
            var from = CodexProfileConfiguration.ReadModelSettings(_store.ReadEffectiveConfiguration(sourceRevision.Revision));
            var to = CodexProfileConfiguration.ReadModelSettings(_store.ReadEffectiveConfiguration(targetRevision.Revision));
            var model = original.Scope.GetSelection(threadId).Model ?? from.Model;
            if (model is null || model != to.Model || from.ContextWindow is not { } sourceWindow ||
                to.ContextWindow is not { } targetWindow || sourceWindow > targetWindow)
                throw new CodexMultiplexerException("The fork requires a verified matching model and sufficient context on the target connection.");
            var proposed = new CodexThreadMigrationProposal(threadId, source.Id, target.Id, sourceRevision.Revision.RevisionId,
                targetRevision.Revision.RevisionId, lastTurn, model);
            return new(proposed, original, destination, cwd, writer);
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    private static async Task<bool> HasNoGoalAsync(Worker worker, Guid thread, CancellationToken cancellationToken)
        => await IsGoalIdleAsync(worker, thread, cancellationToken, allowStoredGoals: false).ConfigureAwait(false);

    private static async Task<bool> IsGoalIdleAsync(Worker worker, Guid thread, CancellationToken cancellationToken,
        bool allowStoredGoals = true)
    {
        var pending = await worker.SendRequestAsync("thread/goal/get", new JsonObject { ["threadId"] = thread.ToString("D") },
            thread, CodexRpcScope.Thread, null, cancellationToken).ConfigureAwait(false);
        var response = await AwaitResponseAsync(pending, cancellationToken).ConfigureAwait(false);
        var goal = Property(Property(response, "result"), "goal");
        return goal.ValueKind == JsonValueKind.Null || ReadString(goal, "status") == "complete" ||
            (allowStoredGoals && ReadGuid(goal, "threadId") == thread &&
                ReadString(goal, "status") is "paused" or "blocked" or "usageLimited" or "budgetLimited") ||
            ReadString(Property(response, "error"), "message") == "goals feature is disabled";
    }

    private sealed class MigrationBoundary(CodexThreadMigrationProposal proposal, Worker source, Worker target, string cwd,
        IDisposable writer) : IDisposable
    {
        private IDisposable? _writer = writer;
        public CodexThreadMigrationProposal Proposal { get; } = proposal;
        public Worker Source { get; } = source;
        public Worker Target { get; } = target;
        public string Cwd { get; } = cwd;
        public IDisposable TakeWriter() => Interlocked.Exchange(ref _writer, null) ?? throw new InvalidOperationException();
        public void Dispose() => Interlocked.Exchange(ref _writer, null)?.Dispose();
    }

    private sealed record ForkAdmission(CodexProfileRevision Source, Guid Thread, IDisposable Writer);
}

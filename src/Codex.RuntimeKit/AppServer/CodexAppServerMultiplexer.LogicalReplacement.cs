using System.Text.Json;
using System.Text.Json.Nodes;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Lifecycle;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    private const int MaxUnboundForkMetadataReads = 32;
    private const string UnverifiedForkIdentities = "Native continuation identities could not be verified.";

    // Accessed under the logical view gate. Successful listings need no journal scan once it is empty.
    private bool _logicalStartupRecovered;
    private bool _logicalListingMayHavePending = true;

    public IReadOnlyList<CodexManagedThreadMigration> ReadThreadMigrationHistory(Guid threadId)
    {
        if (_bindings.ReadLogicalThread(threadId) is not { } state) return [];
        return state.Pending is { Committed: true, DestinationId: { } target } pending
            ? [.. state.History, new(pending.TransactionId, pending.SourceNativeId, target, true)]
            : state.History;
    }

    private async Task RecoverLogicalListingOnStartAsync(CancellationToken token)
    {
        if (_logicalStartupRecovered) return;
        foreach (var state in _bindings.ReadPendingLogicalReplacements().Take(8))
        {
            try { await RecoverLogicalReplacementAsync(state.LogicalThreadId, token).ConfigureAwait(false); }
            catch (Exception error) when (IsManagedFailure(error)) { }
        }
        _logicalStartupRecovered = true;
    }

    private bool IsStagedLogicalRow(JsonElement row, Guid native)
    {
        if (ReadGuid(row, "forkedFromId") is not { } parent || _bindings.ReadLogicalThread(parent) is not { } state) return false;
        if (state.History.Any(step => !step.Committed && step.TargetNativeId == native)) return true;
        return state.Pending is { } pending && pending.SourceNativeId == parent &&
            (pending.DestinationId == native || HasForkMarker(row, pending));
    }

    private async Task<JsonElement> ProjectThreadListAsync(JsonElement response, CancellationToken token,
        ICodexMultiplexerProcess? native = null, ICodexAppServerRequests? control = null)
    {
        if (!_logicalListingMayHavePending || Property(Property(response, "result"), "data") is not { ValueKind: JsonValueKind.Array } rows)
            return OverlayLiveStatus(response);

        var pending = _bindings.ReadPendingLogicalReplacements();
        _logicalListingMayHavePending = pending.Count != 0;
        var staged = pending.Select(state => state.Pending).OfType<CodexLogicalReplacementIntent>()
            .Where(intent => intent.ForkDispatched && !intent.Committed).ToArray();
        var stagedIds = staged.Select(intent => intent.DestinationId).OfType<Guid>().ToHashSet();
        var unresolved = staged.Where(intent => intent.DestinationId is null).ToLookup(intent => intent.TargetProvider, StringComparer.Ordinal);
        if (unresolved.Count == 0) return OverlayLiveStatus(response, stagedIds);

        var candidates = new Dictionary<Guid, string>();
        foreach (var row in rows.EnumerateArray())
        {
            if (ReadGuid(row, "id") is not { } id || ReadString(row, "modelProvider") is not { } provider ||
                !unresolved.Contains(provider) || _bindings.Find(id) is not null)
                continue;
            candidates.TryAdd(id, provider);
            if (candidates.Count > MaxUnboundForkMetadataReads)
                throw new CodexMultiplexerException(UnverifiedForkIdentities, true);
        }
        if (candidates.Count == 0) return OverlayLiveStatus(response, stagedIds);

        using var ownedControl = control is null && native is not null
            ? await CodexVerifiedNativeWorker.OpenControlAsync(native, token).ConfigureAwait(false) : null;
        var reader = control ?? ownedControl ?? throw new CodexMultiplexerException(UnverifiedForkIdentities, true);
        foreach (var (id, provider) in candidates)
        {
            var thread = await ReadLogicalForkMetadataAsync(reader, id, provider, token).ConfigureAwait(false);
            if (unresolved[provider].Any(intent => HasForkMarker(thread, intent))) stagedIds.Add(id);
        }
        return OverlayLiveStatus(response, stagedIds);
    }

    private static string ForkMarker(CodexLogicalReplacementIntent intent) => $"ccc-provider-migration-{intent.TransactionId:N}";

    private static bool HasForkMarker(JsonElement row, CodexLogicalReplacementIntent intent) =>
        ReadString(row, "threadSource") == ForkMarker(intent) && ReadGuid(row, "forkedFromId") == intent.SourceNativeId &&
        ReadString(row, "modelProvider") == intent.TargetProvider;

    private void TranslateLogicalFilters(JsonObject request)
    {
        foreach (var name in new[] { "includedThreadIds", "excludedThreadIds" })
        {
            if (request[name] is not JsonArray { Count: <= 100 } ids) continue;
            var values = new HashSet<Guid>();
            var valid = true;
            foreach (var item in ids)
            {
                if (item is not JsonValue value || !value.TryGetValue<string>(out var text) || !Guid.TryParse(text, out var id) || id == Guid.Empty)
                {
                    valid = false;
                    break;
                }
                values.Add(_bindings.CurrentNativeIdOf(id));
            }
            if (valid) request[name] = new JsonArray(values.Select(id => (JsonNode?)JsonValue.Create(id.ToString("D"))).ToArray());
        }
    }

    private JsonElement ProjectLogicalFrame(JsonElement frame, Guid native)
    {
        var logical = _bindings.LogicalIdOf(native);
        if (logical == native) return frame;
        var result = JsonNode.Parse(frame.GetRawText())!.AsObject();
        var envelope = result["result"] as JsonObject ?? result["params"] as JsonObject;
        if (envelope is null) return frame;
        ReplaceId(envelope, "threadId", native, logical);
        if (envelope["thread"] is JsonObject thread) ProjectThreadIdentity(thread, native, logical);
        if (envelope["goal"] is JsonObject goal) ReplaceId(goal, "threadId", native, logical);
        return JsonSerializer.SerializeToElement(result);
    }

    private void ProjectThreadIdentity(JsonObject thread, Guid native, Guid logical)
    {
        ReplaceId(thread, "id", native, logical);
        if (thread.ContainsKey("createdAt") && _bindings.ReadLogicalThread(logical)?.OriginalCreatedAt is { } createdAt)
            thread["createdAt"] = createdAt;
        if (thread["forkedFromId"] is JsonValue parent && parent.TryGetValue<string>(out var value) &&
            Guid.TryParse(value, out var previous) && previous != Guid.Empty && _bindings.LogicalIdOf(previous) == logical)
            thread["forkedFromId"] = null;
    }

    private static void ReplaceId(JsonObject node, string name, Guid native, Guid logical)
    {
        if (node[name] is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) && id == native)
            node[name] = logical.ToString("D");
    }

    private async Task<long> ReadLogicalCreationTimeAsync(ICodexAppServerRequests reader, Guid source, JsonElement sourceThread,
        CancellationToken token)
    {
        var state = _bindings.ReadLogicalThread(source);
        if (state?.OriginalCreatedAt is { } recorded) return recorded;

        if (state is { LogicalThreadId: var logical } && logical != source)
        {
            // Older journals do not store the value. Read the original archived row through native App Server.
            var archived = await reader.RequestAsync("thread/list", new
            {
                archived = true,
                includedThreadIds = new[] { logical },
                modelProviders = Array.Empty<string>(),
                limit = 2,
            }, cancellationToken: token).ConfigureAwait(false);
            var rows = Property(archived, "data");
            sourceThread = rows.ValueKind == JsonValueKind.Array && rows.GetArrayLength() == 1 &&
                ReadGuid(rows[0], "id") == logical ? rows[0] : default;
        }

        if (Property(sourceThread, "createdAt") is { ValueKind: JsonValueKind.Number } timestamp &&
            timestamp.TryGetInt64(out var createdAt) && createdAt >= 0) return createdAt;
        throw new CodexMultiplexerException("The original chat creation time could not be verified.");
    }

    private async Task<CodexThreadBinding> CompleteLogicalThreadReplacementAsync(MigrationBoundary boundary, CancellationToken token)
    {
        var source = boundary.Proposal.ThreadId;
        var target = boundary.Target;
        var model = boundary.Proposal.TargetModel!;
        if (boundary.Source?.HasThreadWork(source) == true || target.AuthorizationRejected)
            throw new CodexMultiplexerException("A chat or target connection is no longer ready for the transfer.");

        using var control = await CodexVerifiedNativeWorker.OpenControlAsync(target.Native, token).ConfigureAwait(false);
        using var sourceControl = boundary.Source is { } sourceWorker
            ? await CodexVerifiedNativeWorker.OpenControlAsync(sourceWorker.Native, token).ConfigureAwait(false)
            : null;
        var sourceReader = sourceControl ?? control;
        await RequireNoUnverifiedMigrationAttachmentsAsync(sourceReader, source, token).ConfigureAwait(false);
        await RequireNoArchiveRelationsAsync(sourceReader, source, token).ConfigureAwait(false);
        var provider = ReadString(boundary.SourceThread, "modelProvider")!;
        var fork = new JsonObject
        {
            ["threadId"] = source.ToString("D"),
            ["cwd"] = boundary.Cwd,
            ["modelProvider"] = target.ProviderId,
            ["model"] = model,
            ["deferGoalContinuation"] = true,
            ["excludeTurns"] = false,
        };
        if (boundary.Proposal.TargetEffort is { Length: > 0 } effort)
            fork["config"] = new JsonObject { ["model_reasoning_effort"] = effort };
        if (Property(boundary.SourceThread, "runtimeWorkspaceRoots") is { ValueKind: JsonValueKind.Array } roots)
            fork["runtimeWorkspaceRoots"] = JsonNode.Parse(roots.GetRawText());
        if ((await ReadUnboundLogicalForksAsync(control, source, target.ProviderId, token).ConfigureAwait(false)).Count != 0)
            throw new CodexMultiplexerException("An unbound native continuation already exists. The original chat was kept.");
        var originalCreatedAt = await ReadLogicalCreationTimeAsync(sourceReader, source, boundary.SourceThread, token).ConfigureAwait(false);
        var intent = _bindings.BeginLogicalReplacement(boundary.SourceBinding, boundary.TargetEntry.Id,
            target.ProviderId, target.WriterIdentity, originalCreatedAt, boundary.WriterLease);
        var phase = "native continuation";
        CodexThreadBinding published;
        try
        {
            // No cutoff: a local compaction after the last completed turn belongs to the source boundary.
            token.ThrowIfCancellationRequested();
            intent = _bindings.ArmLogicalFork(intent, boundary.WriterLease);
            fork["threadSource"] = ForkMarker(intent);
            var reply = await control.RequestAsync("thread/fork", fork, cancellationToken: token).ConfigureAwait(false);
            var newThread = Property(reply, "thread");
            if (ReadGuid(newThread, "id") is not { } destination || destination == source ||
                ReadGuid(newThread, "forkedFromId") != source)
                throw new CodexMultiplexerException("The native fork did not identify its durable destination and source.", true);
            intent = _bindings.RecordLogicalDestination(intent, destination, boundary.WriterLease);

            if (!HasForkMarker(newThread, intent))
                throw new CodexMultiplexerException("The native continuation did not preserve its migration identity.");
            phase = "target model and effort verification";
            if (ReadString(reply, "modelProvider") != target.ProviderId || ReadString(reply, "model") != model ||
                (boundary.Proposal.TargetEffort is { } selected && ReadString(reply, "reasoningEffort") != selected))
                throw new CodexMultiplexerException("The continuation did not confirm the selected connection, model and effort.");
            phase = "destination verification";
            await VerifyLogicalDestinationAsync(control, boundary, intent, destination, token).ConfigureAwait(false);

            phase = "source archive";
            var saved = await ReadStoredMigrationThreadAsync(sourceReader, source, provider, token).ConfigureAwait(false);
            if (boundary.Source?.HasThreadWork(source) == true ||
                FindNativeThreadMismatch(boundary.SourceThread, saved.Thread, boundary.Cwd, provider) is not null ||
                !MatchesGoal(boundary.SourceGoal, saved.Goal) ||
                (await ReadPortableMigrationContextAsync(sourceReader, saved.RolloutPath, source, token).ConfigureAwait(false)).Digest != boundary.Proposal.PortableContextDigest)
                throw new CodexMultiplexerException("The original chat changed before it could be safely archived.");
            await RequireNoUnverifiedMigrationAttachmentsAsync(sourceReader, source, token).ConfigureAwait(false);
            intent = _bindings.ArmLogicalSourceArchive(intent, boundary.WriterLease);
            await SetLogicalArchiveAsync(sourceReader, source, archived: true, token).ConfigureAwait(false);
            boundary.Source?.ForgetArchivedLogicalThread(source);

            // A native fork can reference the original rollout. A different App Server must still
            // resolve the complete history after archiving, before the managed binding changes.
            phase = "post-archive history verification";
            if (sourceControl is not null)
                await VerifyLogicalDestinationAsync(sourceControl, boundary, intent, destination, token).ConfigureAwait(false);
            else
                await WithWorkspaceReaderAsync(async (reader, ct) =>
                {
                    await VerifyLogicalDestinationAsync(reader, boundary, intent, destination, ct).ConfigureAwait(false);
                    return true;
                }, token).ConfigureAwait(false);

            phase = "target subscription";
            var resume = new JsonObject
            {
                ["threadId"] = destination.ToString("D"),
                ["cwd"] = boundary.Cwd,
                ["modelProvider"] = target.ProviderId,
                ["model"] = model,
                ["excludeTurns"] = true,
            };
            if (fork["config"] is { } selectedConfig) resume["config"] = selectedConfig.DeepClone();
            var attached = await target.SendMigrationControlAsync(new Worker.MigrationAdmission(destination, subscribe: true),
                resume, token).ConfigureAwait(false);
            if (ReadString(attached, "modelProvider") != target.ProviderId || ReadString(attached, "model") != model ||
                ReadString(attached, "reasoningEffort") != ReadString(reply, "reasoningEffort"))
                throw new CodexMultiplexerException("The destination subscription did not keep the verified target settings.");
            var settings = ReplacementSettings(destination, attached);
            await VerifyLogicalDestinationAsync(control, boundary, intent, destination, token).ConfigureAwait(false);

            phase = "logical owner publication";
            token.ThrowIfCancellationRequested();
            published = target.PublishReplacement(destination, new(model, ReadString(attached, "reasoningEffort")), settings,
                () => _bindings.CommitLogicalReplacement(intent, boundary.SourceBinding, target.Revision, boundary.WriterLease));
        }
        catch (Exception failure) when (IsManagedFailure(failure) || failure is OperationCanceledException)
        {
            using var rollback = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            rollback.CancelAfter(TimeSpan.FromSeconds(80));
            try
            {
                if (_bindings.ReadLogicalThread(source)?.Pending is not { Committed: false } pending ||
                    pending.TransactionId != intent.TransactionId)
                    throw new InvalidDataException("The original logical binding could not be confirmed for rollback.");
                if (pending.DestinationId is null && (!pending.ForkDispatched || failure is CodexAppServerRpcException { Code: -32601 or -32602 }))
                    _bindings.FinishLogicalReplacement(pending, boundary.WriterLease);
                else
                {
                    using var cleanup = await CodexVerifiedNativeWorker.OpenControlAsync(target.Native, rollback.Token).ConfigureAwait(false);
                    await RollBackLogicalReplacementAsync(pending, sourceControl ?? cleanup, cleanup, target, boundary.WriterLease, rollback.Token)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception error) when (IsManagedFailure(error) || error is OperationCanceledException)
            {
                throw new CodexMultiplexerException($"Chat replacement stopped during {phase}. The current logical chat is read-only until recovery.", true);
            }
            if (failure is OperationCanceledException) throw;
            if (failure is CodexMultiplexerException { OutcomeUncertain: false } verifiedFailure)
                throw new CodexMultiplexerException($"Chat replacement failed during {phase}. {verifiedFailure.Message} The original chat was restored.");
            throw new CodexMultiplexerException($"Chat replacement failed during {phase}. The original chat was restored.");
        }

        // The logical commit is final; the journal can finish after a restart if cleanup fails.
        try { _bindings.FinishLogicalReplacement(intent with { Committed = true }, boundary.WriterLease); }
        catch (Exception error) when (IsManagedFailure(error)) { }
        return published;
    }

    private async Task VerifyLogicalDestinationAsync(ICodexAppServerRequests control, MigrationBoundary boundary,
        CodexLogicalReplacementIntent intent, Guid destination, CancellationToken token)
    {
        var read = await ReadStoredMigrationThreadAsync(control, destination, boundary.Target.ProviderId, token).ConfigureAwait(false);
        if (!HasForkMarker(read.Thread, intent) ||
            !CodexProfileRevisionStore.PathEquals(read.Cwd, boundary.Cwd) ||
            FindTurnsMismatch(boundary.SourceThread, read.Thread) is not null ||
            new[] { "name", "title", "projectId", "runtimeWorkspaceRoots", "section" }.Any(name =>
                !SameOptionalValue(Property(boundary.SourceThread, name), Property(read.Thread, name))))
            throw new CodexMultiplexerException("The destination did not preserve the chat history or metadata.");
        if (!MatchesForkGoal(boundary.SourceGoal, read.Goal, destination))
            throw new CodexMultiplexerException("The destination did not preserve the stopped Goal.");
        await RequireNoUnverifiedMigrationAttachmentsAsync(control, destination, token).ConfigureAwait(false);
        if ((await ReadPortableMigrationContextAsync(control, read.RolloutPath, destination, token).ConfigureAwait(false)).Digest != boundary.Proposal.PortableContextDigest)
            throw new CodexMultiplexerException("The destination did not preserve the verified model context.");
    }

    private static bool SameOptionalValue(JsonElement source, JsonElement target) =>
        source.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? target.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            : target.ValueKind != JsonValueKind.Undefined && JsonElement.DeepEquals(source, target);

    private static bool MatchesForkGoal(JsonElement source, JsonElement target, Guid destination)
    {
        if (source.ValueKind == JsonValueKind.Null) return target.ValueKind == JsonValueKind.Null;
        return ReadGuid(target, "threadId") == destination &&
            new[] { "objective", "status", "tokensUsed", "tokenBudget", "timeUsedSeconds", "createdAt" }.All(name =>
                Property(source, name) is { ValueKind: not JsonValueKind.Undefined } value &&
                JsonElement.DeepEquals(value, Property(target, name)));
    }

    private static async Task RequireNoUnverifiedMigrationAttachmentsAsync(ICodexAppServerRequests control, Guid thread,
        CancellationToken token)
    {
        var result = await control.RequestAsync("thread/attachment/list", new { threadId = thread, limit = 1 },
            cancellationToken: token).ConfigureAwait(false);
        // Equal attachment records do not establish access to the underlying resource for a different connection.
        if (Property(result, "data") is not { ValueKind: JsonValueKind.Array } data || data.GetArrayLength() != 0 ||
            Property(result, "nextCursor").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new CodexMultiplexerException("Access to this chat's stored resource links cannot be verified on the selected connection. The original chat was kept.");
    }

    private static async Task<bool> VerifyLogicalArchiveAsync(ICodexAppServerRequests control, Guid thread, bool archived,
        CancellationToken token)
    {
        var result = await control.RequestAsync("thread/list", new
        {
            includedThreadIds = new[] { thread },
            archived,
            modelProviders = Array.Empty<string>(),
            limit = 2,
        }, cancellationToken: token).ConfigureAwait(false);
        if (Property(result, "data") is not { ValueKind: JsonValueKind.Array } data ||
            Property(result, "nextCursor").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            data.GetArrayLength() > 1 || data.EnumerateArray().Any(item => ReadGuid(item, "id") != thread))
            throw new CodexMultiplexerException("The native archive state could not be verified.", true);
        return data.GetArrayLength() == 1;
    }

    private static async Task SetLogicalArchiveAsync(ICodexAppServerRequests control, Guid thread, bool archived, CancellationToken token)
    {
        if (await VerifyLogicalArchiveAsync(control, thread, archived, token).ConfigureAwait(false)) return;
        if (!await VerifyLogicalArchiveAsync(control, thread, !archived, token).ConfigureAwait(false))
            throw new CodexMultiplexerException("The native chat was not found at either archive boundary.", true);
        await RequireNoArchiveRelationsAsync(control, thread, token).ConfigureAwait(false);
        await control.RequestAsync(archived ? "thread/archive" : "thread/unarchive", new { threadId = thread },
            cancellationToken: token).ConfigureAwait(false);
        if (!await VerifyLogicalArchiveAsync(control, thread, archived, token).ConfigureAwait(false))
            throw new CodexMultiplexerException("The native archive operation was not confirmed.", true);
    }

    private static async Task RequireNoArchiveRelationsAsync(ICodexAppServerRequests control, Guid thread, CancellationToken token)
    {
        // Native archive is recursive for spawned descendants; a plain fork is not a spawned descendant.
        foreach (var archived in new[] { false, true })
        {
            foreach (var relation in new[] { "ancestorThreadId", "attachedToThreadId" })
            {
                var result = await control.RequestAsync("thread/list", new JsonObject
                {
                    [relation] = thread.ToString("D"),
                    ["archived"] = archived,
                    ["limit"] = 1,
                    ["modelProviders"] = new JsonArray(),
                }, cancellationToken: token).ConfigureAwait(false);
                if (Property(result, "data") is not { ValueKind: JsonValueKind.Array } data || data.GetArrayLength() != 0 ||
                    Property(result, "nextCursor").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    throw new CodexMultiplexerException("A related native chat would be affected by archive or loses its link. The replacement was not applied.");
            }
        }
    }

    private async Task RollBackLogicalReplacementAsync(CodexLogicalReplacementIntent intent, ICodexAppServerRequests source,
        ICodexAppServerRequests target, Worker? targetWorker, IDisposable writer, CancellationToken token)
    {
        if (intent.ForkDispatched && intent.DestinationId is null)
        {
            if (!_hasReplacementWriterExited(intent.TargetWriter))
                throw new CodexMultiplexerException("The native fork is still unconfirmed. Retry recovery after its writer exits.", true);
            var unbound = await ReadUnboundLogicalForksAsync(target, intent.SourceNativeId, intent.TargetProvider, token).ConfigureAwait(false);
            if (unbound is [var fork] && HasForkMarker(fork, intent) && ReadGuid(fork, "id") is { } recovered)
                intent = _bindings.RecordLogicalDestination(intent, recovered, writer);
            else if (unbound.Count != 0)
                throw new CodexMultiplexerException("The native fork returned no uniquely identified destination. No other chat was changed.", true);
        }
        if (intent.ArchiveRequested)
            await SetLogicalArchiveAsync(source, intent.SourceNativeId, archived: false, token).ConfigureAwait(false);
        if (intent.DestinationId is { } destination)
        {
            if (!await VerifyLogicalArchiveAsync(target, destination, archived: true, token).ConfigureAwait(false))
            {
                if (targetWorker?.HasThreadWork(destination) == true)
                    throw new CodexMultiplexerException("The destination still owns unconfirmed work.", true);
                var read = await ReadStoredMigrationThreadAsync(target, destination, intent.TargetProvider, token).ConfigureAwait(false);
                if (ReadGuid(read.Thread, "forkedFromId") != intent.SourceNativeId)
                    throw new CodexMultiplexerException("The destination no longer has verified migration provenance.", true);
                await SetLogicalArchiveAsync(target, destination, archived: true, token).ConfigureAwait(false);
            }
            targetWorker?.ForgetArchivedLogicalThread(destination);
        }
        _bindings.FinishLogicalReplacement(intent, writer);
    }

    private async Task<IReadOnlyList<JsonElement>> ReadUnboundLogicalForksAsync(ICodexAppServerRequests control,
        Guid source, string targetProvider, CancellationToken token)
    {
        var forks = new List<JsonElement>();
        var metadataReads = 0;
        string? cursor = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 0; page < 8; page++)
        {
            var result = await control.RequestAsync("thread/list", new
            {
                cursor,
                cwd = _project,
                archived = false,
                modelProviders = new[] { targetProvider },
                limit = 100,
            }, cancellationToken: token).ConfigureAwait(false);
            if (Property(result, "data") is not { ValueKind: JsonValueKind.Array } data || data.GetArrayLength() > 100 ||
                data.EnumerateArray().Any(row => ReadGuid(row, "id") is null))
                throw new CodexMultiplexerException(UnverifiedForkIdentities, true);
            foreach (var row in data.EnumerateArray())
            {
                var id = ReadGuid(row, "id")!.Value;
                if (id == source || _bindings.Find(id) is not null ||
                    (ReadGuid(row, "forkedFromId") is { } listedParent && listedParent != source))
                    continue;

                // Native list summaries can omit fork lineage. Check the exact stored ID without loading turns.
                if (++metadataReads > MaxUnboundForkMetadataReads)
                    throw new CodexMultiplexerException(UnverifiedForkIdentities, true);
                var thread = await ReadLogicalForkMetadataAsync(control, id, targetProvider, token).ConfigureAwait(false);
                if (ReadGuid(thread, "forkedFromId") == source)
                    forks.Add(thread);
            }
            var next = ReadString(result, "nextCursor");
            if (next is null)
            {
                if (Property(result, "nextCursor").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    throw new CodexMultiplexerException(UnverifiedForkIdentities, true);
                return forks;
            }
            if (!cursors.Add(next)) throw new CodexMultiplexerException(UnverifiedForkIdentities, true);
            cursor = next;
        }
        throw new CodexMultiplexerException(UnverifiedForkIdentities, true);
    }

    private static async Task<JsonElement> ReadLogicalForkMetadataAsync(ICodexAppServerRequests control, Guid id,
        string provider, CancellationToken token)
    {
        var reply = await control.RequestAsync("thread/read", new { threadId = id, includeTurns = false },
            cancellationToken: token).ConfigureAwait(false);
        var thread = Property(reply, "thread");
        if (ReadGuid(thread, "id") != id || ReadString(thread, "modelProvider") != provider ||
            (ReadGuid(thread, "forkedFromId") is null &&
                ReadString(thread, "threadSource")?.StartsWith("ccc-provider-migration-", StringComparison.Ordinal) == true))
            throw new CodexMultiplexerException(UnverifiedForkIdentities, true);
        return thread;
    }

    private async Task RecoverLogicalReplacementAsync(Guid thread, CancellationToken token)
    {
        if (_bindings.ReadLogicalThread(thread)?.Pending is not { } pending) return;
        using var writer = _bindings.AcquireReplacementRecoveryWriter(pending.SourceNativeId);
        if (_bindings.ReadLogicalThread(thread)?.Pending != pending)
            throw new CodexMultiplexerException("The pending chat replacement changed. Read it again before retrying.", true);
        var sourceBinding = _bindings.Find(pending.SourceNativeId) ?? throw new InvalidDataException("The migration source binding is missing.");
        var target = GetProfile(pending.TargetProfileId);
        if (_workspace.UsesMainHistory && sourceBinding.ProfileId == UnboundMainThreadOwner)
        {
            await target.Gate.WaitAsync(token).ConfigureAwait(false);
            try { await RecoverWithEntryAsync(target).ConfigureAwait(false); }
            finally { target.Gate.Release(); }
            return;
        }
        var source = GetProfile(sourceBinding.ProfileId);
        var (first, second) = source.Id.CompareTo(target.Id) < 0 ? (source, target) : (target, source);
        await first.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await second.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await RecoverWithEntryAsync(IsProfileEnabled(source.Id) ? source : target).ConfigureAwait(false);
            }
            finally { second.Gate.Release(); }
        }
        finally { first.Gate.Release(); }

        async Task RecoverWithEntryAsync(ProfileEntry entry)
        {
            RequireEnabled(entry.Id);
            await entry.PrepareAsync(token).ConfigureAwait(false);
            var worker = await GetWorkerAsync(entry, token).ConfigureAwait(false);
            using var control = await CodexVerifiedNativeWorker.OpenControlAsync(worker.Native, token).ConfigureAwait(false);
            if (pending.Committed)
            {
                if (_bindings.Find(pending.DestinationId!.Value)?.ProfileId != target.Id ||
                    !await VerifyLogicalArchiveAsync(control, pending.SourceNativeId, archived: true, token).ConfigureAwait(false))
                    throw new CodexMultiplexerException("The committed chat could not be verified for recovery.", true);
                _bindings.FinishLogicalReplacement(pending, writer);
            }
            else
                await RollBackLogicalReplacementAsync(pending, control, control, target.Worker, writer, token).ConfigureAwait(false);
        }
    }
}

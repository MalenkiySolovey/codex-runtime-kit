using System.Buffers;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    private const int MaxMigrationRolloutBytes = 128 * 1024 * 1024;
    private const int MaxMigrationRecordBytes = 16 * 1024 * 1024;
    private const int MaxMigrationHistorySegments = 24;
    private const string UnverifiedMigrationContext = "The saved model context could not be verified for transfer. The original chat was kept.";

    [Flags]
    private enum MigrationMedia { None = 0, Image = 1, Audio = 2 }

    private sealed record MigrationHistoryBase(Guid ThreadId, long EndOrdinal, long EndByteOffset);
    private sealed record MigrationContextSegment(long Bytes, MigrationHistoryBase? Base, string? Digest, MigrationMedia Media);
    private sealed record PortableMigrationContext(string Digest, MigrationMedia Media);

    private async Task<PortableMigrationContext> ReadPortableMigrationContextAsync(ICodexAppServerRequests reader, string nativePath,
        Guid threadId, CancellationToken cancellationToken)
    {
        try
        {
            var visited = new HashSet<Guid>();
            var digests = new Stack<string>();
            var remaining = (long)MaxMigrationRolloutBytes;
            var media = MigrationMedia.None;
            MigrationHistoryBase? limit = null;
            while (visited.Count < MaxMigrationHistorySegments && visited.Add(threadId))
            {
                var segment = await ReadMigrationContextSegmentAsync(nativePath, threadId, limit, remaining,
                    cancellationToken).ConfigureAwait(false);
                remaining -= segment.Bytes;
                media |= segment.Media;
                if (segment.Digest is { } digest) digests.Push(digest);
                if (segment.Base is not { } parent) return new(string.Join(':', digests), media);
                limit = parent;
                threadId = parent.ThreadId;
                var response = await reader.RequestAsync("thread/read", new { threadId, includeTurns = false },
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                var thread = Property(response, "thread");
                if (ReadGuid(thread, "id") != threadId || ReadString(thread, "path") is not { } parentPath)
                    throw new CodexMultiplexerException(UnverifiedMigrationContext);
                nativePath = parentPath;
            }
            throw new CodexMultiplexerException(UnverifiedMigrationContext);
        }
        catch (Exception error) when (error is not CodexMultiplexerException && (error is ArgumentException || IsManagedFailure(error)))
        {
            throw new CodexMultiplexerException(UnverifiedMigrationContext);
        }
    }

    private async Task<MigrationContextSegment> ReadMigrationContextSegmentAsync(string nativePath, Guid threadId,
        MigrationHistoryBase? limit, long remaining, CancellationToken cancellationToken)
    {
        const string unverified = UnverifiedMigrationContext;
        string path;
        try { path = _workspace.ResolveRolloutPath(nativePath); }
        catch (InvalidDataException) when (limit is not null) { path = _workspace.ResolveRolloutPath(nativePath, archived: true); }
        if (OperatingSystem.IsWindows() && Path.GetRelativePath(_workspace.RootDirectory, path).Contains(':'))
            throw new CodexMultiplexerException(unverified);

        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite, bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var length = stream.Length;
            var boundary = limit?.EndByteOffset ?? length;
            var lastWrite = File.GetLastWriteTimeUtc(path);
            if (boundary <= 0 || boundary > length || boundary > remaining)
                throw new CodexMultiplexerException(unverified);

            // A paginated fork can inherit a byte/ordinal prefix, including compaction after the last turn.
            var lines = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            try
            {
                long consumed = 0, examined = 0;
                var first = true;
                var hasModelRecords = false;
                var media = MigrationMedia.None;
                long? ordinal = null;
                MigrationHistoryBase? basePosition = null;
                while (true)
                {
                    var read = await lines.ReadAsync(cancellationToken).ConfigureAwait(false);
                    var pending = read.Buffer;
                    if (consumed + pending.Length > boundary) pending = pending.Slice(0, boundary - consumed);
                    while (pending.Slice(examined).PositionOf((byte)'\n') is { } newline)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var line = pending.Slice(0, newline);
                        if (line.Length is 0 or > MaxMigrationRecordBytes) throw new CodexMultiplexerException(unverified);
                        using var record = JsonDocument.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
                        var kind = ReadString(record.RootElement, "type");
                        var payload = Property(record.RootElement, "payload");
                        if (ReadString(record.RootElement, "timestamp") is null || payload.ValueKind != JsonValueKind.Object ||
                            !IsRecognizedMigrationRecord(kind) || (first != (kind == "session_meta")) ||
                            (kind == "session_meta" && ReadGuid(payload, "id") != threadId) ||
                            (kind == "response_item" && string.IsNullOrEmpty(ReadString(payload, "type"))) ||
                            (kind == "compacted" && !IsRecognizedCompaction(payload)))
                            throw new CodexMultiplexerException(unverified);
                        if (ContainsEncryptedContext(payload))
                            throw new CodexMultiplexerException("This chat contains encrypted model context whose compatibility with the selected connection cannot be verified. The original chat was kept.");
                        if (kind is ("response_item" or "compacted" or "retained_context" or "world_state") &&
                            ContainsProviderContextReference(payload, ref media))
                            throw new CodexMultiplexerException("This chat contains model context that depends on an external file or response. The original chat was kept.");
                        if (kind == "compacted" && !CanReplayCompactionLocally(payload))
                            throw new CodexMultiplexerException(unverified);
                        if (first)
                        {
                            basePosition = ReadMigrationHistoryBase(payload);
                            if (basePosition is { } parent && (parent.ThreadId == threadId || ReadGuid(payload, "forked_from_id") != parent.ThreadId))
                                throw new CodexMultiplexerException(unverified);
                            if (basePosition is not null || limit is not null || Property(record.RootElement, "ordinal").ValueKind == JsonValueKind.Number)
                                ordinal = basePosition?.EndOrdinal ?? 0;
                        }
                        if (ordinal is { } expected)
                        {
                            if (ReadMigrationInt64(record.RootElement, "ordinal") != expected || expected == long.MaxValue)
                                throw new CodexMultiplexerException(unverified);
                            ordinal = expected + 1;
                        }
                        if (kind is "response_item" or "compacted" or "retained_context" or "world_state")
                        {
                            hash.AppendData(Encoding.UTF8.GetBytes(kind));
                            hash.AppendData(Encoding.UTF8.GetBytes(payload.GetRawText()));
                            hash.AppendData("\0"u8);
                            hasModelRecords = true;
                        }
                        first = false;
                        consumed += line.Length + 1;
                        pending = pending.Slice(pending.GetPosition(1, newline));
                        examined = 0;
                    }
                    if (consumed == boundary || read.IsCompleted)
                    {
                        lines.AdvanceTo(pending.Start);
                        if (first || consumed != boundary || (limit is { } end && ordinal != end.EndOrdinal) ||
                            stream.Length != length || File.GetLastWriteTimeUtc(path) != lastWrite)
                            throw new CodexMultiplexerException(unverified);
                        return new(boundary, basePosition, hasModelRecords ? Convert.ToHexString(hash.GetHashAndReset()) : null, media);
                    }
                    if (consumed + pending.Length == boundary) throw new CodexMultiplexerException(unverified);
                    examined = pending.Length;
                    lines.AdvanceTo(pending.Start, pending.End);
                    if (examined > MaxMigrationRecordBytes) throw new CodexMultiplexerException(unverified);
                }
            }
            finally { await lines.CompleteAsync().ConfigureAwait(false); }
        }
    }

    private static MigrationHistoryBase? ReadMigrationHistoryBase(JsonElement session)
    {
        var value = Property(session, "history_base");
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (ReadGuid(value, "thread_id") is not { } threadId ||
            ReadMigrationInt64(value, "end_ordinal_exclusive") is not (> 0 and var ordinal) ||
            ReadMigrationInt64(value, "end_byte_offset") is not (> 0 and var offset))
            throw new CodexMultiplexerException(UnverifiedMigrationContext);
        return new(threadId, ordinal, offset);
    }

    private static long? ReadMigrationInt64(JsonElement node, string field) =>
        Property(node, field) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var result) ? result : null;

    private static bool IsRecognizedMigrationRecord(string? kind) => kind is
        "session_meta" or "response_item" or "compacted" or "turn_context" or "event_msg" or "token_usage_record" or
        "world_state" or "retained_context" or "security_risk_score" or "realtime_item" or "inter_agent_communication" or
        "inter_agent_communication_metadata";

    private static bool IsRecognizedCompaction(JsonElement payload)
    {
        var history = Property(payload, "replacement_history");
        return ReadString(payload, "message") is not null && (history.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
            (history.ValueKind == JsonValueKind.Array && history.EnumerateArray().All(item => !string.IsNullOrEmpty(ReadString(item, "type")))));
    }

    private static bool CanReplayCompactionLocally(JsonElement payload)
    {
        var responseId = Property(payload, "compaction_response_id");
        if (responseId.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return true;

        // Native local compaction records its response ID as provenance. Replay reads the saved
        // replacement items, not that response. Admit only the materialized local-summary shape.
        var history = Property(payload, "replacement_history");
        var summary = ReadString(payload, "message");
        var metadata = Property(payload, "replacement_history_metadata");
        if (responseId.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(responseId.GetString()) ||
            string.IsNullOrWhiteSpace(summary) || history.ValueKind != JsonValueKind.Array || history.GetArrayLength() == 0 ||
            (metadata.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
                (metadata.ValueKind != JsonValueKind.Array || metadata.GetArrayLength() != history.GetArrayLength()))) return false;

        var foundSummary = false;
        foreach (var item in history.EnumerateArray())
        {
            var role = ReadString(item, "role");
            var content = Property(item, "content");
            if (ReadString(item, "type") != "message" || role is not ("developer" or "system" or "user" or "assistant") ||
                content.ValueKind != JsonValueKind.Array || content.GetArrayLength() == 0) return false;
            foreach (var part in content.EnumerateArray())
            {
                if (ReadString(part, "type") is not ("input_text" or "output_text") || ReadString(part, "text") is not { } text)
                    return false;
                foundSummary |= role == "user" && text.Contains(summary, StringComparison.Ordinal);
            }
        }
        return foundSummary;
    }

    private static bool ContainsEncryptedContext(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(property =>
            (property.Name is "encrypted_content" or "encrypted_function_args" && property.Value.ValueKind != JsonValueKind.Null) ||
            ContainsEncryptedContext(property.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(ContainsEncryptedContext),
        _ => false,
    };

    private static bool ContainsProviderContextReference(JsonElement value, ref MigrationMedia media)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var type = ReadString(value, "type");
                if (type == "item_reference" || Property(value, "previous_response_id").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                    return true;
                if (type is "input_image" or "input_audio")
                {
                    media |= type == "input_image" ? MigrationMedia.Image : MigrationMedia.Audio;
                    var uri = ReadString(value, type == "input_image" ? "image_url" : "audio_url");
                    return Property(value, "file_id").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
                        uri is null || !uri.StartsWith(type == "input_image" ? "data:image/" : "data:audio/", StringComparison.OrdinalIgnoreCase);
                }
                foreach (var property in value.EnumerateObject())
                    if (ContainsProviderContextReference(property.Value, ref media)) return true;
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    if (ContainsProviderContextReference(item, ref media)) return true;
                break;
        }
        return false;
    }

    private static async Task RequireTargetMediaSupportAsync(Worker target, string model, MigrationMedia media, CancellationToken token)
    {
        if (media == MigrationMedia.None) return;

        const string unsupported = "The target model's support for the media in this chat could not be verified. The original chat was kept.";
        IReadOnlyList<CodexNativeModel> models;
        try
        {
            using var control = await CodexVerifiedNativeWorker.OpenControlAsync(target.Native, token).ConfigureAwait(false);
            models = await CodexNativeModelView.ReadAsync(control, target.ProviderId, includeHidden: true, token,
                maximumPages: 8).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not CodexMultiplexerException && IsManagedFailure(error))
        {
            throw new CodexMultiplexerException(unsupported);
        }

        if (models.Where(row => row.Model == model).ToArray() is not [var selected] ||
            ((media & MigrationMedia.Image) != 0 && selected.InputModalities?.Contains("image", StringComparer.Ordinal) != true) ||
            ((media & MigrationMedia.Audio) != 0 && selected.InputModalities?.Contains("audio", StringComparer.Ordinal) != true))
            throw new CodexMultiplexerException(unsupported);
    }
}

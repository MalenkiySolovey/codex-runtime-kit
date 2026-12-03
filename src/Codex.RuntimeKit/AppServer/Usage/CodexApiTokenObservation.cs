using System.Text;
using System.Text.Json;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Lifecycle;

namespace Codex.RuntimeKit.AppServer.Usage;

/// <summary>Token counts reported by Codex. Cache and reasoning counts can overlap the input or output total.</summary>
public readonly record struct CodexApiTokenCounts(long Total, long Input, long CachedInput, long? CacheWriteInput,
    long Output, long ReasoningOutput)
{
    public bool IsEmpty => Total == 0 && Input == 0 && CachedInput == 0 && CacheWriteInput is null or 0 &&
        Output == 0 && ReasoningOutput == 0;

    public bool TrySubtract(CodexApiTokenCounts previous, out CodexApiTokenCounts difference)
    {
        difference = default;
        if (Total < previous.Total || Input < previous.Input || CachedInput < previous.CachedInput ||
            CacheWriteInput < previous.CacheWriteInput || Output < previous.Output || ReasoningOutput < previous.ReasoningOutput)
        {
            return false;
        }

        difference = new(Total - previous.Total, Input - previous.Input, CachedInput - previous.CachedInput,
            CacheWriteInput - previous.CacheWriteInput, Output - previous.Output, ReasoningOutput - previous.ReasoningOutput);
        return true;
    }

    internal static bool TryRead(JsonElement value, out CodexApiTokenCounts counts)
    {
        counts = default;
        if (value.ValueKind != JsonValueKind.Object ||
            !TryCount(value, "totalTokens", out var total) || !TryCount(value, "inputTokens", out var input) ||
            !TryCount(value, "cachedInputTokens", out var cached) || !TryCount(value, "outputTokens", out var output) ||
            !TryCount(value, "reasoningOutputTokens", out var reasoning)) return false;

        long? written = null;
        if (value.TryGetProperty("cacheWriteInputTokens", out _))
        {
            if (!TryCount(value, "cacheWriteInputTokens", out var count)) return false;
            written = count;
        }

        counts = new(total, input, cached, written, output, reasoning);
        return true;
    }

    private static bool TryCount(JsonElement value, string name, out long count)
    {
        count = 0;
        return value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number &&
            item.TryGetInt64(out count) && count >= 0;
    }
}

/// <summary>Usage delivered during a verified API execution, bound to the immutable worker and turn lease.</summary>
public sealed record CodexApiTokenObservation(Guid ProfileId, Guid CredentialReference, string CredentialRevision,
    string ProfileRevision, Guid LogicalThreadId, Guid NativeThreadId, string TurnId, Guid ExecutionId, Guid WorkerId,
    DateTimeOffset ObservedAt, CodexApiTokenCounts Total, CodexApiTokenCounts Last)
{
    internal static CodexApiTokenObservation? Read(CodexTurnBinding binding, Guid executionId, string turnId,
        JsonElement parameters, DateTimeOffset observedAt)
    {
        var thread = binding.Thread;
        var revision = binding.Revision;
        if (revision.CatalogPath is null || thread.ProfileId != revision.ProfileId || executionId == Guid.Empty ||
            turnId.Length is 0 or > 128 || parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("tokenUsage", out var usage) || usage.ValueKind != JsonValueKind.Object ||
            !usage.TryGetProperty("total", out var totalValue) || !CodexApiTokenCounts.TryRead(totalValue, out var total) ||
            !usage.TryGetProperty("last", out var lastValue) || !CodexApiTokenCounts.TryRead(lastValue, out var last) ||
            !total.TrySubtract(last, out _)) return null;

        var safeTurn = Guid.TryParse(turnId, out var nativeTurn) ? nativeTurn.ToString("D") :
            CodexProfileRevisionStore.Hash(Encoding.UTF8.GetBytes(turnId));
        return new(thread.ProfileId, revision.CredentialReference, revision.CredentialRevision, revision.RevisionId,
            thread.LogicalThreadId ?? thread.ThreadId, thread.ThreadId, safeTurn, executionId, binding.WorkerId,
            observedAt, total, last);
    }
}

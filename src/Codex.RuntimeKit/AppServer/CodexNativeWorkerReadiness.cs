using System.Text.Json;
using Codex.RuntimeKit.Lifecycle;

namespace Codex.RuntimeKit.AppServer;

public enum CodexNativeWorkerReadiness
{
    Idle,
    Busy,
    Unverified,
}

/// <summary>Checks native thread and queue state for an owned, single-profile worker.</summary>
public static class CodexNativeWorkerIdleProbe
{
    /// <summary>
    /// Call while holding the admission gate for this worker and after its outstanding requests have settled.
    /// The result applies only while that gate is held.
    /// </summary>
    public static Task<CodexNativeWorkerReadiness> ProbeAsync(ICodexAppServerRequests worker,
        CodexThreadBindings bindings, Guid profileId, CancellationToken cancellationToken = default) =>
        ProbeAsync(worker, bindings, profileId, cancellationToken, durableWorkspace: null);

    internal static async Task<CodexNativeWorkerReadiness> ProbeAsync(ICodexAppServerRequests worker,
        CodexThreadBindings bindings, Guid profileId, CancellationToken cancellationToken, CodexManagedWorkspace? durableWorkspace,
        bool verifyGoals = false)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(bindings);
        if (profileId == Guid.Empty) throw new ArgumentException("A bound connection is required.", nameof(profileId));

        var visitedCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        try
        {
            do
            {
                var loaded = await worker.RequestAsync("thread/loaded/list", new { cursor, limit = 100 },
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                foreach (var id in loaded.GetProperty("data").EnumerateArray())
                {
                    var threadId = id.GetGuid();
                    bindings.Resolve(threadId, profileId);

                    var state = await worker.RequestAsync("thread/read", new { threadId, includeTurns = false },
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    var thread = state.GetProperty("thread");
                    if (thread.GetProperty("id").GetGuid() != threadId) return CodexNativeWorkerReadiness.Unverified;
                    var status = thread.GetProperty("status").GetProperty("type").GetString();
                    if (status == "active") return CodexNativeWorkerReadiness.Busy;
                    if (status != "idle") return CodexNativeWorkerReadiness.Unverified;
                    if (durableWorkspace is not null && (!thread.TryGetProperty("path", out var rollout) ||
                        rollout.GetString() is not { } path || !File.Exists(durableWorkspace.ResolveRolloutPath(path))))
                    {
                        return CodexNativeWorkerReadiness.Unverified;
                    }

                    var queue = await worker.RequestAsync("thread/queue/list", new { threadId, limit = 1 },
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (queue.GetProperty("data").GetArrayLength() != 0 ||
                        queue.TryGetProperty("nextCursor", out var more) && more.ValueKind != JsonValueKind.Null)
                    {
                        return CodexNativeWorkerReadiness.Busy;
                    }

                    if (verifyGoals)
                    {
                        var result = await worker.RequestAsync("thread/goal/get", new { threadId },
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        var goal = result.GetProperty("goal");
                        if (goal.ValueKind == JsonValueKind.Null) continue;
                        if (!goal.TryGetProperty("threadId", out var goalThread) || goalThread.GetGuid() != threadId)
                            return CodexNativeWorkerReadiness.Unverified;
                        var goalStatus = goal.GetProperty("status").GetString();
                        if (goalStatus == "active") return CodexNativeWorkerReadiness.Busy;
                        if (goalStatus is not ("paused" or "blocked" or "usageLimited" or "budgetLimited" or "complete"))
                            return CodexNativeWorkerReadiness.Unverified;
                    }
                }

                cursor = loaded.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
                if (cursor is not null && (!visitedCursors.Add(cursor) || visitedCursors.Count > 100))
                    return CodexNativeWorkerReadiness.Unverified;
            }
            while (cursor is not null);
        }
        catch (CodexAppServerRpcException exception) when (verifyGoals && exception.Message == "goals feature is disabled")
        {
            return await ProbeAsync(worker, bindings, profileId, cancellationToken, durableWorkspace).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or FormatException or KeyNotFoundException or JsonException or TimeoutException or CodexAppServerProtocolException)
        {
            return CodexNativeWorkerReadiness.Unverified;
        }

        return CodexNativeWorkerReadiness.Idle;
    }
}

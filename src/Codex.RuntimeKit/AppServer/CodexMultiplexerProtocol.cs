using System.Text.Json;
using System.Text.Json.Nodes;

namespace Codex.RuntimeKit.AppServer;

internal enum CodexRpcScope
{
    Unsupported,
    Workspace,
    ProjectWrite,
    Profile,
    NewThread,
    ThreadRead,
    Thread,
    StartTurn,
    ActiveTurn,
    ScheduledWork,
}

// Classifies methods shared by the explicitly matched managed Desktop builds.
internal static class CodexMultiplexerProtocol
{
    internal const string NativeVersion = "0.171.0-alpha.13.2";
    internal const string ThreadSettingsUpdated = "thread/settings/updated";

    public static CodexRpcScope Classify(string method) => method switch
    {
        "project/create" or "project/import" or "project/update" or "project/move" or
            "project/delete" or "thread/metadata/update" => CodexRpcScope.ProjectWrite,
        "thread/list" or "thread/loaded/list" or "project/list" or "project/read" or "threadSection/list" or
            "skills/list" or "hooks/list" or "windowsSandbox/readiness" => CodexRpcScope.Workspace,
        "model/list" or "modelProvider/list" or "modelProvider/capabilities/read" or
            "account/read" or "account/gatewayOAuth/read" or "getAuthStatus" or "account/rateLimits/read" or "account/usage/read" or
            "config/read" or "configRequirements/read" or "permissionProfile/list" or
            "experimentalFeature/list" or "collaborationMode/list" or "mcpServerStatus/list" or
            "plugin/list" or "plugin/installed" or "plugin/read" or "app/list" or "app/installed" =>
            CodexRpcScope.Profile,
        "thread/start" => CodexRpcScope.NewThread,
        "thread/read" or "thread/turns/list" or "thread/items/list" or "thread/items/read" or "thread/attachment/list" => CodexRpcScope.ThreadRead,
        "thread/resume" or "thread/unsubscribe" or "thread/archive" or "thread/unarchive" or "thread/name/set" or
            "thread/readState/update" or "thread/settings/update" or "thread/queue/list" or "thread/goal/get" =>
            CodexRpcScope.Thread,
        "turn/start" or "review/start" or "thread/compact/start" => CodexRpcScope.StartTurn,
        "turn/steer" or "turn/interrupt" => CodexRpcScope.ActiveTurn,
        "thread/queue/add" or "thread/queue/update" or "thread/queue/delete" or "thread/queue/reorder" or
            "thread/queue/start" or "thread/goal/set" or "thread/goal/clear" => CodexRpcScope.ScheduledWork,
        _ => CodexRpcScope.Unsupported,
    };

    public static bool IsThreadNotification(string method) => method is
        "error" or "thread/started" or "thread/status/changed" or "thread/readState/changed" or
        "thread/archived" or "thread/unarchived" or "thread/closed" or "thread/name/updated" or
        "thread/goal/updated" or "thread/goal/cleared" or "thread/queue/changed" or ThreadSettingsUpdated or
        "thread/tokenUsage/updated" or "turn/started" or "turn/completed" or "turn/diff/updated" or "turn/plan/updated" or
        "item/started" or "item/completed" or "item/agentMessage/delta" or "item/plan/delta" or
        "item/commandExecution/outputDelta" or "item/commandExecution/terminalInteraction" or
        "item/fileChange/outputDelta" or "item/fileChange/patchUpdated" or "item/mcpToolCall/progress" or
        "item/reasoning/summaryTextDelta" or "item/reasoning/summaryPartAdded" or "item/reasoning/textDelta" or
        "item/autoApprovalReview/started" or "item/autoApprovalReview/completed" or "thread/compacted" or
        "model/rerouted" or "model/verification" or "model/safetyBuffering/updated" or
        "turn/moderationMetadata" or "hook/started" or "hook/completed" or "guardianWarning";

    public static bool IsInteractiveRequest(string method) => method is
        "item/commandExecution/requestApproval" or "item/fileChange/requestApproval" or
        "item/tool/requestUserInput" or "item/permissions/requestApproval" or
        "mcpServer/elicitation/request" or "item/tool/call";

    public static bool IsStoredThreadRead(string method) =>
        Classify(method) == CodexRpcScope.ThreadRead || method is "thread/goal/get" or "thread/queue/list";

    internal static JsonElement ReplacementSettings(Guid thread, JsonElement resume)
    {
        var mode = Property(resume, "collaborationMode");
        var selection = Property(mode, "settings");
        var effort = Property(resume, "reasoningEffort");
        var modeEffort = Property(selection, "reasoning_effort");
        if (ReadThreadId(resume) != thread || ReadString(resume, "model") is not { Length: > 0 } model ||
            ReadString(resume, "modelProvider") is not { Length: > 0 } ||
            ReadString(resume, "cwd") is not { Length: > 0 } ||
            ReadString(resume, "approvalsReviewer") is not { Length: > 0 } ||
            Property(resume, "approvalPolicy").ValueKind is not (JsonValueKind.String or JsonValueKind.Object) ||
            Property(resume, "sandbox").ValueKind != JsonValueKind.Object ||
            ReadString(mode, "mode") is not ("default" or "plan") || ReadString(selection, "model") != model ||
            effort.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String) ||
            modeEffort.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String) ||
            ReadString(selection, "reasoning_effort") != ReadString(resume, "reasoningEffort"))
            throw new CodexMultiplexerException("The target App Server did not confirm consistent composer settings.");

        // Resume on the migration socket is invisible to an already open composer. Project only the
        // settings that the target actually returned, using the qualified Desktop notification shape.
        var settings = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var name in new[] { "model", "modelProvider", "cwd", "approvalPolicy", "approvalsReviewer", "collaborationMode",
            "activePermissionProfile", "disabledPluginIds", "multiAgentMode", "serviceTier" })
            if (Property(resume, name) is { ValueKind: not JsonValueKind.Undefined } value) settings.Add(name, value);
        settings.Add("sandboxPolicy", Property(resume, "sandbox"));
        if (effort.ValueKind != JsonValueKind.Undefined) settings.Add("effort", effort);
        return JsonSerializer.SerializeToElement(new { method = ThreadSettingsUpdated, @params = new { threadId = thread, threadSettings = settings } });
    }

    public static JsonObject PrepareParameters(string method, JsonElement parameters)
    {
        var result = parameters.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => new JsonObject(),
            JsonValueKind.Object => JsonNode.Parse(parameters.GetRawText())!.AsObject(),
            _ => throw new CodexMultiplexerException("Expected an App Server parameter object."),
        };
        if (method == "thread/list" && result["modelProviders"] is null) result["modelProviders"] = new JsonArray();
        if (method is "getAuthStatus" or "account/read") result["refreshToken"] = false;
        if (method == "getAuthStatus") result["includeToken"] = false;
        if (method == "thread/start" && Property(parameters, "allowProviderModelFallback").ValueKind == JsonValueKind.True)
            throw new CodexMultiplexerException("Cross-provider model fallback is outside the verified connection.");
        if (method == "review/start" && ReadString(parameters, "delivery") is not (null or "inline"))
            throw new CodexMultiplexerException("Only a review in its bound thread is supported.");
        return result;
    }

    public static JsonElement Property(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    public static string? ReadString(JsonElement obj, string name) =>
        Property(obj, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public static Guid? ReadThreadId(JsonElement parameters) =>
        ReadGuid(parameters, "threadId") ?? ReadGuid(Property(parameters, "thread"), "id");

    public static Guid? ReadGuid(JsonElement obj, string name) =>
        Property(obj, name) is { ValueKind: JsonValueKind.String } value && value.TryGetGuid(out var id) && id != Guid.Empty
            ? id : null;

    public static string? RequestKey(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.String when id.GetString() is { Length: <= 256 } value => "s:" + value,
        JsonValueKind.Number when id.TryGetInt64(out var number) =>
            "n:" + number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };

    public static JsonElement Error(JsonElement id, string message) =>
        JsonSerializer.SerializeToElement(new { id, error = new { code = -32600, message } });

    public static JsonElement WithId(JsonElement frame, JsonElement id)
    {
        var message = JsonNode.Parse(frame.GetRawText())!.AsObject();
        message["id"] = JsonNode.Parse(id.GetRawText());
        return JsonSerializer.SerializeToElement(message);
    }

    public static bool IsTerminal(JsonElement turn) => ReadString(turn, "status") is "completed" or "interrupted" or "failed";

    public static JsonElement RedactCredentialFields(string method, JsonElement envelope)
    {
        if (Property(envelope, "result").ValueKind != JsonValueKind.Object) return envelope;
        var frame = JsonNode.Parse(envelope.GetRawText())!;
        var result = frame["result"]!.AsObject();
        if (method == "getAuthStatus")
            result.Remove("authToken");
        else
        {
            RedactConfig(result["config"]);
            if (result["layers"] is JsonArray layers)
                foreach (var layer in layers) RedactConfig(layer?["config"]);
        }
        return JsonSerializer.SerializeToElement(frame);
    }

    private static void RedactConfig(JsonNode? node)
    {
        if (node is not JsonObject config) return;
        if (config["model_providers"] is JsonObject providers)
        {
            foreach (var provider in providers.Select(entry => entry.Value).OfType<JsonObject>())
            {
                provider.Remove("auth");
                provider.Remove("http_headers");
                provider.Remove("env_http_headers");
                provider.Remove("env_key");
                provider.Remove("experimental_bearer_token");
            }
        }
        if (config["mcp_servers"] is JsonObject servers)
        {
            foreach (var server in servers.Select(entry => entry.Value).OfType<JsonObject>())
            {
                server.Remove("env");
                server.Remove("http_headers");
                server.Remove("env_http_headers");
                server.Remove("bearer_token_env_var");
            }
        }
    }
}

/// <summary>Managed App Server admission failed, or a dispatched operation has an uncertain outcome.</summary>
public sealed class CodexMultiplexerException(string message, bool outcomeUncertain = false) : InvalidOperationException(message)
{
    public bool OutcomeUncertain { get; } = outcomeUncertain;
}

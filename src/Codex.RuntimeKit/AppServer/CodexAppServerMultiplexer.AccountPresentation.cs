using System.Text.Json;
using Codex.RuntimeKit.Configuration;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    private const string StaleAccountView = "The account view changed. Read the current profile.";

    internal static bool IsInternalDesktopAuthRead(string method, JsonElement id, JsonElement parameters)
    {
        return method == "getAuthStatus" && HasInternalRequestId(id, "desktop-auth:") &&
            Property(parameters, "includeToken").ValueKind == JsonValueKind.True;
    }

    // The December host's workspace discovery sends {} alongside account/read. Editor reads omit params.
    private static bool IsInternalDesktopRoutingRequirementsRead(string method, JsonElement id, JsonElement parameters) =>
        method == "configRequirements/read" && HasInternalRequestId(id, "configRequirements/read:") &&
        parameters.ValueKind == JsonValueKind.Object && !parameters.EnumerateObject().MoveNext();

    private static bool HasInternalRequestId(JsonElement id, string prefix) =>
        id.ValueKind == JsonValueKind.String && id.GetString() is { } key && key.StartsWith(prefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(key.AsSpan(prefix.Length), "D", out var identity) && identity != Guid.Empty;

    private sealed record DesktopAccountPublication(long Revision, ProfileEntry? Entry, Worker? Worker);

    private bool IsCurrentAccountPublication(DesktopAccountPublication scope)
    {
        if (Volatile.Read(ref _accountViewRevision) != scope.Revision) return false;
        if (scope.Worker is not { } worker) return true; // Includes the credential-free workspace reader.
        return scope.Entry is { } entry && ReferenceEquals(Volatile.Read(ref entry.Worker), worker) &&
            worker.IsConnected && !worker.AuthorizationRejected &&
            entry.RevisionStatus is { State: not CodexProfileRevisionState.BindingChanged, Applied: var applied } &&
            applied.RevisionId == worker.Revision.RevisionId &&
            Volatile.Read(ref _accountViewRevision) == scope.Revision;
    }

    private void PublishAccount(Worker worker, JsonElement frame, string method)
    {
        var view = GetDesktopView();
        if (view.DefaultProfile != worker.Revision.ProfileId ||
            !_profiles.TryGetValue(view.DefaultProfile, out var entry) ||
            !ReferenceEquals(Volatile.Read(ref entry.Worker), worker) || entry.Profile.BindAuthorizationAsync is null) return;
        Volatile.Read(ref _desktop)?.PublishAccount(frame, method, new(view.AccountRevision, entry, worker));
    }

    private static bool IsVerifiedAccountNotification(string method, JsonElement parameters) => method switch
    {
        "account/updated" => Property(parameters, "authMode") is { ValueKind: JsonValueKind.Null } ||
            ReadString(parameters, "authMode") is "chatgpt" or "chatgptAuthTokens" ?
            parameters.EnumerateObject().All(field => field.Name switch
            {
                "authMode" or "planType" => IsOptionalString(field.Value),
                "reason" => field.Value.ValueKind == JsonValueKind.Null || field.Value.ValueEquals("workspaceRoutingReady") ||
                    field.Value.ValueEquals("unknown"),
                _ => false,
            }) : false,
        "account/rateLimits/updated" => IsRateLimitSnapshot(Property(parameters, "rateLimits")) &&
            parameters.EnumerateObject().All(property => property.Name == "rateLimits"),
        _ => false,
    };

    // This is the installed worker's typed notification, not a raw response from a provider.
    private static bool IsRateLimitSnapshot(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().All(field => field.Name switch
        {
            "limitId" or "limitName" or "normalModelSlug" or "planType" or "rateLimitReachedType" => IsOptionalString(field.Value),
            "primary" or "secondary" => IsOptionalObject(field.Value, window => window.Name switch
            {
                "usedPercent" => IsInteger(window.Value, allowNull: false),
                "windowDurationMins" or "resetsAt" => IsInteger(window.Value),
                _ => false,
            }),
            "credits" => IsOptionalObject(field.Value, credit => credit.Name switch
            {
                "hasCredits" or "unlimited" => credit.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "balance" => IsOptionalString(credit.Value),
                _ => false,
            }),
            "individualLimit" => IsOptionalObject(field.Value, limit => limit.Name switch
            {
                "limit" or "used" => limit.Value.ValueKind == JsonValueKind.String,
                "remainingPercent" or "resetsAt" => IsInteger(limit.Value, allowNull: false),
                _ => false,
            }),
            "spendControlReached" => field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null,
            _ => false,
        });

    private static bool IsOptionalObject(JsonElement value, Func<JsonProperty, bool> accepts) =>
        value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Object && value.EnumerateObject().All(accepts);

    private static bool IsOptionalString(JsonElement value) => value.ValueKind == JsonValueKind.Null ||
        value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 256;

    private static bool IsInteger(JsonElement value, bool allowNull = true) =>
        allowNull && value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _);
}

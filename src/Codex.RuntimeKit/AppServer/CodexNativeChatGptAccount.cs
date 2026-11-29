using System.Text.Json;

namespace Codex.RuntimeKit.AppServer;

/// <summary>Binds a verified saved workspace credential to an owned, ephemeral native worker.</summary>
public static class CodexNativeChatGptAccount
{
    internal const string RefreshMethod = "account/chatgptAuthTokens/refresh";
    internal const string RejectedMessage = "The bound ChatGPT authorization needs to be renewed before starting another execution.";
    private const string ChatGptBackend = "https://chatgpt.com/backend-api";
    private const string GovernmentChatGptBackend = "https://gov.chatgpt.com/backend-api";

    /// <summary>
    /// The host verifies the vault identity and credential revision before calling this method.
    /// The worker must use Codex's ephemeral credential store.
    /// </summary>
    public static async Task BindAsync(ICodexAppServerRequests worker, ReadOnlyMemory<byte> authorization,
        string accountId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        string token;
        try
        {
            using var document = JsonDocument.Parse(authorization);
            var tokens = document.RootElement.GetProperty("tokens");
            if (!tokens.GetProperty("account_id").ValueEquals(accountId) ||
                tokens.GetProperty("access_token").GetString() is not { Length: > 0 } accessToken)
            {
                throw new UnauthorizedAccessException("The stored Codex authorization does not belong to the bound workspace.");
            }

            token = accessToken;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException("The stored Codex authorization is incomplete.");
        }

        var effective = await worker.RequestAsync("config/read", new { includeLayers = false },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var config = effective.GetProperty("config");
        if (!config.TryGetProperty("cli_auth_credentials_store", out var store) || !store.ValueEquals("ephemeral") ||
            config.TryGetProperty("model_provider", out var provider) && provider.ValueKind != JsonValueKind.Null && !provider.ValueEquals("openai") ||
            config.TryGetProperty("model_catalog_json", out var catalog) && catalog.ValueKind != JsonValueKind.Null)
        {
            throw new UnauthorizedAccessException("The owned worker must confirm ephemeral native ChatGPT authorization.");
        }

        if (!IsOfficialEndpoint(config, "chatgpt_base_url", ChatGptBackend, GovernmentChatGptBackend) ||
            !IsOfficialEndpoint(config, "openai_base_url", "https://api.openai.com/v1", ChatGptBackend + "/codex", GovernmentChatGptBackend + "/codex") ||
            config.TryGetProperty("model_providers", out var providers) && providers.ValueKind == JsonValueKind.Object && providers.TryGetProperty("openai", out _))
        {
            throw new UnauthorizedAccessException("The owned worker has a non-native ChatGPT authorization endpoint.");
        }

        var login = await worker.RequestAsync("account/login/start", new
        {
            type = "chatgptAuthTokens",
            accessToken = token,
            chatgptAccountId = accountId,
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!login.TryGetProperty("type", out var loginType) || !loginType.ValueEquals("chatgptAuthTokens"))
            throw new UnauthorizedAccessException("The native App Server did not accept the bound authorization.");

        var view = await worker.RequestAsync("account/read", new { refreshToken = false },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!view.TryGetProperty("account", out var account) || account.ValueKind != JsonValueKind.Object ||
            !account.GetProperty("type").ValueEquals("chatgpt") ||
            !view.TryGetProperty("workspaceRouting", out var routing) || routing.ValueKind != JsonValueKind.Object ||
            !routing.GetProperty("chatgptAccountId").ValueEquals(accountId))
        {
            throw new UnauthorizedAccessException("The native App Server did not confirm the bound ChatGPT workspace.");
        }
    }

    private static bool IsOfficialEndpoint(JsonElement config, string key, params string[] endpoints) =>
        !config.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null ||
        value.ValueKind == JsonValueKind.String && endpoints.Any(endpoint => value.ValueEquals(endpoint) || value.ValueEquals(endpoint + "/"));

    internal static byte[] RejectRefresh(JsonElement id) =>
        JsonSerializer.SerializeToUtf8Bytes(new { id, error = new { code = -32600, message = RejectedMessage } });
}

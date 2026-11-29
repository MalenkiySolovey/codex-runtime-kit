using System.Text.Json;
using Codex.RuntimeKit.AppServer;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexNativeChatGptAccountTests
{
    [Fact]
    public async Task TheOwnedWorkerConfirmsTheWorkspaceAfterEphemeralBinding()
    {
        var worker = new NativeAccountRequests("example-workspace");
        await CodexNativeChatGptAccount.BindAsync(worker, Authorization("example-workspace"), "example-workspace");
        Assert.Equal(new[] { "config/read", "account/login/start", "account/read" }, worker.Methods);
    }

    [Fact]
    public async Task ALocalMismatchNeverSendsTheStoredAuthorization()
    {
        var worker = new NativeAccountRequests("another-workspace");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CodexNativeChatGptAccount.BindAsync(worker, Authorization("another-workspace"), "example-workspace"));
        Assert.Empty(worker.Methods);
    }

    [Fact]
    public async Task AFileCredentialStoreNeverReceivesTheStoredAuthorization()
    {
        var worker = new NativeAccountRequests("example-workspace", "file");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CodexNativeChatGptAccount.BindAsync(worker, Authorization("example-workspace"), "example-workspace"));
        Assert.Equal(new[] { "config/read" }, worker.Methods);
    }

    [Fact]
    public async Task ADifferentNativeWorkspaceIsRejected()
    {
        var worker = new NativeAccountRequests("another-workspace");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CodexNativeChatGptAccount.BindAsync(worker, Authorization("example-workspace"), "example-workspace"));
    }

    private static byte[] Authorization(string workspace) =>
        JsonSerializer.SerializeToUtf8Bytes(new { tokens = new { account_id = workspace, access_token = "synthetic" } });

    private sealed class NativeAccountRequests(string workspace, string credentialStore = "ephemeral") : ICodexAppServerRequests
    {
        public List<string> Methods { get; } = [];

        public Task<JsonElement> RequestAsync(string method, object? parameters = null, TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            Methods.Add(method);
            if (method == "config/read")
            {
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    config = new { cli_auth_credentials_store = credentialStore },
                }));
            }

            if (method == "account/login/start")
            {
                var login = JsonSerializer.SerializeToElement(parameters);
                Assert.Equal("chatgptAuthTokens", login.GetProperty("type").GetString());
                Assert.Equal("example-workspace", login.GetProperty("chatgptAccountId").GetString());
                return Task.FromResult(JsonSerializer.SerializeToElement(new { type = "chatgptAuthTokens" }));
            }

            Assert.Equal("account/read", method);
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                account = new { type = "chatgpt" },
                workspaceRouting = new { chatgptAccountId = workspace },
            }));
        }
    }
}

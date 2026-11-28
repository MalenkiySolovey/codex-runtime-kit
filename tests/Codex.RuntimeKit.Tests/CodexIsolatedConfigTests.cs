using Codex.RuntimeKit.Configuration;
using Xunit;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexIsolatedConfigTests
{
    [Fact]
    public void CredentialCommandRendersOpaqueReferencesWithoutEnvironmentDelivery()
    {
        var provider = new CodexIsolatedProviderRoute("local", "Local", "http://127.0.0.1:1234/v1", "responses", string.Empty)
        {
            CredentialCommand = new CodexCredentialCommand(@"C:\App Path\Broker.exe", ["--reference", "opaque\"id"], 1234),
        };
        var config = CodexIsolatedConfig.Render(new CodexIsolatedConfig("synthetic-model", provider));

        Assert.Contains("[model_providers.local.auth]", config);
        Assert.Contains("command = \"C:\\\\App Path\\\\Broker.exe\"", config);
        Assert.Contains("args = [\"--reference\", \"opaque\\\"id\"]", config);
        Assert.Contains("timeout_ms = 1234", config);
        Assert.DoesNotContain("env_key", config);
    }

    [Fact]
    public void ExistingEnvironmentCredentialRouteIsStillSupported()
    {
        var provider = new CodexIsolatedProviderRoute("local", "Local", "http://127.0.0.1:1234/v1", "responses", "SYNTHETIC_KEY");
        var config = CodexIsolatedConfig.Render(new CodexIsolatedConfig("synthetic-model", provider));
        Assert.Contains("env_key = \"SYNTHETIC_KEY\"", config);
        Assert.DoesNotContain(".auth]", config);

        var ambiguous = provider with { CredentialCommand = new CodexCredentialCommand("broker.exe", []) };
        Assert.Throws<ArgumentException>(() => CodexIsolatedConfig.Render(new CodexIsolatedConfig("synthetic-model", ambiguous)));
    }
}

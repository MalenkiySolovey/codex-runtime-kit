using System.Text;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Tests.TestSupport;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexProfileDefaultsTests
{
    [Fact]
    public void EditsOnlyTheAllowedTopLevelValuesAndPreservesTrivia()
    {
        const string source = """
            # user default
            model = "previous" # important
            model_context_window = 20000

            [desktop]
            enabled-reasoning-efforts = ["high", "max"]
            """;
        var result = CodexProfileDefaults.Edit(source, new Dictionary<string, string>
        {
            ["model"] = "current",
            ["model_reasoning_effort"] = "max",
        });
        Assert.Contains("model = \"current\" # important", result);
        Assert.Contains("# user default", result);
        Assert.Contains("model_context_window = 20000", result);
        Assert.Contains("enabled-reasoning-efforts = [\"high\", \"max\"]", result);
        Assert.Equal("max", CodexProfileConfiguration.ReadModelSettings(result).ReasoningEffort);
    }

    [Fact]
    public void SavesWithSourceFingerprintAndRejectsAnExternalChange()
    {
        using var root = new TemporaryDirectory();
        var profile = new CodexProfileFiles(root.Path, Guid.NewGuid(), false);
        profile.EnsureConfiguration();
        var changes = new Dictionary<string, string> { ["model"] = "fixture" };
        var before = CodexProfileRevisionStore.Hash(File.ReadAllBytes(profile.ConfigurationPath));
        File.AppendAllText(profile.ConfigurationPath, "# another editor\n", Encoding.UTF8);
        Assert.Throws<InvalidOperationException>(() => CodexProfileDefaults.Write(profile, before, changes));
        var competing = File.ReadAllText(profile.ConfigurationPath);
        Assert.Contains("# another editor", competing);
        Assert.DoesNotContain("fixture", competing);

        var saved = CodexProfileDefaults.Write(profile, CodexProfileRevisionStore.Hash(Encoding.UTF8.GetBytes(competing)), changes);
        Assert.Equal(saved, CodexProfileRevisionStore.Hash(File.ReadAllBytes(profile.ConfigurationPath)));
        Assert.Equal("fixture", CodexProfileConfiguration.ReadModelSettings(File.ReadAllText(profile.ConfigurationPath)).Model);
        Assert.Contains("# another editor", File.ReadAllText(profile.ConfigurationPath));
    }
}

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

    [Fact]
    public void LegacyImportPreservesUserValuesAndTriviaAndDoesNotReintroduceAnIntentionalRemoval()
    {
        using var root = new TemporaryDirectory();
        var profile = new CodexProfileFiles(root.Path, Guid.NewGuid(), true);
        profile.EnsureConfiguration();
        const string source = "# user file\r\n'model_context_window' = 272000 # actual preference\r\n\r\n[unrelated]\r\nkey = 'original' # kept\r\n";
        File.WriteAllText(profile.ConfigurationPath, source, Encoding.UTF8);
        var legacy = new CodexModelOverrides
        {
            ContextWindowTokens = 300000,
            AutoCompactTokenLimit = 244800,
            ReasoningEffort = CodexReasoningEffort.Low,
        };

        var result = CodexLegacyModelDefaults.Import(profile, legacy);

        Assert.True(result.CompletedNow);
        Assert.Equal(["model_context_window"], result.RetainedKeys);
        var config = File.ReadAllText(profile.ConfigurationPath);
        Assert.Contains("'model_context_window' = 272000 # actual preference", config);
        Assert.Contains("[unrelated]\r\nkey = 'original' # kept", config);
        Assert.True(File.ReadAllBytes(profile.ConfigurationPath).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Equal(new CodexProfileModelSettings(null, "low", 272000, 244800), CodexProfileConfiguration.ReadModelSettings(config));
        var receipt = Path.Combine(profile.DirectoryPath, ".legacy-model-defaults-v1.json");
        Assert.Contains("300000", File.ReadAllText(receipt));
        Assert.Contains("272000", File.ReadAllText(receipt));
        Assert.DoesNotContain("original' # kept", File.ReadAllText(receipt));

        File.WriteAllText(profile.ConfigurationPath, source);
        Assert.False(CodexLegacyModelDefaults.Import(profile, legacy).CompletedNow);
        Assert.Equal(source, File.ReadAllText(profile.ConfigurationPath));
    }

    [Fact]
    public void LegacyImportDoesNotSynthesizeAnInvalidCompactionPair()
    {
        using var root = new TemporaryDirectory();
        var profile = new CodexProfileFiles(root.Path, Guid.NewGuid(), true);
        profile.EnsureConfiguration();
        const string source = "model_context_window = 100000\n";
        File.WriteAllText(profile.ConfigurationPath, source);

        var result = CodexLegacyModelDefaults.Import(profile, new() { AutoCompactTokenLimit = 244800 });

        Assert.Equal(["model_auto_compact_token_limit"], result.RetainedKeys);
        Assert.Equal(source, File.ReadAllText(profile.ConfigurationPath));
    }

    [Fact]
    public void LegacyImportLeavesInvalidTomlAloneUntilTheUserFixesIt()
    {
        using var root = new TemporaryDirectory();
        var profile = new CodexProfileFiles(root.Path, Guid.NewGuid(), true);
        profile.EnsureConfiguration();
        const string broken = "model_context_window = [";
        File.WriteAllText(profile.ConfigurationPath, broken);

        Assert.Throws<InvalidDataException>(() => CodexLegacyModelDefaults.Import(profile, new() { ContextWindowTokens = 272000 }));
        Assert.Equal(broken, File.ReadAllText(profile.ConfigurationPath));

        File.WriteAllText(profile.ConfigurationPath, "# corrected\n");
        Assert.True(CodexLegacyModelDefaults.Import(profile, new() { ContextWindowTokens = 272000 }).CompletedNow);
    }
}

using System.Security.Cryptography;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Discovery;

namespace Codex.RuntimeKit.Desktop.Compatibility;

public enum CodexDesktopCompatibilityState
{
    Supported = 0,
    Unsupported = 1,
    Unverified = 2,
}

internal sealed record CodexManagedDesktopRecipe(string ProtocolVersion, string CliSha256, string AppArchiveSha256,
    string ManagedProfilesRuntimeEntry, string? WebviewArchiveSha256 = null, bool HasBrowserToolConfig = false,
    bool HasComposerFeatureConfig = false, bool UsesComposerScopeRegistry = false,
    bool DiscardStableComposerGuardianFlags = false, bool UsesDirectComposerScopeLookup = false,
    bool HasDesktopContextDefaults = false)
{
    private static readonly Version Baseline = new(26, 1120, 6357, 0);
    private static readonly Version PreviousSplitRenderer = new(26, 1123, 12889, 0);
    private static readonly Version NovemberStore = new(26, 1123, 13983, 0);
    private static readonly Version DecemberStore = new(26, 1201, 5006, 0);
    private static readonly Version DecemberScopeRegistryStore = new(26, 1209, 2433, 0);
    private static readonly Version DecemberStableStore = new(26, 1209, 2770, 0);
    private static readonly Version DecemberUpdatedStore = new(26, 1209, 5187, 0);
    private static readonly Version DecemberCurrentStore = new(26, 1215, 5372, 0);
    private static readonly CodexManagedDesktopRecipe BaselineRecipe = new(
        CodexMultiplexerProtocol.NativeVersion, "2A1EC3F1DD463FD30224BE4C0C67D3FE83D3D863A3D7539CCAD366952436D2AA",
        "C524092E7DF40F372081771FE2AFE1B2FDF4920C6DF014C5432B4517A5330BA0", "/assets/348410.f0081c7d18.js");
    private static readonly CodexManagedDesktopRecipe NovemberStoreRecipe = new(
        "0.173.0-alpha.4.1", "6C6B97A54DB72D435DAD217F7A428ADD2B40318F4CB077409AD1945BD7923541",
        "3242972EDAA620CCB7D50A7BD5CC6C62815D0334ADE4303808911E483AE8AED9", "/assets/348410.edd33fd3e8.js",
        "5609FFC31BE92C3FEA3193BEC625386595BDB74B84C48916C096D6EBE191C578", HasBrowserToolConfig: true);
    private static readonly CodexManagedDesktopRecipe DecemberStoreRecipe = new(
        "0.174.0-alpha.17", "C1EF067DED4F73A84D01BEF762949B2003E0D69A12D08397B362B343C199D20A",
        "3637CF86F724B539BA16B15E633E7F509426EAEF9924A9AFAE46060A4CD48094", "/assets/348410.814aad19a5.js",
        "8B134F495F406732C14870888991317C06739DF93534D17987A3DC7B5521901F", HasBrowserToolConfig: true,
        HasComposerFeatureConfig: true);
    private static readonly CodexManagedDesktopRecipe DecemberScopeRegistryStoreRecipe = new(
        "0.177.0-alpha.2.1", "583D607F3EDBD96A29623EE14758594B3108965332513B951BE53D03CD7D1F22",
        "EAD6CCB138CBE9A7146CD69323EB8A3CEF3B51784D45E708F7517FDE2084F3E9", "/assets/348410.b9b1b0bef0.js",
        "3A50FE0FAFB1E32B7A402DC33D60F5A629500AE7D3E898298FEC7018102C2ED2", HasBrowserToolConfig: true,
        HasComposerFeatureConfig: true, UsesComposerScopeRegistry: true);
    private static readonly CodexManagedDesktopRecipe DecemberStableStoreRecipe = new(
        "0.177.1", "C30054E1E11E6362F1F4F30AE50B0100CFC37FC5C5FF47A81BA541532FBBD8EF",
        "69C846B9720DB5BACFEC65E7A2E85171AC2B972BFEC9977C1FC5CCF693EC69F6", "/assets/348410.c259594015.js",
        "6DBC1C26CDF43AB72D04519807F1935386AB509BDDED4FA2F56B72831CCD03EE", HasBrowserToolConfig: true,
        HasComposerFeatureConfig: true, UsesComposerScopeRegistry: true, DiscardStableComposerGuardianFlags: true);
    private static readonly CodexManagedDesktopRecipe DecemberUpdatedStoreRecipe = new(
        "0.177.4", "1B282960B16EC4295CA060EA1DD3F7DB6825F6D4C5F030C8E63FB78AB717C418",
        "36ACCA2D6950AB55FDD3BC3ECE373D034CC931FB5EC219C0E454A41A9D9A1C27", "/assets/348410.16b721b2ab.js",
        "89BEE22FAC860B7A7787EFC288BFEC858D3CAF77169564DD3026C7862768825D", HasBrowserToolConfig: true,
        HasComposerFeatureConfig: true, UsesComposerScopeRegistry: true, DiscardStableComposerGuardianFlags: true);

    private static readonly CodexManagedDesktopRecipe DecemberCurrentStoreRecipe = new(
        "0.179.0-alpha.5.1", "EEC68E349BE489DAE916A63C8D63DED1E5ED4467D8938672F48FD8FCD3F47E57",
        "83F774A7BC1EB313BE2F8DEC21DE074DB609AB1BC94E135EEE051F835CC5F9C8", "/assets/348410.0ea93ce533.js",
        "6E35AEFC789FD237D673A0595678EF013EF811476694528D4576F9E2FD89DB09", HasBrowserToolConfig: true,
        UsesComposerScopeRegistry: true,
        UsesDirectComposerScopeLookup: true, HasDesktopContextDefaults: true);

    internal static CodexManagedDesktopRecipe? For(Version? desktopVersion)
    {
        if (desktopVersion == Baseline) return BaselineRecipe;
        if (desktopVersion == NovemberStore) return NovemberStoreRecipe;
        if (desktopVersion == DecemberStore) return DecemberStoreRecipe;
        if (desktopVersion == DecemberScopeRegistryStore) return DecemberScopeRegistryStoreRecipe;
        if (desktopVersion == DecemberStableStore) return DecemberStableStoreRecipe;
        if (desktopVersion == DecemberUpdatedStore) return DecemberUpdatedStoreRecipe;
        return desktopVersion == DecemberCurrentStore ? DecemberCurrentStoreRecipe : null;
    }

    internal static string RendererArchiveName(Version desktopVersion) =>
        desktopVersion == PreviousSplitRenderer || For(desktopVersion)?.WebviewArchiveSha256 is not null
            ? "webview.asar"
            : "app.asar";

    internal string GetVerifiedCliPath(CodexDesktopInstallation installation)
    {
        if (!new CodexDesktopDiscovery().IsVerifiedInstallation(installation))
            throw new NotSupportedException("The installed Codex Desktop identity could not be verified.");
        var executable = Path.Combine(Path.GetDirectoryName(installation.ExecutablePath)!, "resources", "codex.exe");
        CodexProfileFiles.ValidateLocalPath(executable);
        using var stream = File.OpenRead(executable);
        if (Convert.ToHexString(SHA256.HashData(stream)) != CliSha256)
            throw new NotSupportedException("The installed App Server does not match the qualified Desktop build.");
        return executable;
    }

    internal async Task<bool> VerifyArchivesAsync(CodexDesktopInstallation installation, CancellationToken token)
    {
        if (!new CodexDesktopDiscovery().IsVerifiedInstallation(installation)) return false;
        var resources = Path.Combine(Path.GetDirectoryName(installation.ExecutablePath)!, "resources");
        return await MatchesAsync("app.asar", AppArchiveSha256).ConfigureAwait(false) &&
            (WebviewArchiveSha256 is not { } expected || await MatchesAsync("webview.asar", expected).ConfigureAwait(false));

        async Task<bool> MatchesAsync(string name, string expected)
        {
            var path = Path.Combine(resources, name);
            if (!File.Exists(path)) return false;
            CodexProfileFiles.ValidateLocalPath(path);
            await using var file = File.OpenRead(path);
            return Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)) == expected;
        }
    }
}

public sealed record CodexDesktopCompatibilityRule(
    Version MinimumVersion,
    Version MaximumVersion,
    string RendererContractId,
    bool RendererContractVerified);

public sealed record CodexDesktopCompatibilityResult(
    CodexDesktopCompatibilityState State,
    string DiagnosticCode);

/// <summary>Explicit build compatibility rules; unknown builds never inherit support from nearby versions.</summary>
public sealed class CodexDesktopCompatibilityMatrix
{
    private readonly IReadOnlyList<CodexDesktopCompatibilityRule> _rules;

    public CodexDesktopCompatibilityMatrix(IEnumerable<CodexDesktopCompatibilityRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _rules = rules.ToArray();
        if (_rules.Any(rule => rule.MinimumVersion is null || rule.MaximumVersion is null ||
                               rule.MinimumVersion > rule.MaximumVersion ||
                               string.IsNullOrWhiteSpace(rule.RendererContractId)))
        {
            throw new ArgumentException("Desktop compatibility rules are invalid.", nameof(rules));
        }

        var sorted = _rules.OrderBy(rule => rule.MinimumVersion).ToArray();
        for (var index = 1; index < sorted.Length; index++)
        {
            if (sorted[index - 1].MaximumVersion >= sorted[index].MinimumVersion)
            {
                throw new ArgumentException("Desktop compatibility rules must not overlap.", nameof(rules));
            }
        }
    }

    public CodexDesktopCompatibilityResult Evaluate(Version? version)
    {
        if (version is null)
        {
            return new(CodexDesktopCompatibilityState.Unverified, "desktop.compatibility.version-missing");
        }

        var rule = _rules.SingleOrDefault(item => version >= item.MinimumVersion && version <= item.MaximumVersion);
        if (rule is null)
        {
            return new(CodexDesktopCompatibilityState.Unverified, "desktop.compatibility.version-unverified");
        }

        return rule.RendererContractVerified
            ? new(CodexDesktopCompatibilityState.Supported, "desktop.compatibility.supported")
            : new(CodexDesktopCompatibilityState.Unsupported, "desktop.compatibility.anchor-unverified");
    }
}

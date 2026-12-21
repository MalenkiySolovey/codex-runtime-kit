using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Compatibility;
using Codex.RuntimeKit.Desktop.DebugTransport;
using Codex.RuntimeKit.Desktop.Discovery;
using Codex.RuntimeKit.Desktop.Lifecycle;
using Codex.RuntimeKit.Lifecycle;
using Codex.RuntimeKit.Tests.TestSupport;
using Xunit;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexDesktopLifecycleTests
{
    private static readonly CodexDesktopPackageIdentity Identity = new(
        "OpenAI.Codex",
        "OpenAI.Codex_2p2nqsd0c76g0",
        "CN=50BDFD77-8903-4850-9FFE-6E8522F64D5B",
        "App");

    [Fact]
    public void RegisteredActivation_RequiresAnExactStoreAlias()
    {
        using var temp = new TemporaryDirectory();
        var installation = CreateInstallation(temp.Path);
        var data = AliasFor(installation.ExecutablePath, installation.ApplicationUserModelId);
        Assert.True(CodexDesktopRegisteredActivation.MatchesAlias(data, installation));
        Assert.False(CodexDesktopRegisteredActivation.MatchesAlias(data.AsSpan(0, data.Length - 2), installation));
        Assert.False(CodexDesktopRegisteredActivation.MatchesAlias(
            AliasFor(Path.Combine(temp.Path, "unrelated.exe"), installation.ApplicationUserModelId), installation));
        Assert.False(CodexDesktopRegisteredActivation.MatchesAlias(
            AliasFor(installation.ExecutablePath, installation.PackageFamilyName + "!Other"), installation));

        byte[] AliasFor(string executable, string application)
        {
            var fields = Encoding.Unicode.GetBytes($"{installation.PackageFamilyName}\0{application}\0{executable}\00\0");
            var buffer = new byte[12 + fields.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, 0x8000001B);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), (ushort)(buffer.Length - 8));
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), 3);
            fields.CopyTo(buffer, 12);
            return buffer;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DesktopProfileStart_PreservesStoreRedirectionAndIsolatedOverrides(bool useElectronProfileOverride)
    {
        using var temp = new TemporaryDirectory();
        var profile = Path.Combine(temp.Path, "Codex", "web", "Codex");
        var start = new ProcessStartInfo();
        start.Environment["CODEX_ELECTRON_USER_DATA_PATH"] = Path.Combine(temp.Path, "inherited");

        CodexDesktopManagedLauncher.ConfigureProfileStart(start, profile, enableLoopbackDebugging: true,
            useElectronProfileOverride);

        Assert.Equal(["--user-data-dir=" + profile, "--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0"],
            start.ArgumentList);
        Assert.Equal(useElectronProfileOverride, start.Environment.TryGetValue("CODEX_ELECTRON_USER_DATA_PATH", out var configured));
        if (useElectronProfileOverride) Assert.Equal(profile, configured);
    }

    [Fact]
    public async Task ManagedLaunch_RequiresConsentBeforeInspectingOrStarting()
    {
        using var temp = new TemporaryDirectory();
        var installation = CreateInstallation(temp.Path);
        var inventory = new FakeProcessInventory { Result = new(true, false) };
        var starter = new FakeProcessStarter();
        var launcher = new CodexDesktopManagedLauncher(CreateDiscovery(temp.Path), inventory, starter);

        var result = await launcher.StartAsync(new CodexDesktopManagedLaunchRequest(installation, false));

        Assert.Equal(CodexDesktopLifecycleState.ConsentRequired, result.State);
        Assert.Equal(0, inventory.CallCount);
        Assert.Equal(0, starter.CallCount);
    }

    [Fact]
    public async Task ManagedLaunch_RefusesAnExistingOrUnverifiableOfficialInstance()
    {
        using var temp = new TemporaryDirectory();
        var installation = CreateInstallation(temp.Path);
        var existingInventory = new FakeProcessInventory { Result = new(true, true) };
        var starter = new FakeProcessStarter();
        var launcher = new CodexDesktopManagedLauncher(CreateDiscovery(temp.Path), existingInventory, starter);

        var existing = await launcher.StartAsync(new CodexDesktopManagedLaunchRequest(installation, true));
        existingInventory.Result = new(false, false);
        var unknown = await launcher.StartAsync(new CodexDesktopManagedLaunchRequest(installation, true));

        Assert.Equal(CodexDesktopLifecycleState.ExistingInstance, existing.State);
        Assert.Equal("desktop.lifecycle.existing-instance-requires-user-action", existing.DiagnosticCode);
        Assert.Equal(CodexDesktopLifecycleState.ProcessInventoryUnavailable, unknown.State);
        Assert.Equal(0, starter.CallCount);
    }

    [Fact]
    public async Task ManagedLaunch_AllowsAnAdditionalIsolatedInstanceOnlyWithExplicitConsent()
    {
        using var temp = new TemporaryDirectory();
        var installation = CreateInstallation(temp.Path);
        var inventory = new FakeProcessInventory { Result = new(true, true) };
        var starter = new FakeProcessStarter();
        var launcher = new CodexDesktopManagedLauncher(CreateDiscovery(temp.Path), inventory, starter);

        var result = await launcher.StartAsync(new CodexDesktopManagedLaunchRequest(
            installation,
            UserConsentGranted: true,
            ManagedProfileRoot: temp.Path,
            AllowConcurrentIsolatedInstance: true));

        Assert.Equal(CodexDesktopLifecycleState.LaunchFailed, result.State);
        Assert.Equal("desktop.lifecycle.launch-failed", result.DiagnosticCode);
        Assert.Equal(1, inventory.CallCount);
        Assert.Equal(1, starter.CallCount);
        var startInfo = Assert.IsType<ProcessStartInfo>(starter.StartInfo);
        var profileArgument = Assert.Single(startInfo.ArgumentList, argument => argument.StartsWith("--user-data-dir=", StringComparison.Ordinal));
        var profile = profileArgument["--user-data-dir=".Length..];
        Assert.StartsWith(Path.GetFullPath(temp.Path), profile, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(profile, "codex-home"), startInfo.Environment["CODEX_HOME"]);
        Assert.False(Directory.Exists(profile));
    }

    [Fact]
    public async Task ManagedLaunch_RevalidatesTheSignedPackageBeforeCallingTheProcessStarter()
    {
        using var temp = new TemporaryDirectory();
        var installation = CreateInstallation(temp.Path);
        File.WriteAllText(Path.Combine(installation.InstallLocation, "AppxManifest.xml"), "<Package />");
        var inventory = new FakeProcessInventory { Result = new(true, false) };
        var starter = new FakeProcessStarter();
        var launcher = new CodexDesktopManagedLauncher(CreateDiscovery(temp.Path), inventory, starter);

        var result = await launcher.StartAsync(new CodexDesktopManagedLaunchRequest(installation, true));

        Assert.Equal(CodexDesktopLifecycleState.InstallationUnverified, result.State);
        Assert.Equal(0, inventory.CallCount);
        Assert.Equal(0, starter.CallCount);
    }

    [Fact]
    public async Task ManagedLaunch_UsesAnIsolatedCodexHomeUnderTheConfiguredStorageRoot()
    {
        using var temp = new TemporaryDirectory();
        var installation = CreateInstallation(temp.Path);
        var inventory = new FakeProcessInventory { Result = new(true, false) };
        var starter = new FakeProcessStarter();
        var launcher = new CodexDesktopManagedLauncher(CreateDiscovery(temp.Path), inventory, starter);

        var result = await launcher.StartAsync(new CodexDesktopManagedLaunchRequest(installation, true, temp.Path));

        Assert.Equal(CodexDesktopLifecycleState.LaunchFailed, result.State);
        Assert.Equal("desktop.lifecycle.launch-failed", result.DiagnosticCode);
        var startInfo = Assert.IsType<ProcessStartInfo>(starter.StartInfo);
        var profileArgument = Assert.Single(startInfo.ArgumentList, argument => argument.StartsWith("--user-data-dir=", StringComparison.Ordinal));
        var profile = profileArgument["--user-data-dir=".Length..];
        Assert.StartsWith(Path.GetFullPath(temp.Path), profile, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(profile, "codex-home"), startInfo.Environment["CODEX_HOME"]);
        Assert.False(Directory.Exists(profile));
    }

    [Fact]
    public void ManagedLaunch_ProcessImageVerificationRequiresTheExpectedExecutablePath()
    {
        using var process = Process.GetCurrentProcess();
        var actualExecutablePath = process.MainModule?.FileName;
        Assert.False(string.IsNullOrWhiteSpace(actualExecutablePath));

        Assert.True(CodexDesktopManagedLauncher.HasExpectedExecutable(process, actualExecutablePath!));
        Assert.False(CodexDesktopManagedLauncher.HasExpectedExecutable(process, Path.Combine(Path.GetTempPath(), "ChatGPT.exe")));
    }

    [Theory]
    [InlineData("26.1117.4957.0")]
    [InlineData("26.1120.6357.0")]
    [InlineData("26.1123.12889.0")]
    [InlineData("26.1123.13983.0")]
    [InlineData("26.1201.5006.0")]
    [InlineData("26.1209.5187.0")]
    public void ParentLifetime_ReplacesOnlyTheOwnedSupervisorOnTheVerifiedBuild(string build)
    {
        var version = Version.Parse(build);
        var installation = new CodexDesktopInstallation(
            "OpenAI.Codex", "OpenAI.Codex_2p2nqsd0c76g0", "synthetic", "synthetic",
            "ChatGPT.exe", version);
        var start = new ProcessStartInfo { FileName = installation.ExecutablePath };
        start.Environment["CODEX_ELECTRON_DEV_PARENT_PID"] = "1";
        start.Environment["CODEX_ELECTRON_DEV_WEBVIEW_PID"] = "2";

        var configured = CodexDesktopParentLifetime.ConfigureLaunch(start, installation, 1234);

        Assert.Equal(OperatingSystem.IsWindows(), configured);
        Assert.False(start.Environment.ContainsKey("CODEX_ELECTRON_DEV_WEBVIEW_PID"));
        Assert.Equal(configured, start.Environment.TryGetValue("CODEX_ELECTRON_DEV_PARENT_PID", out var parentId));
        if (configured)
        {
            Assert.Equal("1234", parentId);
        }

        var unverifiedBuild = installation with
        {
            Version = new Version(version.Major, version.Minor, version.Build + 1, version.Revision),
        };
        Assert.False(CodexDesktopParentLifetime.ConfigureLaunch(start, unverifiedBuild, 1234));
        Assert.False(start.Environment.ContainsKey("CODEX_ELECTRON_DEV_PARENT_PID"));
    }

    [Fact]
    public void ParentLifetimeQualification_DoesNotQualifyManagedTransport()
    {
        var installation = new CodexDesktopInstallation(
            "OpenAI.Codex", "OpenAI.Codex_2p2nqsd0c76g0", "synthetic", "synthetic", "ChatGPT.exe", new Version(26, 1123, 12889, 0));

        Assert.Equal(OperatingSystem.IsWindows(), CodexDesktopParentLifetime.IsSupported(installation));
        Assert.False(CodexManagedDesktopBackend.Supports(installation));
    }

    [Fact]
    public async Task ManagedTransportRejectsUnverifiedHostArchivesBeforeOpeningTheWorkspace()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TemporaryDirectory();
        var installation = CreateInstallation(temp.Path, "26.1209.2770.0");
        var resources = Path.Combine(Path.GetDirectoryName(installation.ExecutablePath)!, "resources");
        Directory.CreateDirectory(resources);
        File.WriteAllText(Path.Combine(resources, "app.asar"), "fixture archive with the wrong hash");
        var workspace = new CodexManagedWorkspace(Path.Combine(temp.Path, "shared-workspace"));
        var store = new CodexProfileRevisionStore(Path.Combine(temp.Path, "revisions"), Path.Combine(temp.Path, "catalogs"),
            new TestConfigFileSystem());

        var failure = await Assert.ThrowsAsync<NotSupportedException>(() => CodexManagedDesktopBackend.StartMultiplexerAsync(
            installation, workspace, store, Array.Empty<CodexMultiplexerRegistration>(), defaultProfileId: null,
            temp.Path, Path.Combine(temp.Path, "workers")));

        Assert.Contains("Desktop archives", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(workspace.RootDirectory));
    }

    [Fact]
    public async Task ArchiveVerificationRequiresBothPinnedArchivesOnSplitBuilds()
    {
        using var temp = new TemporaryDirectory();
        var installation = CreateInstallation(temp.Path, "26.1209.2770.0");
        var resources = Path.Combine(Path.GetDirectoryName(installation.ExecutablePath)!, "resources");
        Directory.CreateDirectory(resources);
        var host = Path.Combine(resources, "app.asar");
        var webview = Path.Combine(resources, "webview.asar");
        File.WriteAllBytes(host, "host"u8.ToArray());
        var recipe = CodexManagedDesktopRecipe.For(installation.Version)! with
        {
            AppArchiveSha256 = Convert.ToHexString(SHA256.HashData("host"u8)),
            WebviewArchiveSha256 = Convert.ToHexString(SHA256.HashData("renderer"u8)),
        };

        Assert.False(await recipe.VerifyArchivesAsync(installation, CancellationToken.None));
        File.WriteAllBytes(webview, "renderer"u8.ToArray());
        Assert.True(await recipe.VerifyArchivesAsync(installation, CancellationToken.None));
        File.WriteAllBytes(host, "wrong host"u8.ToArray());
        Assert.False(await recipe.VerifyArchivesAsync(installation, CancellationToken.None));
    }

    [Theory]
    [InlineData("26.1120.6357.0", "app.asar", "/assets/348410.f0081c7d18.js")]
    [InlineData("26.1123.12889.0", "webview.asar", null)]
    [InlineData("26.1123.13983.0", "webview.asar", "/assets/348410.edd33fd3e8.js")]
    [InlineData("26.1123.13984.0", "app.asar", null)]
    [InlineData("26.1201.5006.0", "webview.asar", "/assets/348410.814aad19a5.js")]
    [InlineData("26.1201.5007.0", "app.asar", null)]
    [InlineData("26.1209.5187.0", "webview.asar", "/assets/348410.16b721b2ab.js")]
    [InlineData("26.1209.5188.0", "app.asar", null)]
    [InlineData("26.1212.5555.0", "app.asar", null)]
    [InlineData("26.1215.5372.0", "webview.asar", "/assets/348410.0ea93ce533.js")]
    [InlineData("26.1215.5373.0", "app.asar", null)]
    public void ManagedDesktopTransportRequiresAnExactBuild(string build, string archive, string? runtimeEntry)
    {
        var version = Version.Parse(build);
        var installation = new CodexDesktopInstallation(
            "OpenAI.Codex", "OpenAI.Codex_2p2nqsd0c76g0", "synthetic", "synthetic", "ChatGPT.exe", version);

        Assert.Equal(archive, CodexManagedDesktopRecipe.RendererArchiveName(version));
        var recipe = CodexManagedDesktopRecipe.For(version);
        Assert.Equal(runtimeEntry, recipe?.ManagedProfilesRuntimeEntry);
        Assert.Equal(build == "26.1215.5372.0", recipe?.UsesDirectComposerScopeLookup == true);
        if (build == "26.1215.5372.0") Assert.True(recipe!.HasBrowserToolConfig);
        Assert.Equal(build is "26.1201.5006.0" or "26.1209.5187.0", recipe?.HasComposerFeatureConfig == true);
        Assert.Equal(OperatingSystem.IsWindows() && runtimeEntry is not null, CodexManagedDesktopBackend.Supports(installation));
    }

    [Fact]
    public void ManagedLaunch_ResolvesTheActualRendererProcessFromItsUniqueProfileListener()
    {
        using var temp = new TemporaryDirectory();
        File.WriteAllLines(Path.Combine(temp.Path, "DevToolsActivePort"), ["9222", "/devtools/browser/synthetic"]);
        using var current = Process.GetCurrentProcess();
        var executable = current.MainModule?.FileName;
        Assert.False(string.IsNullOrWhiteSpace(executable));

        var resolved = CodexDesktopManagedLauncher.TryResolveManagedProfileProcess(
            temp.Path,
            executable!,
            new FixedListenerOwnerResolver(current.Id),
            out var process);

        using (process)
        {
            Assert.True(resolved);
            Assert.Equal(current.Id, process?.Id);
        }
    }

    [Fact]
    public void ManagedLaunch_RejectsAProfileListenerOwnedByANonmatchingExecutable()
    {
        using var temp = new TemporaryDirectory();
        File.WriteAllLines(Path.Combine(temp.Path, "DevToolsActivePort"), ["9222", "/devtools/browser/synthetic"]);
        using var current = Process.GetCurrentProcess();

        var resolved = CodexDesktopManagedLauncher.TryResolveManagedProfileProcess(
            temp.Path,
            Path.Combine(Path.GetTempPath(), "unrelated.exe"),
            new FixedListenerOwnerResolver(current.Id),
            out var process);

        Assert.False(resolved);
        Assert.Null(process);
    }

    [Fact]
    public void DebugEndpoint_CanResolveAProfileWithoutTheShortLivedStarterSession()
    {
        using var temp = new TemporaryDirectory();
        File.WriteAllLines(Path.Combine(temp.Path, "DevToolsActivePort"), ["9222", "/devtools/browser/synthetic"]);
        using var current = Process.GetCurrentProcess();
        var executable = current.MainModule?.FileName;
        Assert.False(string.IsNullOrWhiteSpace(executable));

        var resolved = CodexDesktopDebugEndpoint.TryReadManagedProfile(
            temp.Path,
            executable!,
            new FixedListenerOwnerResolver(current.Id, executable),
            out var endpoint,
            out var diagnostic);

        Assert.True(resolved);
        Assert.Equal("desktop.cdp.endpoint-verified", diagnostic);
        Assert.Equal(current.Id, endpoint?.ProcessId);
        Assert.Equal(9222, endpoint?.Port);
    }

    [Fact]
    public void DebugEndpoint_RejectsAProfileWithTheWrongExecutableImage()
    {
        using var temp = new TemporaryDirectory();
        File.WriteAllLines(Path.Combine(temp.Path, "DevToolsActivePort"), ["9222", "/devtools/browser/synthetic"]);
        using var current = Process.GetCurrentProcess();
        var executable = current.MainModule?.FileName;

        var resolved = CodexDesktopDebugEndpoint.TryReadManagedProfile(
            temp.Path,
            Path.Combine(Path.GetTempPath(), "unrelated.exe"),
            new FixedListenerOwnerResolver(current.Id, executable),
            out var endpoint,
            out var diagnostic);

        Assert.False(resolved);
        Assert.Null(endpoint);
        Assert.Equal("desktop.cdp.executable-mismatch", diagnostic);
    }

    [Fact]
    public void ProcessInventory_RecognizesOnlyTheExpectedPackageFamilyAndExecutable()
    {
        using var temp = new TemporaryDirectory();
        var installation = CreateInstallation(temp.Path);
        var olderPackagePath = Path.Combine(
            temp.Path,
            "OpenAI.Codex_26.1100.1000.0_x64__2p2nqsd0c76g0",
            "app",
            "ChatGPT.exe");

        var empty = WindowsCodexDesktopProcessInventory.ClassifyProcessPaths([], installation);
        var official = WindowsCodexDesktopProcessInventory.ClassifyProcessPaths([olderPackagePath], installation);
        var unrelated = WindowsCodexDesktopProcessInventory.ClassifyProcessPaths([Path.Combine(temp.Path, "ChatGPT.exe")], installation);
        var unknown = WindowsCodexDesktopProcessInventory.ClassifyProcessPaths([null], installation);

        Assert.Equal(new CodexDesktopProcessInventoryResult(true, false), empty);
        Assert.Equal(new CodexDesktopProcessInventoryResult(true, true), official);
        Assert.Equal(new CodexDesktopProcessInventoryResult(false, false), unrelated);
        Assert.Equal(new CodexDesktopProcessInventoryResult(false, false), unknown);
    }

    private static CodexDesktopDiscovery CreateDiscovery(string root) => new(new CodexDesktopDiscoveryOptions
    {
        WindowsAppsRoot = root,
        PackageIdentities = [Identity],
    });

    private static CodexDesktopInstallation CreateInstallation(string root, string version = "26.1117.3838.0")
    {
        var packageRoot = Path.Combine(root, $"OpenAI.Codex_{version}_x64__2p2nqsd0c76g0");
        var executablePath = Path.Combine(packageRoot, "app", "ChatGPT.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(executablePath)!);
        File.WriteAllText(executablePath, "synthetic executable");
        File.WriteAllText(Path.Combine(packageRoot, "AppxManifest.xml"), $$"""
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
              <Identity Name="OpenAI.Codex" Publisher="CN=50BDFD77-8903-4850-9FFE-6E8522F64D5B" Version="{{version}}" />
              <Applications><Application Id="App" Executable="app/ChatGPT.exe" /></Applications>
            </Package>
            """);
        var result = CreateDiscovery(root).Discover();
        return Assert.IsType<CodexDesktopInstallation>(result.Installation);
    }

    private sealed class FakeProcessInventory : ICodexDesktopProcessInventory
    {
        public CodexDesktopProcessInventoryResult Result { get; set; } = new(true, false);
        public int CallCount { get; private set; }

        public CodexDesktopProcessInventoryResult Inspect(CodexDesktopInstallation installation)
        {
            CallCount++;
            return Result;
        }
    }

    private sealed class FakeProcessStarter : ICodexDesktopProcessStarter
    {
        public int CallCount { get; private set; }
        public ProcessStartInfo? StartInfo { get; private set; }

        public Process? Start(ProcessStartInfo startInfo)
        {
            CallCount++;
            StartInfo = startInfo;
            return null;
        }
    }

    private sealed class FixedListenerOwnerResolver(int processId, string? executablePath = null) : ICodexDesktopListenerOwnerResolver
    {
        public int? GetLoopbackListenerOwnerProcessId(int port) => port == 9222 ? processId : null;
        public bool ProcessExecutableMatches(int processId, string expectedExecutablePath) =>
            executablePath is not null && string.Equals(executablePath, expectedExecutablePath, StringComparison.OrdinalIgnoreCase);
    }
}

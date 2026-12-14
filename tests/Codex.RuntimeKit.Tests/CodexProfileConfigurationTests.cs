using System.Text.Json;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Lifecycle;
using Codex.RuntimeKit.Tests.TestSupport;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexProfileConfigurationTests
{
    [Fact]
    public void OfficialProfilesKeepIndependentEditableTomlAndNativeCatalog()
    {
        using var directory = new TemporaryDirectory();
        var profiles = Enumerable.Range(1, 3)
            .Select(_ => new CodexProfileFiles(directory.Path, Guid.NewGuid(), hasApiCatalog: false)).ToArray();
        const string original = "# Keep this comment\nmodel = 'native-model'\nmodel_context_window = 16384\n";
        foreach (var profile in profiles) profile.EnsureConfiguration();
        File.WriteAllText(profiles[0].ConfigurationPath, original);
        profiles[0].EnsureConfiguration();

        var effective = CodexProfileConfiguration.Compose(profiles[0], File.ReadAllText(profiles[0].ConfigurationPath), new(null));
        Assert.Equal(original, File.ReadAllText(profiles[0].ConfigurationPath));
        Assert.Equal(3, profiles.Select(profile => profile.ConfigurationPath).Distinct().Count());
        Assert.Null(profiles[0].CatalogPath);
        Assert.DoesNotContain("model_catalog_json", effective);
        Assert.Equal(new("native-model", null, 16384, null), CodexProfileConfiguration.ReadModelSettings(effective));
        Assert.Throws<InvalidDataException>(() => CodexProfileConfiguration.Compose(profiles[0],
            "model_catalog_json = 'unrelated.json'", new(null)));
    }

    [Theory]
    [InlineData("model_provider = 'untrusted'")]
    [InlineData("[model_providers.route]\nbase_url = 'https://example.test/v1'")]
    [InlineData("approval_policy = 'never'")]
    [InlineData("model = [")]
    [InlineData("model = false")]
    [InlineData("model_context_window = 0")]
    public void UntrustedOrInvalidProfileLayersAreRejected(string source)
    {
        using var directory = new TemporaryDirectory();
        var profile = new CodexProfileFiles(directory.Path, Guid.NewGuid(), hasApiCatalog: false);
        Assert.Throws<InvalidDataException>(() => CodexProfileConfiguration.Compose(profile, source, new(null)));
    }

    [Fact]
    public void ApiTransportTomlOverridesOnlyTheBoundProvidersTimingSettings()
    {
        using var directory = new TemporaryDirectory();
        var profile = new CodexProfileFiles(directory.Path, Guid.NewGuid(), hasApiCatalog: true);
        profile.EnsureConfiguration();
        var startup = TransportFixture(profile);
        var source = File.ReadAllText(profile.ConfigurationPath) + """

            [model_providers.fixture]
            request_max_retries = 0
            stream_max_retries = 4
            stream_idle_timeout_ms = 12000
            websocket_connect_timeout_ms = 3000
            """;

        var effective = CodexProfileConfiguration.Compose(profile, source, startup);
        var route = CodexProfileConfiguration.ReadProviderDefinition(effective, "fixture");

        Assert.Equal(0, route.GetProperty("request_max_retries").GetInt32());
        Assert.Equal(4, route.GetProperty("stream_max_retries").GetInt32());
        Assert.Equal(12000, route.GetProperty("stream_idle_timeout_ms").GetInt32());
        Assert.Equal(3000, route.GetProperty("websocket_connect_timeout_ms").GetInt32());
        Assert.Equal("https://example.test/v1", route.GetProperty("base_url").GetString());
        Assert.Equal("--fixture", route.GetProperty("auth").GetProperty("args")[0].GetString());
    }

    [Theory]
    [InlineData("[model_providers.other]\nrequest_max_retries = 1")]
    [InlineData("[model_providers.fixture]\nrequest_max_retries = -1")]
    [InlineData("[model_providers.fixture]\nstream_idle_timeout_ms = '12000'")]
    [InlineData("[model_providers.fixture]\nbase_url = 'https://other.test/v1'")]
    [InlineData("[model_providers.fixture.auth]\ncommand = 'other'")]
    [InlineData("[model_providers.fixture.http_headers]\nAuthorization = 'fixture'")]
    [InlineData("[model_providers.fixture]\nsupports_websockets = true")]
    public void ApiTransportTomlCannotChangeRouteIdentityOrCapabilities(string transport)
    {
        using var directory = new TemporaryDirectory();
        var profile = new CodexProfileFiles(directory.Path, Guid.NewGuid(), hasApiCatalog: true);
        profile.EnsureConfiguration();
        var source = File.ReadAllText(profile.ConfigurationPath) + "\n" + transport;
        Assert.Throws<InvalidDataException>(() => CodexProfileConfiguration.Compose(profile, source, TransportFixture(profile)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NumericTransportMigrationKeepsExistingTomlAndDoesNotReplayRemovedSettings(bool hasExistingTable)
    {
        using var directory = new TemporaryDirectory();
        var profile = new CodexProfileFiles(directory.Path, Guid.NewGuid(), hasApiCatalog: true);
        profile.EnsureConfiguration();
        var initial = File.ReadAllText(profile.ConfigurationPath);
        if (hasExistingTable)
            initial += "\n[model_providers.'fixture'] # Keep this comment\nrequest_max_retries = 0 # User value\n";
        File.WriteAllText(profile.ConfigurationPath, initial);

        var result = CodexLegacyModelDefaults.ImportTransport(profile, "fixture", 2, 4, 12000, null);
        Assert.True(result.CompletedNow);
        Assert.Equal(hasExistingTable ? new[] { "request_max_retries" } : Array.Empty<string>(), result.RetainedKeys);
        var migrated = File.ReadAllText(profile.ConfigurationPath);
        if (hasExistingTable) Assert.Contains("request_max_retries = 0 # User value", migrated);
        var startup = TransportFixture(profile) with { Provider = TransportFixture(profile).Provider! with { RequestMaxRetries = null } };
        var effective = CodexProfileConfiguration.Compose(profile, migrated, startup);
        var route = CodexProfileConfiguration.ReadProviderDefinition(effective, "fixture");
        Assert.Equal(hasExistingTable ? 0 : 2, route.GetProperty("request_max_retries").GetInt32());
        Assert.Equal(4, route.GetProperty("stream_max_retries").GetInt32());
        Assert.Equal(12000, route.GetProperty("stream_idle_timeout_ms").GetInt32());

        File.WriteAllText(profile.ConfigurationPath, initial);
        Assert.False(CodexLegacyModelDefaults.ImportTransport(profile, "fixture", 2, 4, 12000, null).CompletedNow);
        Assert.Equal(initial, File.ReadAllText(profile.ConfigurationPath));
    }

    private static CodexIsolatedConfig TransportFixture(CodexProfileFiles profile) => new(
        "fixture-model",
        new CodexIsolatedProviderRoute("fixture", "Fixture", "https://example.test/v1", "responses", string.Empty,
            RequestMaxRetries: 3)
        {
            CredentialCommand = new CodexCredentialCommand(System.IO.Path.Combine(profile.DirectoryPath, "fixture-broker"), ["--fixture"]),
        },
        CatalogPath: profile.CatalogPath);

    [Fact]
    public void ApiCatalogKeepsExactEffortsAndSeparatesNativeUltraFromWireEffort()
    {
        var model = new CodexCatalogModel("same-slug", "Synthetic", ["minimal", "max", "ultra", "future-mode"],
            "max", Ultra: new CodexUltraReasoning("v2", "max"));
        var format = CodexModelCatalog.FormatForRuntime("0.171.0-alpha.13.2");
        var entry = CodexModelCatalog.BuildEntry(model, format);
        Assert.Equal(["minimal", "max", "ultra", "future-mode"], CodexModelCatalog.GetSupportedEfforts(model, format));
        Assert.Equal("max", entry["default_reasoning_level"]);
        Assert.Equal("v2", entry["multi_agent_version"]);
        Assert.Equal("max", entry["multi_agent_reasoning_effort"]);
        Assert.DoesNotContain("web_search_tool_type", entry.Keys);
        Assert.DoesNotContain("ultra", CodexModelCatalog.GetSupportedEfforts(model with { Ultra = null }, format));
        Assert.Throws<InvalidDataException>(() => CodexModelCatalog.BuildEntry(model, CodexModelCatalogFormat.ModelInfo));
    }

    [Fact]
    public void SupportedDesktopDerivesPickerDefaultsFromTheValidatedApiCatalog()
    {
        using var directory = new TemporaryDirectory();
        var profile = new CodexProfileFiles(System.IO.Path.Combine(directory.Path, "profiles"), Guid.NewGuid(), true);
        profile.EnsureConfiguration();
        var catalogRoot = System.IO.Path.Combine(directory.Path, "catalogs");
        var publishedFolder = Directory.CreateDirectory(System.IO.Path.Combine(catalogRoot, profile.ProfileId.ToString("D"), "published"));
        var publishedPath = System.IO.Path.Combine(publishedFolder.FullName, "models.json");
        var format = CodexModelCatalogFormat.OpenReasoningModelInfo;
        var available = new CodexCatalogModel("example", "Ready", ["medium", "max", "ultra", "future-mode"], "max",
            Ultra: new("v2", "max"));
        var hidden = new CodexCatalogModel("hidden", "Hidden", ["high"], Enabled: false);
        var content = CodexModelCatalog.Serialize([CodexModelCatalog.BuildEntry(available, format), CodexModelCatalog.BuildEntry(hidden, format)], format);
        File.WriteAllText(profile.CatalogPath!, content);
        File.WriteAllText(publishedPath, content);
        var store = new CodexProfileRevisionStore(System.IO.Path.Combine(directory.Path, "runtime"), catalogRoot, new TestConfigFileSystem());
        var route = new CodexIsolatedProviderRoute("fixture", "Fixture", "https://example.test/v1", "responses", string.Empty)
        {
            CredentialCommand = new CodexCredentialCommand(System.IO.Path.Combine(directory.Path, "broker"), ["--fixture"]),
        };
        var startup = new CodexIsolatedConfig("example", route, CatalogPath: publishedPath) { DesktopVersion = new(26, 1120, 6357, 0) };
        var credential = Guid.NewGuid();
        CodexProfileRevision Prepare(CodexIsolatedConfig options) => store.Prepare(profile, options, credential,
            CodexProfileRevisionStore.Hash("auth"u8), CodexProfileRevisionStore.Hash("route"u8), CodexProfileRevisionStore.Hash("runtime"u8));

        var source = File.ReadAllText(profile.ConfigurationPath);
        var revision = Prepare(startup);
        var effective = CodexProfileConfiguration.ReadRevisionSettings(store.ReadEffectiveConfiguration(revision));
        var desktop = effective["desktop"];
        Assert.Equal(["max", "medium", "ultra"], desktop.GetProperty("enabled-reasoning-efforts").EnumerateArray().Select(effort => effort.GetString()));
        Assert.True(desktop.GetProperty("show-ultra-in-model-picker-slider").GetBoolean());
        Assert.Equal(source, File.ReadAllText(profile.ConfigurationPath));

        var unknownBuild = Prepare(startup with { DesktopVersion = new(27, 0) });
        Assert.DoesNotContain("desktop", CodexProfileConfiguration.ReadRevisionSettings(store.ReadEffectiveConfiguration(unknownBuild)).Keys);

        File.AppendAllText(profile.ConfigurationPath, "\n[desktop]\nenabled-reasoning-efforts = ['medium']\n");
        var overridden = Prepare(startup);
        var overriddenDesktop = CodexProfileConfiguration.ReadRevisionSettings(store.ReadEffectiveConfiguration(overridden))["desktop"];
        Assert.Equal("medium", Assert.Single(overriddenDesktop.GetProperty("enabled-reasoning-efforts").EnumerateArray()).GetString());
        Assert.False(overriddenDesktop.TryGetProperty("show-ultra-in-model-picker-slider", out _));
    }

    [Theory]
    [InlineData("https://example.test/v1", "--expected-revision", 4, true)]
    [InlineData("https://other.test/v1", "--expected-revision", 4, false)]
    [InlineData("https://example.test/v1", "--other-revision", 4, false)]
    [InlineData("https://example.test/v1", "--expected-revision", 1, false)]
    [InlineData("https://example.test/v1", "--expected-revision", null, false)]
    public void NativeApiReadbackConfirmsEndpointBrokerArgumentsAndTransport(string endpoint, string argument, int? retries, bool matches)
    {
        const string snapshot = """
            [model_providers.fixture]
            base_url = "https://example.test/v1"
            wire_api = "responses"
            stream_max_retries = 4
            [model_providers.fixture.auth]
            command = "fixture-broker"
            args = ["--expected-revision"]
            timeout_ms = 5000
            """;
        var config = JsonSerializer.SerializeToElement(new
        {
            model_providers = new
            {
                fixture = new
                {
                    base_url = endpoint,
                    wire_api = "responses",
                    stream_max_retries = retries,
                    requires_openai_auth = false,
                    auth = new { command = "fixture-broker", args = new[] { argument }, timeout_ms = 5000, cwd = "fixture" },
                },
            },
        });

        Assert.Equal(matches, CodexNativeProfileRefresh.MatchesApiRoute(snapshot, config, "fixture"));
    }

    [Theory]
    [InlineData("""{"input_modalities":["text","image"]}""", "image,text", true)]
    [InlineData("""{"input_modalities":["text","image"]}""", "text", false)]
    [InlineData("""{"input_modalities":["text"]}""", "text,image", false)]
    [InlineData("""{"input_modalities":["text"]}""", "", false)]
    [InlineData("""{"input_modalities":["text"]}""", null, true)]
    [InlineData("""{"input_modalities":"image"}""", "text,image", false)]
    [InlineData("""{"supports_images":true}""", "text", false)]
    [InlineData("""{"supports_images":false}""", "text,image", false)]
    [InlineData("""{"supports_images":false}""", "text", true)]
    [InlineData("{}", "text,image", true)]
    public void NativeCatalogChecksReportedModalitiesWithoutInventingLegacyFacts(string catalog, string? observed, bool matches)
    {
        using var entry = JsonDocument.Parse(catalog);
        Assert.Equal(matches, CodexNativeProfileRefresh.MatchesReportedModalities(entry.RootElement,
            observed?.Split(',', StringSplitOptions.RemoveEmptyEntries)));
    }

    [Fact]
    public async Task DesktopSessionRequirementDefersExecutionAndAllowsRevertingToTheVerifiedRevision()
    {
        var profile = Guid.NewGuid();
        var initial = new CodexProfileRevision(profile, profile, "auth", "route", "runtime", "source", "config", null, null, "config.toml", "verified");
        var desired = initial with { RevisionId = "edited" };
        var coordinator = new CodexProfileRevisionCoordinator(initial, () => desired,
            (_, _, _) => Task.FromResult(CodexProfileRevisionState.RequiresNewDesktopSession));

        await coordinator.ObserveAsync();
        Assert.Equal(CodexProfileRevisionState.RequiresNewDesktopSession, coordinator.Status.State);
        Assert.Equal(initial, coordinator.Status.Applied);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.AcquireExecutionAsync());

        desired = initial;
        using var execution = await coordinator.AcquireExecutionAsync();
        Assert.Equal(CodexProfileRevisionState.Current, coordinator.Status.State);
        Assert.Equal(initial, execution.Revision);
    }

    [Fact]
    public void NativeThreadKeepsItsOwnerAndActiveRevisionAcrossNewDefaults()
    {
        using var directory = new TemporaryDirectory();
        var workspace = new CodexManagedWorkspace(directory.Path);
        var registry = new CodexThreadBindings(workspace);
        var profile = Guid.NewGuid();
        var other = Guid.NewGuid();
        var thread = Guid.NewGuid();
        var id = Guid.NewGuid();
        var revision = new CodexProfileRevision(profile, id, "r1", "r2", "runtime", "", "", null, null, "", "applied-1");
        registry.BindNativeThread(thread, revision);
        using (var turn = registry.AcquireTurn(thread, profile, revision, "applied-1", id, Guid.NewGuid()))
        {
            var reopened = new CodexThreadBindings(workspace);
            var binding = reopened.Resolve(thread, revision);
            Assert.Equal(profile, binding.ProfileId);
            Assert.Equal(id, binding.CredentialReference);
            Assert.Equal("applied-1", binding.InitialProfileRevisionId);
            Assert.Throws<UnauthorizedAccessException>(() => reopened.Resolve(thread, other));
            Assert.Throws<UnauthorizedAccessException>(() => reopened.BindNativeThread(thread, other));
            Assert.Throws<UnauthorizedAccessException>(() => reopened.Resolve(thread, revision with { CredentialRevision = "revoked" }));
            Assert.Throws<UnauthorizedAccessException>(() => reopened.Resolve(thread, revision with { RouteRevision = "changed" }));
            Assert.Throws<IOException>(() => reopened.AcquireThreadWriter(thread, profile));
            Assert.Throws<InvalidOperationException>(() =>
                reopened.AcquireTurn(thread, profile, revision, "applied-2", id, Guid.NewGuid()));
            Assert.Equal("applied-1", turn.Binding.Revision.RevisionId);
        }

        var updated = revision with { RevisionId = "applied-2" };
        using var nextTurn = registry.AcquireTurn(thread, profile, updated, updated.RevisionId, id, Guid.NewGuid());
        Assert.Equal("applied-2", nextTurn.Binding.Revision.RevisionId);
        var ownerOnlyThread = Guid.NewGuid();
        registry.BindNativeThread(ownerOnlyThread, profile);
        Assert.Throws<UnauthorizedAccessException>(() => registry.BindNativeThread(ownerOnlyThread, updated));
        Assert.Throws<UnauthorizedAccessException>(() => registry.AcquireTurn(ownerOnlyThread, profile, updated, updated.RevisionId, id, Guid.NewGuid()));
    }

    [Fact]
    public void NativeRolloutPathRemainsCanonicalAcrossWindowsLongPathReadback()
    {
        using var directory = new TemporaryDirectory();
        var workspace = new CodexManagedWorkspace(directory.Path);
        var path = System.IO.Path.Combine(workspace.SessionsDirectory, "2026", "rollout.jsonl");
        Assert.Equal(path, workspace.ResolveRolloutPath(path));
        if (OperatingSystem.IsWindows())
            Assert.Equal(path, workspace.ResolveRolloutPath(@"\\?\" + path));
        Assert.Throws<InvalidDataException>(() => workspace.ResolveRolloutPath(path, archived: true));
        Assert.Throws<InvalidDataException>(() =>
            workspace.ResolveRolloutPath(System.IO.Path.Combine(directory.Path, "different-root", "rollout.jsonl")));
    }

    [Theory]
    [InlineData("auth.json")]
    [InlineData(".credentials.json")]
    public void SharedWorkspaceRejectsCredentialFilesBeforeStartingANativeWorker(string fileName)
    {
        using var directory = new TemporaryDirectory();
        var workspace = new CodexManagedWorkspace(System.IO.Path.Combine(directory.Path, "common"));
        Directory.CreateDirectory(workspace.RootDirectory);
        var authorizationFile = System.IO.Path.Combine(workspace.RootDirectory, fileName);
        File.WriteAllText(authorizationFile, "fixture");
        var store = new CodexProfileRevisionStore(System.IO.Path.Combine(directory.Path, "revisions"),
            System.IO.Path.Combine(directory.Path, "catalogs"), new TestConfigFileSystem());
        var revision = new CodexProfileRevision(Guid.NewGuid(), Guid.NewGuid(), "r1", "r2", "runtime", "", "", null, null, "", "applied");
        var worker = System.IO.Path.Combine(directory.Path, "worker");

        Assert.Throws<InvalidDataException>(() => workspace.PrepareWorker("codex", directory.Path, worker, store, revision));
        Assert.False(Directory.Exists(worker));
        Assert.Equal("fixture", File.ReadAllText(authorizationFile));
    }

    [Fact]
    public async Task AdmissionKeepsTheActiveRevisionUntilLeaseEndsThenRevalidatesAuthorization()
    {
        var profile = Guid.NewGuid();
        var reference = Guid.NewGuid();
        var initial = new CodexProfileRevision(profile, reference, "credential-1", "route-1", "runtime", "", "", null, null, "", "applied-1");
        var candidate = initial;
        var publications = 0;
        var coordinator = new CodexProfileRevisionCoordinator(initial, () => candidate,
            (_, _, _) =>
            {
                publications++;
                return Task.FromResult(CodexProfileRevisionState.Current);
            });

        using (var active = await coordinator.AcquireExecutionAsync())
        {
            candidate = initial with { RevisionId = "desired-2" };
            await coordinator.ObserveAsync();
            Assert.Equal(CodexProfileRevisionState.Pending, coordinator.Status.State);
            Assert.Equal(initial, active.Revision);
            Assert.Equal(0, publications);
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.AcquireExecutionAsync());
        }

        using (var next = await coordinator.AcquireExecutionAsync())
        {
            Assert.Equal(candidate, next.Revision);
            Assert.Equal(1, publications);
        }

        candidate = candidate with { CredentialRevision = "credential-2", RevisionId = "desired-3" };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => coordinator.AcquireExecutionAsync());
        Assert.Equal(CodexProfileRevisionState.BindingChanged, coordinator.Status.State);
        Assert.Equal(1, publications);
    }
}

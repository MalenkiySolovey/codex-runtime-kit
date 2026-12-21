using System.Text.Json;
using System.Text.Json.Nodes;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Compatibility;
using Codex.RuntimeKit.Desktop.Lifecycle;
using Codex.RuntimeKit.Lifecycle;
using Codex.RuntimeKit.Tests.TestSupport;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexDesktopThreadScopeTests
{
    [Fact]
    public void StableStoreComposerGuardianHintsAreDiscardedWithoutChangingWorkerPolicy()
    {
        using var directory = new TemporaryDirectory();
        var parameters = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData",
            "store-26.1209.2770-thread-start.json")))!["params"]!.AsObject();
        parameters["cwd"] = directory.Path;
        var bindings = new CodexThreadBindings(new(directory.Path));
        var revision = Revision(Guid.NewGuid());
        CodexDesktopThreadScope Scope(Version version)
        {
            var recipe = CodexManagedDesktopRecipe.For(version)!;
            return new(bindings, revision, "fixture", "api-fixture", Guid.NewGuid(), multiplexed: true,
                hasComposerFeatureConfig: recipe.HasComposerFeatureConfig,
                discardStableComposerGuardianFlags: recipe.DiscardStableComposerGuardianFlags);
        }

        const string audio = "features.guardian_audio_transcription";
        const string reconsideration = "features.guardian_denial_reconsideration";
        var frame = Request(1, "thread/start", parameters);
        using var older = Scope(new(26, 1209, 2433, 0));
        Assert.Equal(CodexDesktopThreadScope.Admission.ConfigurationOverride, older.CheckAdmission(frame, out var rejected));
        Assert.Equal(audio + ":True", rejected);

        using var stable = Scope(new(26, 1209, 2770, 0));
        Assert.True(stable.TryAdmit(frame));
        using var forwarded = JsonDocument.Parse(stable.PrepareNativeRequest(frame, JsonSerializer.SerializeToUtf8Bytes(frame)));
        var native = forwarded.RootElement.GetProperty("params");
        var config = native.GetProperty("config");
        Assert.False(config.TryGetProperty(audio, out _));
        Assert.False(config.TryGetProperty(reconsideration, out _));
        Assert.True(config.GetProperty("features.unified_image_budget").GetBoolean());
        Assert.Equal("api-fixture", native.GetProperty("model").GetString());

        var overrides = parameters["config"]!.AsObject();
        overrides[reconsideration] = new JsonObject { ["enabled"] = true };
        Assert.Equal(CodexDesktopThreadScope.Admission.ConfigurationOverride,
            stable.CheckAdmission(Request(2, "thread/start", parameters), out rejected));
        Assert.Equal(reconsideration + ":Object", rejected);
        overrides[reconsideration] = false;
        overrides["sandbox_mode"] = "danger-full-access";
        Assert.Equal(CodexDesktopThreadScope.Admission.ConfigurationOverride,
            stable.CheckAdmission(Request(3, "thread/start", parameters), out rejected));
        Assert.Equal("sandbox_mode:String", rejected);
    }

    [Fact]
    public void RejectedConfigurationReportsOnlyRecognizedKeysAndJsonKinds()
    {
        using var directory = new TemporaryDirectory();
        using var scope = new CodexDesktopThreadScope(new(new(directory.Path)), Revision(Guid.NewGuid()),
            "openai", null, Guid.NewGuid(), multiplexed: true, hasComposerFeatureConfig: true);
        static JsonElement Frame(string field) => JsonSerializer.SerializeToElement(new
        {
            id = 1,
            method = "thread/start",
            @params = new { config = new Dictionary<string, string> { [field] = "private-fixture-value" } },
        });

        Assert.Equal(CodexDesktopThreadScope.Admission.ConfigurationOverride,
            scope.CheckAdmission(Frame("windows.sandbox"), out var known));
        Assert.Equal("windows.sandbox:String", known);
        Assert.Equal(CodexDesktopThreadScope.Admission.ConfigurationOverride,
            scope.CheckAdmission(Frame("private-fixture-key"), out var unknown));
        Assert.Equal("unlisted:String", unknown);
    }

    [Fact]
    public void SharedWorkspaceAdmitsOnlyBoundThreadsAndRetainsTheActiveWriter()
    {
        using var directory = new TemporaryDirectory();
        var owner = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var bindings = new CodexThreadBindings(new(directory.Path));
        var ownerThread = Guid.NewGuid();
        var foreignThread = Guid.NewGuid();
        var revision = Revision(owner);
        bindings.BindNativeThread(ownerThread, revision);
        bindings.BindNativeThread(foreignThread, Revision(foreign));
        using var scope = new CodexDesktopThreadScope(bindings, revision, "openai", null, Guid.NewGuid());

        Assert.False(scope.TryAdmit(Request(1, "thread/resume", new { threadId = foreignThread })));
        Assert.False(scope.TryAdmit(Request(2, "thread/resume", new { threadId = ownerThread, modelProvider = "another" })));
        Assert.True(scope.TryAdmit(Request(3, "thread/list", new { })));

        var list = JsonSerializer.SerializeToElement(new { id = 3, result = new { data = new[] { new { id = ownerThread }, new { id = foreignThread } } } });
        using var response = JsonDocument.Parse(scope.InspectNativeFrame(list, JsonSerializer.SerializeToUtf8Bytes(list))!.Value);
        Assert.Equal(ownerThread, response.RootElement.GetProperty("result").GetProperty("data")[0].GetProperty("id").GetGuid());
        Assert.Single(response.RootElement.GetProperty("result").GetProperty("data").EnumerateArray());

        Assert.True(scope.TryAdmit(Request(4, "turn/start", new { threadId = ownerThread })));
        Assert.ThrowsAny<IOException>(() => bindings.AcquireThreadWriter(ownerThread, owner));
        Assert.True(scope.TryAdmit(Request(5, "turn/interrupt", new { threadId = ownerThread })));
        using var replacedCredential = new CodexDesktopThreadScope(bindings,
            revision with { CredentialRevision = "another-revision" }, "openai", null, Guid.NewGuid());
        Assert.False(replacedCredential.TryAdmit(Request(6, "thread/resume", new { threadId = ownerThread })));
        var completed = JsonSerializer.SerializeToElement(new { method = "turn/completed", @params = new { threadId = ownerThread } });
        Assert.NotNull(scope.InspectNativeFrame(completed, JsonSerializer.SerializeToUtf8Bytes(completed)));
        using var writer = bindings.AcquireThreadWriter(ownerThread, owner);
    }

    private static CodexProfileRevision Revision(Guid profileId) =>
        new(profileId, profileId, "credential", "route", "runtime", "source", "config", null, null, "config.toml", "revision");

    [Fact]
    public void ResumeFillsTheBoundDefaultAndPreservesExplicitModelSelections()
    {
        using var directory = new TemporaryDirectory();
        var owner = Guid.NewGuid();
        var thread = Guid.NewGuid();
        var bindings = new CodexThreadBindings(new(directory.Path));
        var revision = Revision(owner);
        bindings.BindNativeThread(thread, revision);
        using var scope = new CodexDesktopThreadScope(bindings, revision, "openai", "new-model", Guid.NewGuid());

        var implicitModel = Request(1, "thread/resume", new { threadId = thread });
        using var forwarded = JsonDocument.Parse(scope.PrepareNativeRequest(implicitModel, JsonSerializer.SerializeToUtf8Bytes(implicitModel)));
        Assert.Equal("new-model", forwarded.RootElement.GetProperty("params").GetProperty("model").GetString());

        var explicitModel = Request(2, "thread/resume", new { threadId = thread, model = "selected-model" });
        var payload = JsonSerializer.SerializeToUtf8Bytes(explicitModel);
        Assert.True(scope.PrepareNativeRequest(explicitModel, payload).Span.SequenceEqual(payload));
    }

    [Fact]
    public void OnlySuccessfulNativeSubscriptionsAreRestoredAfterAnIdleReplacement()
    {
        using var directory = new TemporaryDirectory();
        var revision = Revision(Guid.NewGuid());
        var thread = Guid.NewGuid();
        var bindings = new CodexThreadBindings(new(directory.Path));
        bindings.BindNativeThread(thread, revision);
        using var scope = new CodexDesktopThreadScope(bindings, revision, "openai", null, Guid.NewGuid());
        var subscriptions = new List<(Guid Id, bool Subscribed)>();
        void Observe(JsonElement frame) => scope.InspectNativeFrame(frame, JsonSerializer.SerializeToUtf8Bytes(frame),
            setSubscription: (id, subscribed) => subscriptions.Add((id, subscribed)));

        Assert.True(scope.TryAdmit(Request(1, "thread/resume", new { threadId = thread })));
        Observe(JsonSerializer.SerializeToElement(new { id = 1, result = new { thread = new { id = thread } } }));
        Assert.True(scope.TryAdmit(Request(2, "thread/unsubscribe", new { threadId = thread })));
        Observe(JsonSerializer.SerializeToElement(new { id = 2, error = new { code = -32600 } }));
        Assert.Single(subscriptions);
        Assert.True(scope.TryAdmit(Request(3, "thread/unsubscribe", new { threadId = thread })));
        Observe(JsonSerializer.SerializeToElement(new { id = 3, result = new { status = "unsubscribed" } }));

        Assert.Equal([(thread, true), (thread, false)], subscriptions);
    }

    [Fact]
    public void SuccessfulThreadSelectionsTakePrecedenceOverAChangedProfileDefault()
    {
        using var directory = new TemporaryDirectory();
        var revision = Revision(Guid.NewGuid());
        var thread = Guid.NewGuid();
        var bindings = new CodexThreadBindings(new(directory.Path));
        using var first = new CodexDesktopThreadScope(bindings, revision, "openai", "profile-model", Guid.NewGuid());
        void Observe(JsonElement frame) => first.InspectNativeFrame(frame, JsonSerializer.SerializeToUtf8Bytes(frame));

        Assert.True(first.TryAdmit(Request(1, "thread/start", new { model = "picked-model" })));
        Observe(JsonSerializer.SerializeToElement(new { id = 1, result = new { thread = new { id = thread } } }));
        Assert.True(first.TryAdmit(Request(2, "turn/start", new { threadId = thread, model = "rejected-model", effort = "max" })));
        Observe(JsonSerializer.SerializeToElement(new { id = 2, error = new { code = -32600 } }));
        Assert.Equal(new CodexDesktopThreadScope.ModelSelection("picked-model", null), first.GetSelection(thread));
        Assert.True(first.TryAdmit(Request(3, "turn/start", new { threadId = thread, effort = "high" })));
        Observe(JsonSerializer.SerializeToElement(new { id = 3, result = new { turn = new { id = Guid.NewGuid() } } }));

        using var successor = new CodexDesktopThreadScope(bindings, revision, "openai", "new-default", Guid.NewGuid());
        successor.RecordSelection(thread, first.GetSelection(thread));
        var resume = Request(4, "thread/resume", new { threadId = thread });
        using var restored = JsonDocument.Parse(successor.PrepareNativeRequest(resume, JsonSerializer.SerializeToUtf8Bytes(resume)));
        Assert.Equal("picked-model", restored.RootElement.GetProperty("params").GetProperty("model").GetString());
        Assert.Equal("high", successor.GetSelection(thread).Effort);
    }

    [Fact]
    public void StockComposerStartsWithCatalogEffortAndManagedToolPolicy()
    {
        using var directory = new TemporaryDirectory();
        var catalog = Path.Combine(directory.Path, "models.json");
        var format = CodexModelCatalogFormat.OpenReasoningModelInfo;
        var item = CodexModelCatalog.BuildEntry(new("bound-model", "Bound model", ["medium", "max"], "medium", 16000, 16000), format);
        var bytes = System.Text.Encoding.UTF8.GetBytes(CodexModelCatalog.Serialize([item], format));
        File.WriteAllBytes(catalog, bytes);
        var revision = Revision(Guid.NewGuid()) with { CatalogPath = catalog, CatalogHash = CodexProfileRevisionStore.Hash(bytes) };
        var bindings = new CodexThreadBindings(new(directory.Path));
        using var scope = new CodexDesktopThreadScope(bindings, revision, "bound-provider", "bound-model", Guid.NewGuid());
        var overrides = new Dictionary<string, object>
        {
            ["model_reasoning_effort"] = "max",
            ["mcp_servers.cua_repl"] = new { command = "renderer-tool" },
            ["apps.connector_openai_olympic.approvals_reviewer"] = "renderer-reviewer",
        };
        var start = Request(1, "thread/start", new { model = "bound-model", config = overrides });
        Assert.True(scope.TryAdmit(start));
        using var forwarded = JsonDocument.Parse(scope.PrepareNativeRequest(start, JsonSerializer.SerializeToUtf8Bytes(start)));
        var nativeConfig = forwarded.RootElement.GetProperty("params").GetProperty("config");
        Assert.Single(nativeConfig.EnumerateObject());
        Assert.Equal("max", nativeConfig.GetProperty("model_reasoning_effort").GetString());
        overrides["model_reasoning_effort"] = "ultra";
        Assert.Equal(CodexDesktopThreadScope.Admission.ModelOrEffortUnavailable,
            scope.CheckAdmission(Request(2, "thread/start", new { model = "bound-model", config = overrides })));
        overrides["model_reasoning_effort"] = "medium";
        overrides["model_provider"] = "different-provider";
        Assert.Equal(CodexDesktopThreadScope.Admission.ConfigurationOverride,
            scope.CheckAdmission(Request(3, "thread/start", new { model = "bound-model", config = overrides })));

        var threadId = Guid.NewGuid();
        bindings.BindNativeThread(threadId, revision);
        Assert.False(scope.TryAdmit(Request(4, "turn/start", new
        {
            threadId,
            model = "bound-model",
            effort = "max",
            collaborationMode = new { mode = "default", settings = new { model = "bound-model", reasoning_effort = "ultra" } },
        })));
        Assert.False(scope.TryAdmit(Request(5, "thread/settings/update", new { threadId, model = "foreign-model" })));
        Assert.False(scope.TryAdmit(Request(6, "turn/settings/update", new { threadId, effort = "medium" })));
        Assert.True(scope.TryAdmit(Request(7, "turn/start", new
        {
            threadId,
            collaborationMode = new { mode = "default", settings = new { model = "bound-model", reasoning_effort = "max" } },
        })));
        var turn = JsonSerializer.SerializeToElement(new { id = 7, result = new { turn = new { id = Guid.NewGuid() } } });
        scope.InspectNativeFrame(turn, JsonSerializer.SerializeToUtf8Bytes(turn));
        Assert.Equal(new CodexDesktopThreadScope.ModelSelection("bound-model", "max"), scope.SnapshotSelections()[threadId]);
    }

    [Fact]
    public void CurrentStoreComposerKeepsManagedToolPolicyAndHonorsConnectorOptOut()
    {
        using var directory = new TemporaryDirectory();
        var bindings = new CodexThreadBindings(new(directory.Path));
        var revision = Revision(Guid.NewGuid());
        using var current = new CodexDesktopThreadScope(bindings, revision, "bound-provider", "bound-model", Guid.NewGuid(),
            multiplexed: true, hasBrowserToolConfig: true);
        using var legacy = new CodexDesktopThreadScope(bindings, revision, "bound-provider", "bound-model", Guid.NewGuid(),
            multiplexed: true);
        var overrides = new Dictionary<string, object>
        {
            ["mcp_servers.node_repl"] = new { command = "desktop-tool", env = new { DESKTOP_PIPE = "private-pipe" } },
            ["apps.connector_openai_olympic.enabled"] = false,
            ["model_reasoning_effort"] = "medium",
        };
        var start = Request(1, "thread/start", new { model = "bound-model", config = overrides });
        Assert.False(legacy.TryAdmit(start));
        Assert.True(current.TryAdmit(start));
        using var forwarded = JsonDocument.Parse(current.PrepareNativeRequest(start, JsonSerializer.SerializeToUtf8Bytes(start)));
        var nativeConfig = forwarded.RootElement.GetProperty("params").GetProperty("config");
        Assert.False(nativeConfig.TryGetProperty("mcp_servers.node_repl", out _));
        Assert.False(nativeConfig.GetProperty("apps.connector_openai_olympic.enabled").GetBoolean());
        Assert.Equal("medium", nativeConfig.GetProperty("model_reasoning_effort").GetString());

        overrides["apps.connector_openai_olympic.enabled"] = true;
        Assert.False(current.TryAdmit(Request(2, "thread/start", new { config = overrides })));
        overrides["apps.connector_openai_olympic.enabled"] = false;
        overrides["mcp_servers.node_repl.command"] = "different-command";
        Assert.False(current.TryAdmit(Request(3, "thread/start", new { config = overrides })));
        overrides.Remove("mcp_servers.node_repl.command");
        Assert.False(current.TryAdmit(Request(4, "thread/start", new { modelProvider = "foreign-provider", config = overrides })));
    }

    [Fact]
    public void DesktopSearchConnectorAllowsOnlyNativeOptOutDuringThreadPreparation()
    {
        const string key = "apps.connector_openai_search_service.enabled";
        using var directory = new TemporaryDirectory();
        var bindings = new CodexThreadBindings(new(directory.Path));
        var revision = Revision(Guid.NewGuid());
        using var qualified = new CodexDesktopThreadScope(bindings, revision, "bound-provider", "bound-model", Guid.NewGuid(),
            multiplexed: true, hasBrowserToolConfig: true);
        using var unqualified = new CodexDesktopThreadScope(bindings, revision, "bound-provider", "bound-model", Guid.NewGuid(),
            multiplexed: true);
        var config = new Dictionary<string, object?>
        {
            ["mcp_servers.node_repl"] = new { command = "desktop-tool" },
            [key] = false,
        };
        var disable = Request(1, "thread/start", new { config });
        Assert.False(unqualified.TryAdmit(disable));
        Assert.True(qualified.TryAdmit(disable));
        using var native = JsonDocument.Parse(qualified.PrepareNativeRequest(disable, JsonSerializer.SerializeToUtf8Bytes(disable)));
        var sent = native.RootElement.GetProperty("params").GetProperty("config");
        Assert.False(sent.GetProperty(key).GetBoolean());
        Assert.False(sent.TryGetProperty("mcp_servers.node_repl", out _));

        foreach (var invalid in new object?[] { true, "false", null, 0, new { enabled = false } })
        {
            config[key] = invalid;
            Assert.Equal(CodexDesktopThreadScope.Admission.ConfigurationOverride,
                qualified.CheckAdmission(Request(2, "thread/start", new { config }), out var rejected));
            Assert.StartsWith(key + ":", rejected);
        }
        config.Remove(key);
        config["apps.connector_openai_search_service.tools"] = false;
        Assert.False(qualified.TryAdmit(Request(3, "thread/start", new { config })));
        config.Remove("apps.connector_openai_search_service.tools");
        config[key] = false;
        var threadId = Guid.NewGuid();
        bindings.BindNativeThread(threadId, revision);
        Assert.Equal(CodexDesktopThreadScope.Admission.ConfigurationOverride,
            qualified.CheckAdmission(Request(4, "turn/start", new { threadId, config })));
    }

    [Fact]
    public void QualifiedDesktopContextDefaultsDelegateOptOutButNotLegacyToolPermissions()
    {
        using var directory = new TemporaryDirectory();
        var bindings = new CodexThreadBindings(new(directory.Path));
        var revision = Revision(Guid.NewGuid());
        using var qualified = new CodexDesktopThreadScope(bindings, revision, "bound-provider", "bound-model", Guid.NewGuid(),
            multiplexed: true, hasDesktopContextDefaults: true);
        using var unqualified = new CodexDesktopThreadScope(bindings, revision, "bound-provider", "bound-model", Guid.NewGuid(),
            multiplexed: true);
        const string time = "include_environment_context_time";
        const string tools = "mcp_servers.codex_app.enabled_tools";
        var config = new Dictionary<string, object?> { [time] = false, [tools] = new[] { "fixture-tool" } };
        var start = Request(1, "thread/start", new { config });
        Assert.False(unqualified.TryAdmit(start));
        Assert.True(qualified.TryAdmit(start));
        using var request = JsonDocument.Parse(qualified.PrepareNativeRequest(start, JsonSerializer.SerializeToUtf8Bytes(start)));
        var forwarded = request.RootElement.GetProperty("params").GetProperty("config");
        Assert.False(forwarded.GetProperty(time).GetBoolean());
        Assert.False(forwarded.TryGetProperty(tools, out _));

        config[time] = true;
        Assert.False(qualified.TryAdmit(Request(2, "thread/start", new { config })));
        config[time] = false;
        config[tools] = "fixture-tool";
        Assert.False(qualified.TryAdmit(Request(3, "thread/start", new { config })));
        config.Remove(tools);
        var threadId = Guid.NewGuid();
        bindings.BindNativeThread(threadId, revision);
        Assert.False(qualified.TryAdmit(Request(4, "turn/start", new { threadId, config })));
    }

    [Fact]
    public void DecemberComposerConfigurationReplaysInOnePass()
    {
        using var directory = new TemporaryDirectory();
        using var scope = new CodexDesktopThreadScope(new(new(directory.Path)), Revision(Guid.NewGuid()),
            "stage7_fixture_a", "stage7-test-a", Guid.NewGuid(), multiplexed: true, hasBrowserToolConfig: true,
            hasComposerFeatureConfig: true);
        var fixture = Path.Combine(AppContext.BaseDirectory, "TestData", "store-26.1201.5006-thread-start.json");
        var parameters = JsonNode.Parse(File.ReadAllText(fixture))!["params"]!.AsObject();
        parameters["cwd"] = directory.Path;
        parameters["runtimeWorkspaceRoots"] = new JsonArray(JsonValue.Create(directory.Path));
        var configuration = parameters["config"]!.AsObject();
        var request = Request(1, "thread/start", parameters);
        var full = scope.CheckAdmission(request);
        var baseline = (JsonObject)parameters.DeepClone();
        baseline["config"] = new JsonObject();
        Assert.True(scope.TryAdmit(Request(2, "thread/start", baseline)));

        var rejected = new List<string>();
        var id = 2;
        foreach (var (name, value) in configuration)
        {
            baseline["config"] = new JsonObject { [name] = value?.DeepClone() };
            var admission = scope.CheckAdmission(Request(++id, "thread/start", baseline));
            if (admission != CodexDesktopThreadScope.Admission.Accepted)
                rejected.Add($"{name}={admission}");
        }

        Assert.True(full == CodexDesktopThreadScope.Admission.Accepted && rejected.Count == 0,
            $"Full request: {full}{Environment.NewLine}{string.Join(Environment.NewLine, rejected)}");

        using var native = JsonDocument.Parse(scope.PrepareNativeRequest(request, JsonSerializer.SerializeToUtf8Bytes(request)));
        var nativeParameters = native.RootElement.GetProperty("params");
        var forwarded = nativeParameters.GetProperty("config");
        Assert.Equal("medium", forwarded.GetProperty("model_reasoning_effort").GetString());
        Assert.True(forwarded.GetProperty("features.collaboration_modes").GetBoolean());
        Assert.Equal(65, forwarded.GetProperty("features.async_compaction").GetProperty("model_async_compact_threshold_percent").GetInt32());
        Assert.Equal("paginated", nativeParameters.GetProperty("historyMode").GetString());
        Assert.Equal(directory.Path, nativeParameters.GetProperty("runtimeWorkspaceRoots")[0].GetString());
        Assert.All(new[]
        {
            "mcp_servers.node_repl", "mcp_servers.cua_repl", "mcp_servers.artifact_session",
            "apps.connector_openai_pages.tools", "apps.connector_openai_olympic.approvals_reviewer",
            "features.guardianv2", "features.request_rule", "features.write_stdin_approval",
            "features.mcp_oauth_refresh_coordination", "features.untrusted_as_tool_output",
        }, name => Assert.False(forwarded.TryGetProperty(name, out _), name));
    }

    [Theory]
    [InlineData("features", "{\"guardianv2\":{\"enabled\":false}}")]
    [InlineData("features.unknown", "true")]
    [InlineData("features.collaboration_modes", "{\"allowed\":true}")]
    [InlineData("features.async_compaction", "{\"enabled\":true,\"model_async_compact_threshold_percent\":0}")]
    [InlineData("features.async_compaction", "{\"extra\":{\"model_provider\":\"foreign\"}}")]
    [InlineData("features.guardianv2.enabled", "false")]
    [InlineData("features.guardianv2", "\"off\"")]
    [InlineData("model_provider", "\"foreign\"")]
    [InlineData("model_providers.profile.base_url", "\"https://example.invalid\"")]
    [InlineData("approval_policy", "\"never\"")]
    [InlineData("sandbox_mode", "\"danger-full-access\"")]
    [InlineData("shell_environment_policy.set", "{\"UNOWNED\":\"fixture\"}")]
    [InlineData("mcp_servers.artifact_session.command", "\"foreign-command\"")]
    [InlineData("mcp_servers.artifact_session", "\"foreign-command\"")]
    [InlineData("mcp_servers.other", "{\"command\":\"foreign-command\"}")]
    public void DecemberComposerConfigDoesNotExpandProfileOverrides(string name, string json)
    {
        using var directory = new TemporaryDirectory();
        using var scope = new CodexDesktopThreadScope(new(new(directory.Path)), Revision(Guid.NewGuid()),
            "stage7_fixture_a", "stage7-test-a", Guid.NewGuid(), multiplexed: true, hasBrowserToolConfig: true,
            hasComposerFeatureConfig: true);
        var config = new JsonObject { [name] = JsonNode.Parse(json) };
        Assert.Equal(CodexDesktopThreadScope.Admission.ConfigurationOverride,
            scope.CheckAdmission(Request(1, "thread/start", new { model = "stage7-test-a", config })));
    }

    [Fact]
    public void ComposerFeaturesAreScopedToTheQualifiedDesktopAndThreadPreparation()
    {
        using var directory = new TemporaryDirectory();
        var bindings = new CodexThreadBindings(new(directory.Path));
        var revision = Revision(Guid.NewGuid());
        using var current = new CodexDesktopThreadScope(bindings, revision, "openai", null, Guid.NewGuid(),
            hasBrowserToolConfig: true, hasComposerFeatureConfig: true);
        using var previous = new CodexDesktopThreadScope(bindings, revision, "openai", null, Guid.NewGuid(),
            hasBrowserToolConfig: true);
        var config = new Dictionary<string, bool> { ["features.collaboration_modes"] = true };
        var start = Request(1, "thread/start", new { config });
        Assert.False(previous.TryAdmit(start));
        Assert.True(current.TryAdmit(start));
        var threadId = Guid.NewGuid();
        bindings.BindNativeThread(threadId, revision);
        Assert.Equal(CodexDesktopThreadScope.Admission.ConfigurationOverride,
            current.CheckAdmission(Request(2, "turn/start", new { threadId, config })));
    }

    [Fact]
    public void QualifiedComposerAcceptsTheImplicitNoReasoningDefaultOfACatalogWithoutEfforts()
    {
        using var directory = new TemporaryDirectory();
        var catalog = Path.Combine(directory.Path, "models.json");
        var format = CodexModelCatalogFormat.OpenReasoningModelInfo;
        var item = CodexModelCatalog.BuildEntry(new("stage7-test-a", "Stage 7 A", []), format);
        var bytes = System.Text.Encoding.UTF8.GetBytes(CodexModelCatalog.Serialize([item], format));
        File.WriteAllBytes(catalog, bytes);
        var revision = Revision(Guid.NewGuid()) with { CatalogPath = catalog, CatalogHash = CodexProfileRevisionStore.Hash(bytes) };
        var bindings = new CodexThreadBindings(new(directory.Path));
        using var current = new CodexDesktopThreadScope(bindings, revision, "stage7_fixture_a", "stage7-test-a", Guid.NewGuid(),
            multiplexed: true, hasBrowserToolConfig: true, hasComposerFeatureConfig: true);
        using var previous = new CodexDesktopThreadScope(bindings, revision, "stage7_fixture_a", "stage7-test-a", Guid.NewGuid(),
            multiplexed: true, hasBrowserToolConfig: true);
        var fixture = Path.Combine(AppContext.BaseDirectory, "TestData", "store-26.1201.5006-thread-start.json");
        var parameters = JsonNode.Parse(File.ReadAllText(fixture))!["params"]!.AsObject();
        var config = parameters["config"]!.AsObject();
        config["apps.connector_openai_olympic.enabled"] = false;
        config["model_reasoning_effort"] = "none";
        var start = Request(1, "thread/start", parameters);

        Assert.Equal(CodexDesktopThreadScope.Admission.Accepted, current.CheckAdmission(start));
        Assert.Equal(CodexDesktopThreadScope.Admission.ModelOrEffortUnavailable, previous.CheckAdmission(Request(1, "thread/start",
            new { model = "stage7-test-a", config = new JsonObject { ["model_reasoning_effort"] = "none" } })));
        using var native = JsonDocument.Parse(current.PrepareNativeRequest(start, JsonSerializer.SerializeToUtf8Bytes(start)));
        Assert.Equal("none", native.RootElement.GetProperty("params").GetProperty("config").GetProperty("model_reasoning_effort").GetString());

        var threadId = Guid.NewGuid();
        bindings.BindNativeThread(threadId, revision);
        Assert.Equal(CodexDesktopThreadScope.Admission.Accepted, current.CheckAdmission(Request(2, "turn/start", new
        {
            threadId,
            collaborationMode = new
            {
                mode = "default",
                settings = new { model = "stage7-test-a", reasoning_effort = "none" },
            },
        })));
        config["model_reasoning_effort"] = "medium";
        Assert.Equal(CodexDesktopThreadScope.Admission.ModelOrEffortUnavailable,
            current.CheckAdmission(Request(3, "thread/start", parameters)));
        config["model_reasoning_effort"] = "none";
        parameters["model"] = "stage7-test-b";
        Assert.Equal(CodexDesktopThreadScope.Admission.ModelOrEffortUnavailable,
            current.CheckAdmission(Request(4, "thread/start", parameters)));
    }

    [Fact]
    public void QualifiedComposerDoesNotTreatNoneAsAnAdvertisedEffortOfOtherModels()
    {
        using var directory = new TemporaryDirectory();
        var catalog = Path.Combine(directory.Path, "models.json");
        var format = CodexModelCatalogFormat.OpenReasoningModelInfo;
        var item = CodexModelCatalog.BuildEntry(new("stage7-test-a", "Stage 7 A", ["medium"], "medium"), format);
        var bytes = System.Text.Encoding.UTF8.GetBytes(CodexModelCatalog.Serialize([item], format));
        File.WriteAllBytes(catalog, bytes);
        var revision = Revision(Guid.NewGuid()) with { CatalogPath = catalog, CatalogHash = CodexProfileRevisionStore.Hash(bytes) };
        using var scope = new CodexDesktopThreadScope(new(new(directory.Path)), revision, "stage7_fixture_a", "stage7-test-a",
            Guid.NewGuid(), multiplexed: true, hasBrowserToolConfig: true, hasComposerFeatureConfig: true);
        var config = new JsonObject { ["model_reasoning_effort"] = "none" };
        Assert.Equal(CodexDesktopThreadScope.Admission.ModelOrEffortUnavailable,
            scope.CheckAdmission(Request(1, "thread/start", new { model = "stage7-test-a", config })));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StockResumeMayEchoOnlyItsOwnNativeRolloutAndCannotReplaceHistory(bool mainHistory)
    {
        if (mainHistory && !OperatingSystem.IsWindows()) return;
        using var directory = new TemporaryDirectory();
        var nativeHome = Directory.CreateDirectory(Path.Combine(directory.Path, "native")).FullName;
        var workspace = mainHistory
            ? new CodexManagedWorkspace(Path.Combine(directory.Path, "managed"), nativeHome, nativeHome)
            : new CodexManagedWorkspace(nativeHome);
        try { AssertStockResumeRolloutAdmission(directory, workspace, nativeHome); }
        finally
        {
            if (mainHistory)
            {
                Directory.Delete(workspace.SessionsDirectory);
                Directory.Delete(workspace.ArchivedSessionsDirectory);
                Directory.Delete(workspace.NativeWriterLocksDirectory);
            }
        }
    }

    private static void AssertStockResumeRolloutAdmission(TemporaryDirectory directory, CodexManagedWorkspace workspace, string nativeHome)
    {
        var bindings = new CodexThreadBindings(workspace);
        var revision = Revision(Guid.NewGuid());
        var threadId = Guid.NewGuid();
        bindings.BindNativeThread(threadId, revision);
        Directory.CreateDirectory(workspace.SessionsDirectory);
        var rollout = Path.Combine(workspace.SessionsDirectory, "confirmed.jsonl");
        var canonicalRollout = Path.Combine(nativeHome, "sessions", "confirmed.jsonl");
        var otherRollout = Path.Combine(workspace.SessionsDirectory, "different.jsonl");
        var outsideRollout = directory.CreateFile("outside/confirmed.jsonl");
        File.WriteAllText(canonicalRollout, "");
        File.WriteAllText(otherRollout, "");
        using var scope = new CodexDesktopThreadScope(bindings, revision, "openai", "profile-model", Guid.NewGuid());

        Assert.False(scope.TryAdmit(Request(1, "thread/resume", new { threadId, path = rollout })));
        Assert.True(scope.TryAdmit(Request(2, "thread/read", new { threadId })));
        var native = JsonSerializer.SerializeToElement(new { id = 2, result = new { thread = new { id = threadId, path = rollout } } });
        scope.InspectNativeFrame(native, JsonSerializer.SerializeToUtf8Bytes(native));
        Assert.False(scope.TryAdmit(Request(3, "thread/resume", new { threadId, path = otherRollout })));
        Assert.False(scope.TryAdmit(Request(4, "thread/resume", new { threadId, path = rollout, history = Array.Empty<object>() })));
        Assert.False(scope.TryAdmit(Request(6, "thread/resume", new { threadId, path = outsideRollout })));
        Assert.True(scope.TryAdmit(Request(7, "thread/resume", new { threadId, path = canonicalRollout })));

        var request = Request(5, "thread/resume", new
        {
            threadId,
            path = OperatingSystem.IsWindows() ? @"\\?\" + rollout : rollout,
            config = new Dictionary<string, bool> { ["features.request_permissions_tool"] = true },
        });
        Assert.True(scope.TryAdmit(request));
        using var forwarded = JsonDocument.Parse(scope.PrepareNativeRequest(request, JsonSerializer.SerializeToUtf8Bytes(request)));
        var parameters = forwarded.RootElement.GetProperty("params");
        Assert.False(parameters.TryGetProperty("path", out _));
        Assert.Empty(parameters.GetProperty("config").EnumerateObject());
        Assert.Equal(threadId, parameters.GetProperty("threadId").GetGuid());
    }

    private static JsonElement Request(int id, string method, object parameters) =>
        JsonSerializer.SerializeToElement(new { id, method, @params = parameters });
}

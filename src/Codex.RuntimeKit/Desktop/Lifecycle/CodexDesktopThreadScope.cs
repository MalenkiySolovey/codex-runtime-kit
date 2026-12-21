using System.Text.Json;
using System.Text.Json.Nodes;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Lifecycle;

namespace Codex.RuntimeKit.Desktop.Lifecycle;

/// <summary>Admits one profile's native threads on an owned Desktop connection.</summary>
internal sealed class CodexDesktopThreadScope(CodexThreadBindings bindings, CodexProfileRevision revision,
    string providerId, string? defaultModel, Guid workerId, bool multiplexed = false, bool hasBrowserToolConfig = false,
    bool hasComposerFeatureConfig = false, bool discardStableComposerGuardianFlags = false,
    bool hasDesktopContextDefaults = false) : IDisposable
{
    internal enum Admission
    {
        Accepted,
        ProtectedMethod,
        ProviderMismatch,
        ForeignThread,
        ReplacementPending,
        MissingThread,
        InvalidModelSelection,
        InvalidParameters,
        HistoryOverride,
        ForeignRollout,
        InvalidConfiguration,
        ConfigurationOverride,
        RequestUserInputToolOverride,
        BrowserToolOverride,
        InvalidConfiguredEffort,
        CatalogChanged,
        CatalogUnavailable,
        ModelOrEffortUnavailable,
        TurnSettingsOverride,
        RequestClosedOrDuplicate,
        TurnAlreadyActive,
        TurnLeaseUnavailable,
    }

    private const string ConfiguredEffort = "model_reasoning_effort";

    private static readonly HashSet<string> ProtectedMethods = new(StringComparer.Ordinal)
    {
        "account/logout", "account/gatewayOAuth/login", "account/gatewayOAuth/cancel",
        "modelProvider/config/write", "modelProvider/default/set", "config/batchWrite", "config/value/write",
        "mcpServer/oauth/login",
        "thread/inject_items", "thread/attachmentOwner/list", "thread/section/move",
    };

    private readonly object _sync = new();
    private readonly Dictionary<(Guid Connection, string Id), PendingRequest> _requests = [];
    private readonly Dictionary<Guid, ModelSelection> _selections = [];
    private readonly Dictionary<Guid, CodexTurnLease> _turns = [];
    private readonly Dictionary<Guid, string> _nativeRollouts = [];
    private bool _disposed;

    public static bool IsExecutionBoundary(string? method) => method is
        "thread/start" or "thread/resume" or "thread/fork" or "turn/start" or "review/start" or
        "thread/compact/start" or "thread/shellCommand";

    public bool TryAdmit(JsonElement frame, Guid connection = default) => CheckAdmission(frame, connection) == Admission.Accepted;

    internal Admission CheckAdmission(JsonElement frame, Guid connection = default) => CheckAdmission(frame, out _, connection);

    internal Admission CheckAdmission(JsonElement frame, out string? rejectedConfigField, Guid connection = default)
    {
        rejectedConfigField = null;
        if (!frame.TryGetProperty("method", out var name)) return Admission.Accepted;
        var method = name.GetString();
        if (method is null || ProtectedMethods.Contains(method) ||
            method.StartsWith("account/login/", StringComparison.Ordinal) ||
            method.StartsWith("threadSection/", StringComparison.Ordinal) && !(multiplexed && method == "threadSection/list"))
        {
            return Admission.ProtectedMethod;
        }

        var parameters = frame.TryGetProperty("params", out var value) ? value : default;
        if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("modelProvider", out var provider) &&
            provider.ValueKind != JsonValueKind.Null && !provider.ValueEquals(providerId)) return Admission.ProviderMismatch;
        var thread = ReadId(parameters, "threadId");
        if (thread is { } scoped && !Owns(scoped) && !(multiplexed && method == "thread/read" && bindings.Find(scoped) is null))
            return Admission.ForeignThread;
        if (!multiplexed && thread is { } candidate && !CodexMultiplexerProtocol.IsStoredThreadRead(method) &&
            bindings.HasPendingReplacement(candidate)) return Admission.ReplacementPending;
        if ((method.StartsWith("thread/", StringComparison.Ordinal) || method.StartsWith("turn/", StringComparison.Ordinal) ||
            method == "review/start") && method is not ("thread/start" or "thread/list" or "thread/loaded/list") &&
            thread is null)
        {
            return Admission.MissingThread;
        }

        var validatesSelection = IsExecutionBoundary(method) || method == "thread/settings/update";
        var selection = default(ModelSelection);
        if (validatesSelection)
        {
            if (!TryReadModelSelection(parameters, out selection)) return Admission.InvalidModelSelection;
            var route = CheckBoundRoute(method, parameters, thread, ref selection, out rejectedConfigField);
            if (route != Admission.Accepted) return route;
            var model = CheckBoundModel(thread, method == "thread/resume", selection);
            if (model != Admission.Accepted) return model;
        }
        if (method == "turn/settings/update" && parameters.ValueKind == JsonValueKind.Object &&
            (HasValue(parameters, "model") || HasValue(parameters, "effort") || HasValue(parameters, "summary") ||
                parameters.TryGetProperty("serviceTier", out _))) return Admission.TurnSettingsOverride;
        if (!frame.TryGetProperty("id", out var id)) return Admission.Accepted;

        lock (_sync)
        {
            var key = (connection, id.GetRawText());
            if (_disposed || _requests.ContainsKey(key)) return Admission.RequestClosedOrDuplicate;
            if (!multiplexed && method is ("turn/start" or "review/start" or "thread/compact/start" or "thread/shellCommand"))
            {
                if (thread is not { } turnThread || _turns.ContainsKey(turnThread)) return Admission.TurnAlreadyActive;
                try
                {
                    _turns.Add(turnThread, bindings.AcquireTurn(turnThread, revision.ProfileId, revision,
                        revision.RevisionId, workerId, Guid.NewGuid()));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    return Admission.TurnLeaseUnavailable;
                }
            }

            _requests[key] = new(method, thread, selection);
            return Admission.Accepted;
        }
    }

    public ReadOnlyMemory<byte> PrepareNativeRequest(JsonElement frame, ReadOnlyMemory<byte> payload)
    {
        if (!frame.TryGetProperty("method", out var method) || !IsThreadPreparation(method.GetString()) ||
            !frame.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
        {
            return payload;
        }

        var hasPolicyOverrides = parameters.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object &&
            config.EnumerateObject().Any(IsDesktopPolicyOverride);
        var removeLegacyPath = method.ValueEquals("thread/resume") && parameters.TryGetProperty("path", out var path) &&
            path.ValueKind != JsonValueKind.Null;
        // Native resume otherwise restores a model saved in the rollout before the profile revision changed.
        var useResumeDefault = method.ValueEquals("thread/resume") &&
            (!parameters.TryGetProperty("model", out var selected) || selected.ValueKind == JsonValueKind.Null);
        var previous = useResumeDefault && ReadId(parameters, "threadId") is { } thread ? GetSelection(thread) : default;
        var model = useResumeDefault ? previous.Model ?? defaultModel : null;
        var effort = ReadString(config, ConfiguredEffort) is null ? previous.Effort : null;
        if (!hasPolicyOverrides && !removeLegacyPath && model is null && effort is null) return payload;

        var request = JsonNode.Parse(payload.Span)!;
        var nativeParameters = request["params"]!.AsObject();
        if (model is not null) nativeParameters["model"] = model;
        if (removeLegacyPath) nativeParameters.Remove("path");
        if (hasPolicyOverrides)
        {
            // Tool commands, environment and approval policy come from the worker's own configuration.
            var nativeConfig = nativeParameters["config"]!.AsObject();
            foreach (var property in config.EnumerateObject())
            {
                if (IsDesktopPolicyOverride(property)) nativeConfig.Remove(property.Name);
            }
        }
        if (effort is not null)
        {
            var nativeConfig = nativeParameters["config"] as JsonObject ?? new JsonObject();
            nativeConfig[ConfiguredEffort] = effort;
            if (nativeConfig.Parent is null) nativeParameters["config"] = nativeConfig;
        }

        return JsonSerializer.SerializeToUtf8Bytes(request);
    }

    public ReadOnlyMemory<byte>? InspectNativeFrame(JsonElement frame, ReadOnlyMemory<byte> payload,
        Guid connection = default, Action<Guid, bool>? setSubscription = null) =>
        InspectNativeFrame(frame, payload, out _, connection, setSubscription);

    internal ReadOnlyMemory<byte>? InspectNativeFrame(JsonElement frame, ReadOnlyMemory<byte> payload,
        out bool modelViewResponse, Guid connection, Action<Guid, bool>? setSubscription)
    {
        modelViewResponse = false;
        lock (_sync)
        {
            if (_disposed) return null;
            if (frame.TryGetProperty("method", out var method))
            {
                if (!frame.TryGetProperty("params", out var parameters)) return payload;
                var thread = ReadId(parameters, "threadId") ?? ReadThreadId(parameters);
                if (thread is { } notified && !Owns(notified)) return null;
                if (thread is { } completed && method.ValueEquals("turn/completed")) ReleaseTurn(completed);
                if (thread is { } released && (method.ValueEquals("thread/closed") || method.ValueEquals("thread/archived")))
                {
                    _nativeRollouts.Remove(released);
                    setSubscription?.Invoke(released, false);
                }
                return payload;
            }

            if (!frame.TryGetProperty("id", out var id) || !_requests.Remove((connection, id.GetRawText()), out var request))
                return payload;
            if (!frame.TryGetProperty("result", out var result))
            {
                if (!multiplexed && request.Thread is { } failed && request.Method is
                    ("turn/start" or "review/start" or "thread/compact/start" or "thread/shellCommand"))
                    ReleaseTurn(failed);
                return payload;
            }

            modelViewResponse = request.Method == "model/list" && result.TryGetProperty("data", out var models) &&
                models.ValueKind == JsonValueKind.Array;
            if (request.Method == "thread/read" && request.Thread is { } readThread)
            {
                RememberNativeRollout(readThread, result);
            }
            else if (request.Method is "thread/start" or "thread/fork")
            {
                var created = ReadThreadId(result) ?? throw new InvalidDataException("The native new thread ID is absent.");
                bindings.BindNativeThread(created, revision, request.Thread);
                RecordSelection(created, ConfirmThreadSelection(request.Selection, result));
                setSubscription?.Invoke(created, true);
            }
            else if (request.Method == "thread/resume")
            {
                if (request.Thread is not { } resumed || ReadThreadId(result) != resumed)
                    throw new InvalidDataException("The native resume returned a different thread.");
                RecordSelection(resumed, ConfirmThreadSelection(request.Selection, result));
                setSubscription?.Invoke(resumed, true);
            }
            else if (!multiplexed && request.Method is ("thread/list" or "thread/loaded/list"))
            {
                var response = JsonNode.Parse(payload.Span)!;
                var entries = response["result"]!["data"]!.AsArray();
                for (var index = entries.Count - 1; index >= 0; index--)
                {
                    var entry = entries[index];
                    var idNode = request.Method == "thread/list" ? entry?["id"] : entry;
                    if (!Guid.TryParse(idNode?.GetValue<string>(), out var candidate) || !Owns(candidate))
                        entries.RemoveAt(index);
                }

                return JsonSerializer.SerializeToUtf8Bytes(response);
            }
            else if ((request.Method is "thread/unsubscribe" or "thread/archive") && request.Thread is { } released)
            {
                setSubscription?.Invoke(released, false);
            }
            else if ((request.Method is "turn/start" or "thread/settings/update") && request.Thread is { } started)
            {
                RecordSelection(started, request.Selection);
            }

            return payload;
        }
    }

    internal ModelSelection GetSelection(Guid thread)
    {
        lock (_sync) return _selections.GetValueOrDefault(thread);
    }

    internal IReadOnlyDictionary<Guid, ModelSelection> SnapshotSelections()
    {
        lock (_sync) return new Dictionary<Guid, ModelSelection>(_selections);
    }

    internal void RecordSelection(Guid thread, ModelSelection selection, bool replace = false)
    {
        if (!replace && selection is { Model: null, Effort: null }) return;
        lock (_sync)
        {
            var previous = replace ? default : _selections.GetValueOrDefault(thread);
            if (multiplexed && _selections.Count >= 512 && !_selections.ContainsKey(thread))
                _selections.Remove(_selections.Keys.First());
            _selections[thread] = new(selection.Model ?? previous.Model, selection.Effort ?? previous.Effort);
        }
    }

    private bool Owns(Guid thread)
    {
        try { return bindings.Resolve(thread, revision).ThreadId == thread; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static Guid? ReadId(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var id) &&
        id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var parsed) && parsed != Guid.Empty ? parsed : null;

    private static Guid? ReadThreadId(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("thread", out var thread) ? ReadId(thread, "id") : null;

    private static string? ReadString(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;

    private static bool HasValue(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;

    private static bool TryReadModelSelection(JsonElement parameters, out ModelSelection selection)
    {
        selection = new(ReadString(parameters, "model"), ReadString(parameters, "effort"));
        if (parameters.ValueKind != JsonValueKind.Object || !HasValue(parameters, "collaborationMode")) return true;
        var mode = parameters.GetProperty("collaborationMode");
        if (mode.ValueKind != JsonValueKind.Object || !mode.TryGetProperty("settings", out var settings) ||
            settings.ValueKind != JsonValueKind.Object || ReadString(settings, "model") is not { Length: > 0 } model) return false;
        var effort = ReadString(settings, "reasoning_effort");
        if (effort is null && HasValue(settings, "reasoning_effort")) return false;
        // The native collaboration mode takes precedence over the top-level fields.
        selection = new(model, effort);
        return true;
    }

    private static ModelSelection ConfirmThreadSelection(ModelSelection selection, JsonElement result) =>
        ReadString(result, "model") is { } effective && effective != selection.Model ? selection with { Model = null } : selection;

    private static bool IsThreadPreparation(string? method) => method is "thread/start" or "thread/resume" or "thread/fork";

    private bool IsDesktopPolicyOverride(JsonProperty property) => property.Name is
        "apps.connector_openai_olympic.default_tools_approval_mode" or "apps.connector_openai_olympic.approvals_reviewer" or
        "mcp_servers.cua_repl" or "plugins.codex-app-tools@openai-bundled.mcp_servers.codex_app.enabled_tools" or
        "apps.connector_openai_pages.tools" or "features.request_permissions_tool" ||
        hasBrowserToolConfig && property is { Name: "mcp_servers.node_repl", Value.ValueKind: JsonValueKind.Object } ||
        // The newer host can use the legacy key for the same worker-owned tool policy.
        hasDesktopContextDefaults && property is { Name: "mcp_servers.codex_app.enabled_tools", Value.ValueKind: JsonValueKind.Array } ||
        // Store 26.1209.2770 supplies these booleans even without a user-selected override.
        // Strip them like the other Desktop approval hints: the worker owns the effective policy.
        discardStableComposerGuardianFlags && property is
        {
            Name: "features.guardian_audio_transcription" or "features.guardian_denial_reconsideration",
            Value.ValueKind: JsonValueKind.True or JsonValueKind.False,
        } ||
        hasComposerFeatureConfig && (property switch
        {
            { Name: "mcp_servers.artifact_session", Value.ValueKind: JsonValueKind.Object } => true,
            { Name: "features.guardianv2", Value.ValueKind: JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False } => true,
            { Value.ValueKind: JsonValueKind.True or JsonValueKind.False } => property.Name is
                "features.apps_mcp_path_override" or "features.enable_mcp_apps" or "features.mcp_oauth_refresh_coordination" or
                "features.guardian_approval" or "features.guardian_reuse_parent_compaction" or "features.guardianv2_decisions_comparison" or
                "features.request_rule" or "features.untrusted_as_tool_output" or "features.write_stdin_approval",
            _ => false,
        });

    // The pinned Desktop sends these flags even when the composer uses the profile defaults.
    // They describe native model and protocol behavior and do not supply a route, command or permission grant.
    private bool IsNativeComposerFeature(JsonProperty property) => hasComposerFeatureConfig && (property switch
    {
        { Name: "features.async_compaction", Value.ValueKind: JsonValueKind.Object } =>
            property.Value.EnumerateObject().All(entry => entry switch
            {
                { Name: "enabled", Value.ValueKind: JsonValueKind.True or JsonValueKind.False } => true,
                { Name: "model_async_compact_threshold_percent", Value.ValueKind: JsonValueKind.Number } =>
                    entry.Value.TryGetInt32(out var percent) && percent is >= 1 and <= 100,
                _ => false,
            }),
        { Value.ValueKind: JsonValueKind.True or JsonValueKind.False } => property.Name is
            "features.code_mode_buffered_exec" or "features.code_mode_interrupt" or "features.code_mode_tool_description_first" or
            "features.collaboration_modes" or "features.compaction_image_budget" or "features.concurrent_reasoning_summaries" or
            "features.deferred_tool_world_state" or "features.image_detail_original" or "features.image_generation" or
            "features.image_resize_notice" or "features.incremental_exec_tools" or "features.incremental_tools_legacy" or
            "features.instant_interrupt" or "features.item_ids" or "features.output_token_replay" or
            "features.realtime_conversation" or "features.recommended_plugins" or "features.skill_catalog_deltas" or
            "features.unified_exec" or "features.unified_image_budget" or "features.workspace_dependencies",
        _ => false,
    });

    private Admission CheckBoundRoute(string method, JsonElement parameters, Guid? thread, ref ModelSelection selection,
        out string? rejectedConfigField)
    {
        rejectedConfigField = null;
        if (parameters.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return Admission.Accepted;
        if (parameters.ValueKind != JsonValueKind.Object) return Admission.InvalidParameters;
        if (parameters.TryGetProperty("history", out var history) && history.ValueKind != JsonValueKind.Null)
            return Admission.HistoryOverride;
        if (parameters.TryGetProperty("path", out var suppliedPath) && suppliedPath.ValueKind != JsonValueKind.Null &&
            (method != "thread/resume" || thread is not { } threadId || !MatchesNativeRollout(threadId, suppliedPath)))
            return Admission.ForeignRollout;

        if (!parameters.TryGetProperty("config", out var config) || config.ValueKind == JsonValueKind.Null) return Admission.Accepted;
        if (config.ValueKind != JsonValueKind.Object) return Admission.InvalidConfiguration;
        foreach (var property in config.EnumerateObject())
        {
            if (!IsThreadPreparation(method))
            {
                rejectedConfigField = DescribeConfigField(property);
                return Admission.ConfigurationOverride;
            }
            if (IsDesktopPolicyOverride(property) || IsNativeComposerFeature(property)) continue;
            if (hasDesktopContextDefaults && property is { Name: "include_environment_context_time", Value.ValueKind: JsonValueKind.False })
                continue;
            // Preserve native connector opt-outs without granting any connector or tool permissions.
            if (hasBrowserToolConfig && property is
                {
                    Name: "apps.connector_openai_olympic.enabled" or "apps.connector_openai_search_service.enabled",
                    Value.ValueKind: JsonValueKind.False,
                })
                continue;
            if (property.Name != ConfiguredEffort)
            {
                rejectedConfigField = DescribeConfigField(property);
                return property.Name switch
                {
                    "tools.experimental_request_user_input.enabled" => Admission.RequestUserInputToolOverride,
                    "apps.connector_openai_olympic.enabled" or "mcp_servers.node_repl" => Admission.BrowserToolOverride,
                    _ => Admission.ConfigurationOverride,
                };
            }
            if (property.Value.ValueKind != JsonValueKind.String ||
                property.Value.GetString() is not { Length: > 0 } configured || selection.Effort is not null && selection.Effort != configured)
            {
                rejectedConfigField = DescribeConfigField(property);
                return Admission.InvalidConfiguredEffort;
            }
            selection = selection with { Effort = configured };
        }

        return Admission.Accepted;
    }

    private static string DescribeConfigField(JsonProperty property)
    {
        // Names can be user-supplied too. Only fixed protocol keys are safe to include in the Desktop log.
        var name = property.Name switch
        {
            ConfiguredEffort or "model" or "model_provider" or "model_catalog_json" or "review_model" or
            "approval_policy" or "approvals_reviewer" or "sandbox_mode" or "sandbox_workspace_write" or
            "windows.sandbox" or "service_tier" or "web_search" or "cwd" or "default_permissions" or
            "include_environment_context_time" or "mcp_servers.codex_app.enabled_tools" or
            "features.executor_capability_discovery_v2" or "features.current_time_reminder.enabled" or
            "features.goals" or "features.multi_agent" or "features.multi_agent_v2.wait_agent_enabled" or
            "features.guardian_audio_transcription" or "features.guardian_denial_reconsideration" or
            "features.orchestrator_skills" or "features.send_message_to_user_async" or
            "features.code_mode.direct_only_tool_namespaces" or "memories.generate_memories" or "memories.use_memories" or
            "memories.version" or "memories.dual_write" or "thread_unload_delay_secs" or "features.async_compaction" or
            "apps.connector_openai_pages.tools" or "apps.connector_openai_olympic.enabled" or
            "apps.connector_openai_search_service.enabled" or "mcp_servers.node_repl" or
            "tools.experimental_request_user_input.enabled" => property.Name,
            _ => "unlisted",
        };
        return $"{name}:{property.Value.ValueKind}";
    }

    private void RememberNativeRollout(Guid threadId, JsonElement result)
    {
        _nativeRollouts.Remove(threadId);
        if (ReadThreadId(result) != threadId || ReadString(result.GetProperty("thread"), "path") is not { } nativePath) return;
        try
        {
            var canonical = bindings.Workspace.ResolveRolloutPath(nativePath);
            if (File.Exists(canonical))
            {
                if (multiplexed && _nativeRollouts.Count >= 512) _nativeRollouts.Remove(_nativeRollouts.Keys.First());
                _nativeRollouts.Add(threadId, canonical);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { }
    }

    private bool MatchesNativeRollout(Guid threadId, JsonElement suppliedPath)
    {
        if (suppliedPath.ValueKind != JsonValueKind.String || suppliedPath.GetString() is not { Length: > 0 } path) return false;
        lock (_sync)
        {
            if (!_nativeRollouts.TryGetValue(threadId, out var expected)) return false;
            if (OperatingSystem.IsWindows() && path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
            try
            {
                if (!Path.IsPathFullyQualified(path)) return false;
                // Desktop can echo the verified managed sessions alias, not the canonical main-home spelling.
                var canonical = bindings.Workspace.ResolveRolloutPath(path);
                return CodexProfileRevisionStore.PathEquals(canonical, expected) && File.Exists(canonical);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }
    }

    private Admission CheckBoundModel(Guid? thread, bool resume, ModelSelection selected)
    {
        if (revision.CatalogPath is null) return Admission.Accepted;
        var previous = thread is { } existing ? GetSelection(existing) : default;
        var model = selected.Model ?? (resume ? previous.Model : null);
        var effort = selected.Effort ?? (resume && selected.Model is null ? previous.Effort : null);
        if (model is null && effort is null) return Admission.Accepted;
        try
        {
            CodexProfileFiles.ValidateLocalPath(revision.CatalogPath);
            var catalog = File.ReadAllBytes(revision.CatalogPath);
            if (CodexProfileRevisionStore.Hash(catalog) != revision.CatalogHash) return Admission.CatalogChanged;
            try
            {
                CodexModelCatalog.ValidateSelection(catalog, new(model ?? previous.Model ?? defaultModel, effort, null, null),
                    allowImplicitNoReasoning: hasComposerFeatureConfig);
                return Admission.Accepted;
            }
            catch (InvalidDataException)
            {
                return Admission.ModelOrEffortUnavailable;
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Admission.CatalogUnavailable;
        }
    }

    private void ReleaseTurn(Guid thread)
    {
        if (_turns.Remove(thread, out var active)) active.Dispose();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            foreach (var lease in _turns.Values) lease.Dispose();
            _turns.Clear();
            _requests.Clear();
            _selections.Clear();
            _nativeRollouts.Clear();
        }
    }

    private readonly record struct PendingRequest(string Method, Guid? Thread, ModelSelection Selection);
    internal readonly record struct ModelSelection(string? Model, string? Effort);
}

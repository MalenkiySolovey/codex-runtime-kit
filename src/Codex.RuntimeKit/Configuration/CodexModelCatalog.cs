using System.Text.Json;
using System.Text.Json.Serialization;

namespace Codex.RuntimeKit.Configuration;

public enum CodexModelCatalogFormat
{
    LegacyArray,
    ModelInfo,
    OpenReasoningModelInfo,
}

public sealed record CodexUltraReasoning(string MultiAgentVersion, string WireEffort);

public sealed record CodexCatalogModel(
    string Slug,
    string DisplayName,
    IReadOnlyList<string> ReasoningEfforts,
    string? DefaultReasoningEffort = null,
    long? ContextWindow = null,
    long? MaxContextWindow = null,
    CodexVerbosity Verbosity = CodexVerbosity.Default,
    bool Enabled = true,
    bool AllowFreeformApplyPatch = false,
    bool AllowToolSearch = false,
    bool AllowHostedWebSearch = false,
    bool SupportsImages = false,
    bool SupportsStreaming = true,
    bool SupportsReasoningSummaries = false,
    int Priority = 1,
    CodexUltraReasoning? Ultra = null);

/// <summary>Serialization for native static API catalogs, independent of provider discovery.</summary>
public static class CodexModelCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private static readonly HashSet<string> StandardEfforts = new(StringComparer.Ordinal)
    {
        "none", "minimal", "low", "medium", "high", "xhigh",
    };

    public static CodexModelCatalogFormat FormatForRuntime(string? version)
    {
        var numeric = version?.TrimStart('v').Split('-', 2)[0];
        if (Version.TryParse(numeric, out var parsed))
        {
            if (parsed < new Version(0, 150, 0)) return CodexModelCatalogFormat.LegacyArray;
            if (parsed < new Version(0, 171, 0)) return CodexModelCatalogFormat.ModelInfo;
        }

        return CodexModelCatalogFormat.OpenReasoningModelInfo;
    }

    public static string Serialize(IReadOnlyList<Dictionary<string, object?>> models, CodexModelCatalogFormat format)
    {
        ArgumentNullException.ThrowIfNull(models);
        return format == CodexModelCatalogFormat.LegacyArray
            ? JsonSerializer.Serialize(models, JsonOptions)
            : JsonSerializer.Serialize(new { models }, JsonOptions);
    }

    public static void ValidateSelection(ReadOnlyMemory<byte> catalog, CodexProfileModelSettings settings) =>
        ValidateSelection(catalog, settings, allowImplicitNoReasoning: false);

    internal static void ValidateSelection(ReadOnlyMemory<byte> catalog, CodexProfileModelSettings settings, bool allowImplicitNoReasoning)
    {
        ArgumentNullException.ThrowIfNull(settings);
        try
        {
            using var doc = JsonDocument.Parse(catalog);
            var root = doc.RootElement;
            var modelList = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("models");
            var matches = modelList.EnumerateArray().Where(model =>
                model.GetProperty("slug").ValueEquals(settings.Model)).ToArray();
            if (matches.Length != 1 || !IsVisible(matches[0]))
            {
                throw new InvalidDataException("Select an enabled model from this API connection's catalog.");
            }

            var selected = matches[0];
            if (settings.ReasoningEffort is { } requested)
            {
                var levels = selected.GetProperty("supported_reasoning_levels");
                // The qualified native model/list returns "none" for a model with no declared reasoning levels or default.
                var nativeDefault = allowImplicitNoReasoning && requested == "none" && levels.GetArrayLength() == 0 &&
                    (!selected.TryGetProperty("default_reasoning_level", out var fallback) || fallback.ValueKind == JsonValueKind.Null);
                if (!nativeDefault && !levels.EnumerateArray().Any(preset => ReadEffort(preset).ValueEquals(requested)))
                {
                    throw new InvalidDataException("The selected API model does not support the requested reasoning effort.");
                }
            }

            if (settings.ContextWindow is { } context && selected.TryGetProperty("max_context_window", out var limit) &&
                limit.TryGetInt64(out var maxContext) && context > maxContext)
            {
                throw new InvalidDataException("The profile context window exceeds the selected API model's known limit.");
            }
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException("The API catalog is not valid for the installed Codex model schema.");
        }
    }

    private static bool IsVisible(JsonElement model) =>
        model.TryGetProperty("visibility", out var visibility) &&
        (visibility.ValueEquals("visible") || visibility.ValueEquals("list"));

    internal static string[] ReadVisiblePickerEfforts(ReadOnlyMemory<byte> catalog)
    {
        try
        {
            using var document = JsonDocument.Parse(catalog);
            var root = document.RootElement;
            var models = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("models");
            var efforts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var model in models.EnumerateArray())
            {
                if (!IsVisible(model) || !model.TryGetProperty("supported_reasoning_levels", out var levels)) continue;
                var supported = levels.EnumerateArray().Select(level => ReadEffort(level).GetString())
                    .OfType<string>().ToHashSet(StringComparer.Ordinal);
                var version = model.TryGetProperty("multi_agent_version", out var versionField) ? versionField.GetString() : null;
                var wire = model.TryGetProperty("multi_agent_reasoning_effort", out var wireField) ? wireField.GetString() : null;
                if (!SupportsUltra(version, wire, supported)) supported.Remove("ultra");
                efforts.UnionWith(supported.Where(effort => effort is "max" or "ultra" or "persistent" || StandardEfforts.Contains(effort)));
            }

            return efforts.Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException("The API catalog contains invalid reasoning metadata.");
        }
    }

    private static JsonElement ReadEffort(JsonElement preset) =>
        preset.ValueKind == JsonValueKind.String ? preset : preset.GetProperty("effort");

    public static Dictionary<string, object?> BuildEntry(CodexCatalogModel model, CodexModelCatalogFormat format)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(model.Slug);
        ArgumentNullException.ThrowIfNull(model.ReasoningEfforts);
        var supported = GetSupportedEfforts(model, format);
        if (model.DefaultReasoningEffort is { } selected &&
            !supported.Contains(selected, StringComparer.Ordinal))
        {
            throw new InvalidDataException("The selected default effort is unavailable for this model and Codex runtime.");
        }

        var entry = new Dictionary<string, object?>
        {
            ["slug"] = model.Slug,
            ["display_name"] = model.DisplayName,
            ["description"] = "Managed API model",
            ["supported_in_api"] = true,
            ["priority"] = model.Priority,
        };
        if (model.DefaultReasoningEffort is { } defaultEffort) entry["default_reasoning_level"] = defaultEffort;
        if (model.ContextWindow is { } window) entry["context_window"] = window;
        if (model.MaxContextWindow is { } maxWindow) entry["max_context_window"] = maxWindow;

        if (format == CodexModelCatalogFormat.LegacyArray)
        {
            entry["supported_reasoning_levels"] = supported;
            entry["shell_type"] = "generic";
            entry["visibility"] = model.Enabled ? "visible" : "hidden";
            entry["supports_streaming"] = model.SupportsStreaming;
            entry["supports_tools"] = model.AllowToolSearch || model.AllowFreeformApplyPatch;
            entry["supports_images"] = model.SupportsImages;
            return entry;
        }

        entry["supported_reasoning_levels"] = supported.Select(effort => new Dictionary<string, string>
        {
            ["effort"] = effort,
            ["description"] = DescribeEffort(effort),
        }).ToArray();
        entry["shell_type"] = "unified_exec";
        entry["visibility"] = model.Enabled ? "list" : "hide";
        entry["support_verbosity"] = model.Verbosity != CodexVerbosity.Default;
        entry["default_verbosity"] = model.Verbosity == CodexVerbosity.Default
            ? "low"
            : model.Verbosity.ToString().ToLowerInvariant();
        entry["supports_reasoning_summaries"] = model.SupportsReasoningSummaries;
        entry["supports_reasoning_summary_parameter"] = model.SupportsReasoningSummaries;
        entry["default_reasoning_summary"] = "none";
        if (model.AllowHostedWebSearch) entry["web_search_tool_type"] = "text_and_image";
        entry["truncation_policy"] = new { mode = "tokens", limit = 10_000 };
        entry["supports_search_tool"] = model.AllowToolSearch;
        entry["input_modalities"] = model.SupportsImages ? new[] { "text", "image" } : new[] { "text" };
        entry["experimental_supported_tools"] = Array.Empty<string>();
        entry["base_instructions"] = "You are a helpful AI assistant.";
        if (model.AllowFreeformApplyPatch) entry["apply_patch_tool_type"] = "freeform";
        if (model.Ultra is { } ultra && supported.Contains("ultra", StringComparer.Ordinal))
        {
            entry["multi_agent_version"] = ultra.MultiAgentVersion;
            entry["multi_agent_reasoning_effort"] = ultra.WireEffort;
        }

        return entry;
    }

    public static IReadOnlyList<string> GetSupportedEfforts(CodexCatalogModel model, CodexModelCatalogFormat format)
    {
        ArgumentNullException.ThrowIfNull(model);
        var open = format == CodexModelCatalogFormat.OpenReasoningModelInfo;
        var ultra = model.Ultra;
        var supportsUltra = open && SupportsUltra(ultra?.MultiAgentVersion, ultra?.WireEffort, model.ReasoningEfforts);
        return model.ReasoningEfforts.Where(effort => IsValidToken(effort) &&
            (open || StandardEfforts.Contains(effort)) && (effort != "ultra" || supportsUltra))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool SupportsUltra(string? version, string? effort, IEnumerable<string> supported) =>
        version is "v1" or "v2" && effort is not null && effort is not ("ultra" or "persistent") &&
        IsValidToken(effort) && supported.Contains(effort, StringComparer.Ordinal);

    private static bool IsValidToken(string? value) =>
        value is { Length: > 0 and <= 48 } && char.IsAsciiLetter(value[0]) &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static string DescribeEffort(string effort) => effort switch
    {
        "none" => "No reasoning effort",
        "minimal" => "Minimal reasoning",
        "low" => "Light reasoning",
        "medium" => "Medium reasoning",
        "high" => "High reasoning",
        "xhigh" => "Extra high reasoning",
        "max" => "Maximum reasoning",
        "ultra" => "Model-configured multi-agent reasoning",
        "persistent" => "Persistent mode",
        _ => effort,
    };
}

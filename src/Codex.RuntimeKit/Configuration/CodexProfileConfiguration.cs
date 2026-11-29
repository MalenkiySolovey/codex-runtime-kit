using System.Text;
using Tomlyn;
using Tomlyn.Model;

namespace Codex.RuntimeKit.Configuration;

/// <summary>Canonical user-facing files for one concrete managed connection.</summary>
public sealed class CodexProfileFiles
{
    public CodexProfileFiles(string profilesRoot, Guid profileId, bool hasApiCatalog)
    {
        if (!Path.IsPathFullyQualified(profilesRoot) || profileId == Guid.Empty)
        {
            throw new ArgumentException("A managed profiles root and a stable connection ID are required.");
        }

        ProfileId = profileId;
        DirectoryPath = Path.Combine(Path.GetFullPath(profilesRoot), profileId.ToString("D"));
        ConfigurationPath = Path.Combine(DirectoryPath, "config.toml");
        CatalogPath = hasApiCatalog ? Path.Combine(DirectoryPath, "models.json") : null;
    }

    public Guid ProfileId { get; }
    public string DirectoryPath { get; }
    public string ConfigurationPath { get; }
    public string? CatalogPath { get; }

    public void EnsureConfiguration()
    {
        ValidateLocalPath(ConfigurationPath);
        Directory.CreateDirectory(DirectoryPath);
        if (File.Exists(ConfigurationPath)) return;

        var defaults = new TomlTable();
        if (CatalogPath is not null)
        {
            ValidateLocalPath(CatalogPath);
            defaults.Add("model_catalog_json", CatalogPath);
        }

        var temporaryPath = Path.Combine(DirectoryPath, $".config-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, "# User settings for this Codex connection.\n" +
                TomlSerializer.Serialize(defaults));
            File.Move(temporaryPath, ConfigurationPath, overwrite: false);
        }
        catch (IOException) when (File.Exists(ConfigurationPath))
        {
            // The other creator or editor owns the file that won publication.
            ValidateLocalPath(ConfigurationPath);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    public static void ValidateLocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            throw new InvalidDataException("The managed file path must be absolute.");
        }

        var fullPath = Path.GetFullPath(path);
        var driveRoot = Path.GetPathRoot(fullPath)!;
        if (OperatingSystem.IsWindows() && (driveRoot.Length != 3 || driveRoot[1] != ':'))
        {
            throw new InvalidDataException("The managed profile must be on a local drive.");
        }

        for (var candidate = fullPath; candidate is not null; candidate = Path.GetDirectoryName(candidate))
        {
            try
            {
                if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException("A managed file or directory is a filesystem link.");
                }
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }
        }
    }
}

/// <summary>Parses an editable profile and composes it over the host's trusted launch configuration.</summary>
public static class CodexProfileConfiguration
{
    private const string CatalogKey = "model_catalog_json";
    private const int MaximumConfigBytes = 1024 * 1024;
    private static readonly Version PickerVersion = new(26, 1120, 6357, 0);
    private static readonly HashSet<string> EditableKeys = new(StringComparer.Ordinal)
    {
        "model", "model_reasoning_effort", "model_reasoning_summary", "model_context_window",
        "model_auto_compact_token_limit", "model_auto_compact_token_limit_scope", "model_verbosity",
        "tool_output_token_limit", "personality", "service_tier", "compact_prompt",
        "hide_agent_reasoning", "show_raw_agent_reasoning", "project_doc_max_bytes",
        "project_doc_fallback_filenames", "desktop",
    };
    private static readonly HashSet<string> TokenKeys = new(StringComparer.Ordinal)
    {
        "model_context_window", "model_auto_compact_token_limit", "tool_output_token_limit",
    };

    public static string Compose(CodexProfileFiles files, string userSource, CodexIsolatedConfig trustedLaunch)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(userSource);
        ArgumentNullException.ThrowIfNull(trustedLaunch);
        var user = Parse(userSource);
        ValidateCatalogSelection(files, user, trustedLaunch);
        var effective = Parse(CodexIsolatedConfig.Render(trustedLaunch));
        foreach (var (key, value) in user)
        {
            if (key == CatalogKey) continue;
            if (!EditableKeys.Contains(key))
            {
                throw new InvalidDataException("The profile contains a protected or unsupported Codex configuration setting.");
            }

            if (TokenKeys.Contains(key) && value is not (long and > 0))
            {
                throw new InvalidDataException($"The profile setting {key} requires a positive integer.");
            }

            var correctType = key switch
            {
                "model" or "model_reasoning_effort" or "model_reasoning_summary" or "model_verbosity" or
                    "personality" or "service_tier" => value is string text && !string.IsNullOrWhiteSpace(text),
                "model_auto_compact_token_limit_scope" => value is "total" or "body_after_prefix",
                "hide_agent_reasoning" or "show_raw_agent_reasoning" => value is bool,
                "compact_prompt" => value is string,
                "project_doc_max_bytes" => value is long and >= 0,
                "project_doc_fallback_filenames" => value is TomlArray names && names.All(name => name is string),
                _ => true,
            };
            if (!correctType) throw new InvalidDataException($"The profile setting {key} has an invalid value.");

            if (key == "desktop") ValidateDesktopSettings(value);
            effective[key] = value;
        }

        if (effective.TryGetValue("model_context_window", out var window) && window is long contextWindow &&
            effective.TryGetValue("model_auto_compact_token_limit", out var limit) && limit is long compactLimit &&
            compactLimit > contextWindow)
        {
            throw new InvalidDataException("The profile compaction threshold exceeds the configured context window.");
        }

        return TomlSerializer.Serialize(effective);
    }

    internal static string ApplyDesktopPickerDefaults(string configuration, ReadOnlyMemory<byte> catalog, Version? version)
    {
        if (version != PickerVersion) return configuration;
        var published = CodexModelCatalog.ReadVisiblePickerEfforts(catalog);
        if (published.Length == 0) return configuration;

        var table = Parse(configuration);
        var desktop = table.TryGetValue("desktop", out var settings) ? (TomlTable)settings : new TomlTable();
        const string effortsKey = "enabled-reasoning-efforts";
        const string ultraKey = "show-ultra-in-model-picker-slider";
        if (!desktop.TryGetValue(effortsKey, out var efforts))
        {
            var defaults = new TomlArray();
            foreach (var item in published) defaults.Add(item);
            desktop[effortsKey] = defaults;
            efforts = defaults;
        }

        if (published.Contains("ultra", StringComparer.Ordinal) && ((TomlArray)efforts).Contains("ultra"))
            desktop.TryAdd(ultraKey, true);
        table["desktop"] = desktop;
        return TomlSerializer.Serialize(table);
    }

    public static CodexProfileModelSettings ReadModelSettings(string source)
    {
        var table = Parse(source);
        return new(table.TryGetValue("model", out var model) ? model as string : null,
            table.TryGetValue("model_reasoning_effort", out var effort) ? effort as string : null,
            table.TryGetValue("model_context_window", out var context) ? context as long? : null,
            table.TryGetValue("model_auto_compact_token_limit", out var compact) ? compact as long? : null);
    }

    internal static IReadOnlyDictionary<string, System.Text.Json.JsonElement> ReadRevisionSettings(string source)
    {
        var values = Parse(source);
        return values.Where(entry => EditableKeys.Contains(entry.Key) || entry.Key == CatalogKey)
            .ToDictionary(entry => entry.Key, entry => System.Text.Json.JsonSerializer.SerializeToElement(entry.Value), StringComparer.Ordinal);
    }

    internal static string ReadProvider(string source) =>
        Parse(source).TryGetValue("model_provider", out var provider) && provider is string id ? id : "openai";

    internal static System.Text.Json.JsonElement ReadProviderDefinition(string source, string provider) =>
        Parse(source).TryGetValue("model_providers", out var table) && table is TomlTable providers &&
        providers.TryGetValue(provider, out var definition) ? System.Text.Json.JsonSerializer.SerializeToElement(definition) : default;

    public static void ValidateLaunchArguments(IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        foreach (var argument in arguments)
        {
            var option = argument.Split('=', 2)[0];
            if (option is "-c" or "--config" or "-p" or "--profile" or "--enable" or "--disable" ||
                (argument.Length > 2 && (argument.StartsWith("-c", StringComparison.Ordinal) ||
                    argument.StartsWith("-p", StringComparison.Ordinal))))
            {
                throw new InvalidDataException("Use the profile's config.toml for Codex configuration overrides.");
            }
        }
    }

    internal static IReadOnlyList<string> CreateWorkspaceStartupArguments(string snapshot, string sqliteHome, string logDirectory)
    {
        var effective = Parse(snapshot);
        effective["cli_auth_credentials_store"] = "ephemeral";
        // The native OS MCP keyring can resolve unmanaged credentials by server name and URL.
        effective["mcp_oauth_credentials_store"] = "file";
        effective["sqlite_home"] = sqliteHome;
        effective["log_dir"] = logDirectory;
        // The native memories database shares sqlite_home even when Codex homes differ.
        // Account-specific memories stay disabled within the common workspace.
        effective["features"] = new TomlTable { ["memories"] = false };
        var arguments = new List<string>();
        AppendOverrides(effective, string.Empty, arguments);
        return arguments.AsReadOnly();
    }

    private static void AppendOverrides(TomlTable table, string prefix, List<string> arguments)
    {
        foreach (var (key, value) in table)
        {
            if (!key.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
            {
                throw new InvalidDataException("The managed Codex startup settings contain an unsupported key.");
            }

            var setting = prefix + key;
            if (value is TomlTable child)
            {
                AppendOverrides(child, setting + ".", arguments);
                continue;
            }

            // Serialize a one-value TOML document to preserve TOML string and array escaping.
            var serialized = TomlSerializer.Serialize(new TomlTable { ["value"] = value });
            var separator = serialized.IndexOf('=');
            if (separator < 0)
            {
                throw new InvalidDataException("The managed Codex startup settings contain an unsupported value.");
            }

            arguments.Add("-c");
            arguments.Add(setting + "=" + serialized[(separator + 1)..].Trim());
        }
    }

    private static TomlTable Parse(string source)
    {
        if (Encoding.UTF8.GetByteCount(source) > MaximumConfigBytes)
        {
            throw new InvalidDataException("The profile configuration exceeds the supported size.");
        }

        try
        {
            return TomlSerializer.Deserialize<TomlTable>(source.TrimStart('\uFEFF')) ??
                throw new InvalidDataException("The profile configuration is empty.");
        }
        catch (TomlException exception)
        {
            throw new InvalidDataException($"The profile contains invalid TOML at line {exception.Line}.");
        }
    }

    private static void ValidateCatalogSelection(CodexProfileFiles files, TomlTable user, CodexIsolatedConfig trustedLaunch)
    {
        if (files.CatalogPath is not { } canonicalCatalog)
        {
            if (user.ContainsKey(CatalogKey) || trustedLaunch.CatalogPath is not null || trustedLaunch.Provider is not null)
            {
                throw new InvalidDataException("An official account must use the native OpenAI model catalog.");
            }

            return;
        }

        if (trustedLaunch.Provider?.CredentialCommand is null ||
            string.IsNullOrWhiteSpace(trustedLaunch.CatalogPath) ||
            !user.TryGetValue(CatalogKey, out var configured) || configured is not string reference ||
            !MatchesCatalogPath(reference, canonicalCatalog, files.DirectoryPath))
        {
            throw new InvalidDataException("The API profile must reference its own models.json and use its registered credential and catalog revision.");
        }

        CodexProfileFiles.ValidateLocalPath(canonicalCatalog);
        CodexProfileFiles.ValidateLocalPath(trustedLaunch.CatalogPath);
    }

    private static bool MatchesCatalogPath(string reference, string managedPath, string profileDirectory)
    {
        try
        {
            return string.Equals(Path.GetFullPath(reference, profileDirectory), managedPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void ValidateDesktopSettings(object? value)
    {
        if (value is not TomlTable desktop)
        {
            throw new InvalidDataException("The desktop profile settings must be a TOML table.");
        }

        foreach (var (key, setting) in desktop)
        {
            var supported = key switch
            {
                "enabled-reasoning-efforts" => setting is TomlArray list && list.All(item => item is string),
                "show-ultra-in-model-picker-slider" => setting is bool,
                _ => false,
            };
            if (!supported)
            {
                throw new InvalidDataException("The profile contains an unsupported Desktop picker setting.");
            }
        }
    }
}

public sealed record CodexProfileModelSettings(string? Model, string? ReasoningEffort, long? ContextWindow, long? AutoCompactTokenLimit);

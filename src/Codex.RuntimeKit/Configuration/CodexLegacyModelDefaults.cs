using System.Text;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace Codex.RuntimeKit.Configuration;

/// <summary>One-time import of explicit model defaults from Control Center metadata.</summary>
public static class CodexLegacyModelDefaults
{
    private const string Window = "model_context_window";
    private const string Compact = "model_auto_compact_token_limit";
    private static readonly string[] Keys =
    [
        Window, Compact, "model_auto_compact_token_limit_scope", "model_reasoning_effort",
        "model_reasoning_summary", "model_verbosity", "tool_output_token_limit",
    ];

    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static CodexLegacyModelImport Import(CodexProfileFiles files, CodexModelOverrides? overrides)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (overrides is null || files.CatalogPath is null) return new(false, []);

        // Render only typed model settings. Endpoint details and authorization are not migration inputs.
        var legacy = ReadTable(CodexIsolatedConfig.Render(new(null,
            new("migration", "Migration", "https://example.invalid", null, ""), overrides)));
        var defaults = Keys.Where(legacy.ContainsKey).ToDictionary(key => key, key => legacy[key]);
        return ImportCore(files, defaults, ".legacy-model-defaults-v1.json", providerId: null);
    }

    public static CodexLegacyModelImport ImportTransport(CodexProfileFiles files, string providerId,
        ulong? requestMaxRetries, ulong? streamMaxRetries, ulong? streamIdleTimeoutMs, ulong? webSocketConnectTimeoutMs)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.CatalogPath is null) return new(false, []);
        if (string.IsNullOrEmpty(providerId) || !BareKeySyntax.IsBareKey(providerId))
            throw new InvalidDataException("A valid bound API provider ID is required for transport migration.");

        var defaults = new Dictionary<string, object>(StringComparer.Ordinal);
        void Add(string key, ulong? value)
        {
            if (value is > long.MaxValue) throw new InvalidDataException($"The legacy value for {key} exceeds the TOML integer range.");
            if (value is { } number) defaults.Add(key, (long)number);
        }
        Add("request_max_retries", requestMaxRetries);
        Add("stream_max_retries", streamMaxRetries);
        Add("stream_idle_timeout_ms", streamIdleTimeoutMs);
        Add("websocket_connect_timeout_ms", webSocketConnectTimeoutMs);
        return ImportCore(files, defaults, ".legacy-transport-timing-v1.json", providerId);
    }

    private static CodexLegacyModelImport ImportCore(CodexProfileFiles files, Dictionary<string, object> defaults,
        string receiptName, string? providerId)
    {
        var completed = Path.Combine(files.DirectoryPath, receiptName);
        CodexProfileFiles.ValidateLocalPath(completed);
        if (File.Exists(completed)) return new(false, []);
        if (defaults.Count == 0) return new(false, []);

        files.EnsureConfiguration();
        var lockPath = completed + ".lock";
        CodexProfileFiles.ValidateLocalPath(lockPath);
        using var gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (File.Exists(completed)) return new(false, []);

        var pending = completed + ".pending";
        var configPath = files.ConfigurationPath;
        CodexProfileFiles.ValidateLocalPath(pending);
        CodexProfileFiles.ValidateLocalPath(configPath);
        var original = CodexProfileDefaults.Read(configPath);
        var sourceHash = CodexProfileRevisionStore.Hash(original);
        var hasBom = original.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var source = Utf8.GetString(original.AsSpan(hasBom ? Encoding.UTF8.Preamble.Length : 0));
        var before = SelectSettings(ReadTable(source), providerId);

        if (File.Exists(pending))
        {
            var journal = JsonSerializer.Deserialize<ImportJournal>(CodexProfileDefaults.Read(pending))
                ?? throw new InvalidDataException("The incomplete legacy model settings receipt is invalid.");
            if (sourceHash != journal.OriginalRevision)
            {
                // A completed replacement or an external edit won. Do not replay defaults on newer contents.
                File.Move(pending, completed);
                return new(true, journal.RetainedKeys, sourceHash != journal.ImportedRevision);
            }

            // Resume from the saved inputs even if metadata changed after staging the import.
            defaults = journal.Legacy.ToDictionary(pair => pair.Key, pair => ReadLegacyValue(pair.Key, pair.Value, providerId));
        }

        var retained = defaults.Keys.Where(key => before.TryGetValue(key, out var existing) &&
            !Equals(existing, defaults[key])).ToHashSet(StringComparer.Ordinal);
        var missing = defaults.Where(pair => !before.ContainsKey(pair.Key)).ToDictionary();
        if (GetNumber(before, missing, Window) is { } window &&
            GetNumber(before, missing, Compact) is { } compact && compact > window)
        {
            if (missing.Remove(Window)) retained.Add(Window);
            if (missing.Remove(Compact)) retained.Add(Compact);
        }

        var replacement = missing.Count == 0 ? original : CodexProfileDefaults.Encode(AddMissing(source, missing, providerId), hasBom);
        var importedHash = CodexProfileRevisionStore.Hash(replacement);
        var report = retained.Order(StringComparer.Ordinal).ToArray();
        if (!File.Exists(pending))
        {
            // Keep only native settings involved in the migration, not the rest of the user's config.
            var journal = new ImportJournal(sourceHash, importedHash,
                defaults.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value)),
                before.Where(pair => retained.Contains(pair.Key) && IsReportableValue(pair.Key, pair.Value, providerId))
                    .ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value)), report);
            StageReceipt(pending, journal);
        }

        if (importedHash != sourceHash) CodexProfileDefaults.Replace(files, original, replacement);
        File.Move(pending, completed);
        return new(true, report);
    }

    private static void StageReceipt(string path, ImportJournal journal)
    {
        var stage = path + $"-{Guid.NewGuid():N}";
        try
        {
            using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, journal);
                stream.Flush(flushToDisk: true);
            }
            File.Move(stage, path);
        }
        finally
        {
            File.Delete(stage);
        }
    }

    private static TomlTable SelectSettings(TomlTable root, string? providerId) => providerId is null ? root :
        root.TryGetValue("model_providers", out var value) && value is TomlTable providers &&
        providers.TryGetValue(providerId, out var settings) && settings is TomlTable table ? table : new TomlTable();

    private static string AddMissing(string source, Dictionary<string, object> missing, string? providerId)
    {
        var syntax = SyntaxParser.Parse(source, sourceName: null, validate: true);
        if (syntax.HasErrors) throw new InvalidDataException("The profile's TOML is invalid.");
        TableSyntax? transportTable = null;
        if (providerId is not null)
        {
            transportTable = syntax.Tables.OfType<TableSyntax>().SingleOrDefault(table =>
                table.Name is { } path && Unquote(path.Key) == "model_providers" &&
                path.DotKeys?.Count() == 1 && Unquote(path.DotKeys.Single().Key) == providerId);
            if (transportTable is null)
            {
                transportTable = new TableSyntax(new KeySyntax("model_providers", providerId));
                syntax.Tables.Add(transportTable);
            }
        }
        foreach (var (key, value) in missing)
        {
            var next = value is long number ? (ValueSyntax)new IntegerValueSyntax(number) : new StringValueSyntax((string)value);
            var field = new KeyValueSyntax(key, next);
            if (transportTable is null) syntax.KeyValues.Add(field);
            else transportTable.Items.Add(field);
        }
        var updated = syntax.ToString();
        var readback = SelectSettings(ReadTable(updated), providerId);
        if (missing.Any(pair => !readback.TryGetValue(pair.Key, out var value) || !Equals(value, pair.Value)))
            throw new InvalidDataException("The imported model defaults could not be read back.");
        return updated;
    }

    private static string? Unquote(SyntaxNode? key) => key?.ToString().Trim().Trim('"', '\'');

    private static TomlTable ReadTable(string source)
    {
        try
        {
            return TomlSerializer.Deserialize<TomlTable>(source) ?? throw new InvalidDataException("The profile's TOML is invalid.");
        }
        catch (TomlException exception)
        {
            throw new InvalidDataException("The profile's TOML is invalid.", exception);
        }
    }

    private static long? GetNumber(TomlTable original, Dictionary<string, object> missing, string key) =>
        (original.TryGetValue(key, out var value) ? value : missing.GetValueOrDefault(key)) is long number ? number : null;

    private static object ReadLegacyValue(string key, JsonElement value, string? providerId)
    {
        object? result = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String => value.GetString(),
            _ => null,
        };
        return IsReportableValue(key, result, providerId) ? result! : throw new InvalidDataException("The legacy settings receipt is invalid.");
    }

    private static bool IsReportableValue(string key, object? value, string? providerId) => providerId is not null
        ? CodexProfileConfiguration.EditableProviderTransportKeys.Contains(key, StringComparer.Ordinal) && value is long and >= 0
        : key switch
    {
        Window or Compact or "tool_output_token_limit" => value is long,
        "model_auto_compact_token_limit_scope" => value is "total" or "body_after_prefix",
        "model_reasoning_effort" => value is "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" or "ultra" or "persistent",
        "model_reasoning_summary" => value is "auto" or "concise" or "detailed" or "none",
        "model_verbosity" => value is "low" or "medium" or "high",
        _ => false,
    };

    private sealed record ImportJournal(string OriginalRevision, string ImportedRevision, Dictionary<string, JsonElement> Legacy,
        Dictionary<string, JsonElement> Existing, string[] RetainedKeys);
}

public sealed record CodexLegacyModelImport(bool CompletedNow, IReadOnlyList<string> RetainedKeys, bool ExternalEditKept = false);

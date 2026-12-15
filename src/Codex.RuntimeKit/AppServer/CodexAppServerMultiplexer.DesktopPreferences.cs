using System.Text.Json;
using Codex.RuntimeKit.Configuration;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    private static bool ContainsDesktopPreferenceEdits(JsonElement parameters) =>
        Property(parameters, "edits") is { ValueKind: JsonValueKind.Array } edits &&
        edits.EnumerateArray().Any(edit => ReadString(edit, "keyPath") is { } key &&
            (key == "desktop" || key.StartsWith("desktop.", StringComparison.Ordinal)));

    private static bool TryReadDesktopPreferenceEdits(JsonElement parameters, out DesktopPreferenceEdit[] edits)
    {
        edits = [];
        if (parameters.ValueKind != JsonValueKind.Object || parameters.EnumerateObject().Count() != 1 ||
            Property(parameters, "edits") is not { ValueKind: JsonValueKind.Array } requested ||
            requested.GetArrayLength() is < 1 or > 3)
            return false;

        var parsed = new List<DesktopPreferenceEdit>(requested.GetArrayLength());
        foreach (var edit in requested.EnumerateArray())
        {
            if (edit.ValueKind != JsonValueKind.Object || edit.EnumerateObject().Count() != 3 ||
                ReadString(edit, "mergeStrategy") != "replace" || ReadString(edit, "keyPath") is not { } keyPath)
                return false;

            var value = Property(edit, "value");
            var valid = keyPath switch
            {
                "desktop.appearanceTheme" => value.ValueKind == JsonValueKind.String &&
                    value.GetString() is "system" or "light" or "dark",
                "desktop.localeOverride" => value.ValueKind == JsonValueKind.Null ||
                    value.ValueKind == JsonValueKind.String && IsDesktopLocale(value.GetString()),
                "desktop.show-context-window-usage" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                _ => false,
            };
            if (!valid || parsed.Any(previous => previous.KeyPath == keyPath))
                return false;
            parsed.Add(new(keyPath, "replace", value));
        }
        edits = parsed.ToArray();
        return true;
    }

    private static bool IsDesktopLocale(string? locale)
    {
        if (locale is not { Length: >= 2 and <= 80 }) return false;
        var parts = locale.Split('-');
        return parts[0].Length is >= 2 and <= 8 && parts[0].All(char.IsAsciiLetter) &&
            parts.Skip(1).All(part => part.Length is >= 1 and <= 8 && part.All(char.IsAsciiLetterOrDigit));
    }

    private Task<JsonElement> WriteDesktopPreferencesAsync(Guid connection, DesktopPreferenceEdit[] edits,
        CancellationToken cancellationToken, Action? verifyWrite = null)
    {
        var path = Path.Combine(_workspace.RootDirectory, "config.toml");
        return WithWorkspaceReaderAsync(async (control, token) =>
        {
            var original = await ReadDesktopUserConfigAsync(control, path, token).ConfigureAwait(false);
            CodexProfileFiles.ValidateLocalPath(path);
            token.ThrowIfCancellationRequested();
            if (!OwnsDesktopConnection(connection))
                throw new CodexMultiplexerException("The Desktop preference request no longer owns this session.");
            verifyWrite?.Invoke();

            // This is the native user config layer of the credential-free workspace process.
            // Set the revision here and keep application-level edits out of running threads.
            JsonElement saved;
            try
            {
                saved = await control.RequestAsync("config/batchWrite", new
                {
                    edits = edits.Select(edit => new { keyPath = edit.KeyPath, mergeStrategy = edit.MergeStrategy, value = edit.Value }),
                    expectedVersion = original.GetProperty("version").GetString(),
                    reloadUserConfig = false,
                }, cancellationToken: token).ConfigureAwait(false);
            }
            catch (CodexAppServerRpcException error) when (error.ErrorData is { } data &&
                ReadString(data, "config_write_error_code") == "configVersionConflict")
            {
                throw new CodexMultiplexerException("The Desktop preferences changed. Review them before saving again.");
            }

            if (ReadString(saved, "status") is not ("ok" or "okOverridden") ||
                verifyWrite is not null && ReadString(saved, "status") != "ok" ||
                !IsDesktopConfigPath(path, ReadString(saved, "filePath")) ||
                ReadString(saved, "version") is not { Length: > 0 } savedVersion)
                throw new CodexMultiplexerException("The native Desktop preference write could not be verified.");

            var current = await ReadDesktopUserConfigAsync(control, path, token).ConfigureAwait(false);
            if (ReadString(current, "version") != savedVersion ||
                edits.Any(edit =>
                {
                    var dot = edit.KeyPath.IndexOf('.');
                    var table = Property(Property(current, "config"), edit.KeyPath[..dot]);
                    return !MatchesDesktopPreference(edit.Value, Property(table, edit.KeyPath[(dot + 1)..]));
                }))
                throw new CodexMultiplexerException("The Desktop preferences could not be read back. Refresh them before retrying.");

            return JsonSerializer.SerializeToElement(new { result = saved });
        }, cancellationToken);
    }

    private static async Task<JsonElement> ReadDesktopUserConfigAsync(ICodexAppServerRequests control, string path,
        CancellationToken cancellationToken)
    {
        CodexProfileFiles.ValidateLocalPath(path);
        var config = await control.RequestAsync("config/read", new { includeLayers = true },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (Property(config, "layers") is { ValueKind: JsonValueKind.Array } layers)
        {
            var matches = layers.EnumerateArray().Where(layer =>
            {
                var name = Property(layer, "name");
                return ReadString(name, "type") == "user" &&
                    Property(name, "profile").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null &&
                    IsDesktopConfigPath(path, ReadString(name, "file"));
            }).ToArray();
            if (matches.Length == 1 && ReadString(matches[0], "version") is { Length: > 0 })
                return matches[0];
        }
        throw new CodexMultiplexerException("The Desktop user config and its version could not be verified.");
    }

    private static bool MatchesDesktopPreference(JsonElement wanted, JsonElement actual) => wanted.ValueKind switch
    {
        JsonValueKind.Null => actual.ValueKind == JsonValueKind.Undefined,
        JsonValueKind.String => actual.ValueKind == JsonValueKind.String && wanted.ValueEquals(actual.GetString()),
        JsonValueKind.True or JsonValueKind.False => actual.ValueKind == wanted.ValueKind,
        _ => false,
    };

    private static bool IsDesktopConfigPath(string expected, string? reported)
    {
        if (!OperatingSystem.IsWindows()) return string.Equals(expected, reported, StringComparison.Ordinal);
        if (reported?.StartsWith(@"\\?\", StringComparison.Ordinal) == true) reported = reported[4..];
        return string.Equals(expected, reported, StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct DesktopPreferenceEdit(string KeyPath, string MergeStrategy, JsonElement Value);
}

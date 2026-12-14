using System.Text.Json;
using Codex.RuntimeKit.Configuration;

namespace Codex.RuntimeKit.AppServer;

/// <summary>Applies a verified same-connection revision to an exclusively owned App Server.</summary>
public sealed class CodexNativeProfileRefresh(
    ICodexAppServerRequests worker,
    CodexProfileRevisionStore store,
    string generatedUserConfiguration,
    string workingDirectory)
{
    private readonly ICodexAppServerRequests _worker = worker ?? throw new ArgumentNullException(nameof(worker));
    private readonly CodexProfileRevisionStore _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>
    /// The caller must hold exclusive admission to the worker. This path waits for a cold boundary
    /// because native user-config reload does not rebuild the model settings of a loaded thread.
    /// </summary>
    public async Task<CodexProfileRevisionState> ApplyIdleAsync(CodexProfileRevision applied, CodexProfileRevision desired,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(applied);
        ArgumentNullException.ThrowIfNull(desired);
        CodexProfileFiles.ValidateLocalPath(generatedUserConfiguration);
        if (applied.ProfileId != desired.ProfileId || applied.CredentialReference != desired.CredentialReference ||
            applied.CredentialRevision != desired.CredentialRevision || applied.RouteRevision != desired.RouteRevision ||
            applied.RuntimeIdentity != desired.RuntimeIdentity)
        {
            return CodexProfileRevisionState.BindingChanged;
        }

        var appliedSnapshot = _store.ReadEffectiveConfiguration(applied);
        var desiredSnapshot = _store.ReadEffectiveConfiguration(desired);
        var providerId = CodexProfileConfiguration.ReadProvider(desiredSnapshot);
        if (desired.CatalogPath is not null && !ConfigEquals(
                CodexProfileConfiguration.ReadProviderDefinition(appliedSnapshot, providerId),
                CodexProfileConfiguration.ReadProviderDefinition(desiredSnapshot, providerId)))
        {
            // A provider client can outlive a user-config reload. Do not claim to have refreshed it in place.
            return CodexProfileRevisionState.RequiresNewDesktopSession;
        }

        var previous = CodexProfileConfiguration.ReadRevisionSettings(appliedSnapshot);
        var next = CodexProfileConfiguration.ReadRevisionSettings(desiredSnapshot);
        var keys = previous.Keys.Union(next.Keys, StringComparer.Ordinal)
            .Where(key => !ConfigEquals(previous.GetValueOrDefault(key), next.GetValueOrDefault(key))).ToArray();
        if (keys.Length == 0) return CodexProfileRevisionState.Current;

        var loaded = await _worker.RequestAsync("thread/loaded/list", new { limit = 1 },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (loaded.GetProperty("data").GetArrayLength() != 0) return CodexProfileRevisionState.Pending;

        var baseline = await ReadConfigAsync(cancellationToken).ConfigureAwait(false);
        var version = FindVersion(baseline);
        var provider = EffectiveProvider(baseline);
        if (version is null || (provider == "openai") != (desired.CatalogPath is null) ||
            !Matches(baseline, previous, keys))
        {
            return CodexProfileRevisionState.RuntimeUnverified;
        }

        await WriteSettingsAsync(next, keys, version, cancellationToken).ConfigureAwait(false);
        if (keys.Contains("model_catalog_json", StringComparer.Ordinal))
        {
            // On the qualified native build, a successful write of the current provider
            // invalidates its static catalog manager. Never select a different provider here.
            var current = await ReadConfigAsync(cancellationToken).ConfigureAwait(false);
            if (EffectiveProvider(current) != provider) return CodexProfileRevisionState.RuntimeUnverified;
            var refreshed = await _worker.RequestAsync("modelProvider/default/set", new { providerId = provider },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!IsWriteForRuntime(refreshed)) return CodexProfileRevisionState.RuntimeUnverified;
        }

        var readback = await ReadConfigAsync(cancellationToken).ConfigureAwait(false);
        if (EffectiveProvider(readback) != provider || !Matches(readback, next, keys))
        {
            return CodexProfileRevisionState.RuntimeUnverified;
        }

        return await VerifyModelViewAsync(_worker, desired, next, provider, cancellationToken).ConfigureAwait(false)
            ? CodexProfileRevisionState.Current
            : CodexProfileRevisionState.RuntimeUnverified;
    }

    internal static async Task<bool> VerifyWorkerAsync(ICodexAppServerRequests worker, CodexProfileRevisionStore store,
        CodexProfileRevision revision, string workingDirectory, CancellationToken cancellationToken)
    {
        var snapshot = store.ReadEffectiveConfiguration(revision);
        var expected = CodexProfileConfiguration.ReadRevisionSettings(snapshot);
        var readback = await worker.RequestAsync("config/read", new { cwd = workingDirectory, includeLayers = true },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var provider = EffectiveProvider(readback);
        var config = readback.GetProperty("config");
        return provider == CodexProfileConfiguration.ReadProvider(snapshot) &&
            config.TryGetProperty("mcp_oauth_credentials_store", out var mcpStore) && mcpStore.ValueEquals("file") &&
            (revision.CatalogPath is null || MatchesApiRoute(snapshot, config, provider)) &&
            Matches(readback, expected, expected.Keys, allowAdditionalDesktopSettings: true) &&
            await VerifyModelViewAsync(worker, revision, expected, provider, cancellationToken).ConfigureAwait(false);
    }

    internal static bool MatchesApiRoute(string snapshot, JsonElement config, string provider)
    {
        var expected = CodexProfileConfiguration.ReadProviderDefinition(snapshot, provider);
        var observed = ReadField(ReadField(config, "model_providers"), provider);
        var broker = ReadField(expected, "auth");
        var nativeBroker = ReadField(observed, "auth");
        if (broker.ValueKind != JsonValueKind.Object || nativeBroker.ValueKind != JsonValueKind.Object ||
            ReadField(observed, "requires_openai_auth").ValueKind is not (JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined))
        {
            return false;
        }

        foreach (var key in new[] { "base_url", "wire_api", "model_catalog_url", "env_key", "experimental_bearer_token",
                     "gateway_oauth", "aws", "credential_file", "project_id", "location", "http_headers", "env_http_headers", "query_params" })
        {
            if (!ConfigEquals(ReadField(expected, key), ReadField(observed, key))) return false;
        }

        foreach (var key in CodexProfileConfiguration.EditableProviderTransportKeys)
        {
            var setting = ReadField(expected, key);
            if (setting.ValueKind != JsonValueKind.Undefined && !ConfigEquals(setting, ReadField(observed, key))) return false;
        }

        return new[] { "command", "args", "timeout_ms" }.All(key =>
            ConfigEquals(ReadField(broker, key), ReadField(nativeBroker, key)));
    }

    private static JsonElement ReadField(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    private static async Task<bool> VerifyModelViewAsync(ICodexAppServerRequests worker, CodexProfileRevision desired,
        IReadOnlyDictionary<string, JsonElement> next, string provider, CancellationToken cancellationToken)
    {
        var requestedModel = next.GetValueOrDefault("model");
        var requestedEffort = next.GetValueOrDefault("model_reasoning_effort");
        if (desired.CatalogPath is not null || requestedModel.ValueKind == JsonValueKind.String)
        {
            var models = await CodexNativeModelView.ReadAsync(worker, provider, desired.CatalogPath is not null,
                cancellationToken).ConfigureAwait(false);
            if (requestedModel.ValueKind == JsonValueKind.String && !models.Any(item => !item.Hidden &&
                    requestedModel.ValueEquals(item.Model) && (requestedEffort.ValueKind != JsonValueKind.String ||
                        item.Efforts.Any(option => requestedEffort.ValueEquals(option.Effort)))) ||
                desired.CatalogPath is { } catalog && !MatchesNativeCatalog(models, catalog, desired.CatalogHash))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesNativeCatalog(IReadOnlyList<CodexNativeModel> models, string catalog, string? expectedHash)
    {
        CodexProfileFiles.ValidateLocalPath(catalog);
        var bytes = File.ReadAllBytes(catalog);
        if (CodexProfileRevisionStore.Hash(bytes) != expectedHash) return false;
        using var snapshot = JsonDocument.Parse(bytes);
        var root = snapshot.RootElement;
        var entries = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("models");
        if (entries.GetArrayLength() != models.Count) return false;

        var observed = models.ToLookup(model => model.Model, StringComparer.Ordinal);
        foreach (var entry in entries.EnumerateArray())
        {
            var slug = entry.GetProperty("slug").GetString()!;
            var matching = observed[slug].ToArray();
            if (matching.Length != 1) return false;
            var native = matching[0];
            var policy = entry.GetProperty("visibility").GetString();
            var expectedEfforts = entry.GetProperty("supported_reasoning_levels").EnumerateArray()
                .Select(option => option.ValueKind == JsonValueKind.String ? option.GetString() : option.GetProperty("effort").GetString())
                .ToHashSet(StringComparer.Ordinal);
            if (native.Hidden != (policy is not ("list" or "visible")) ||
                !entry.GetProperty("display_name").ValueEquals(native.DisplayName) ||
                !expectedEfforts.SetEquals(native.Efforts.Select(option => option.Effort)) ||
                entry.TryGetProperty("default_reasoning_level", out var defaultEffort) && !defaultEffort.ValueEquals(native.DefaultEffort) ||
                !MatchesReportedModalities(entry, native.InputModalities))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool MatchesReportedModalities(JsonElement entry, IReadOnlyList<string>? observed)
    {
        // Older model/list contracts may not report this field. Absence is not a text-only observation.
        if (observed is null) return true;
        if (entry.TryGetProperty("input_modalities", out var expected))
            return expected.ValueKind == JsonValueKind.Array &&
                expected.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String) &&
                observed.ToHashSet(StringComparer.Ordinal).SetEquals(expected.EnumerateArray().Select(item => item.GetString()!));
        if (entry.TryGetProperty("supports_images", out var legacy))
            return legacy.ValueKind is JsonValueKind.True or JsonValueKind.False &&
                observed.Contains("image", StringComparer.Ordinal) == legacy.GetBoolean();
        return true;
    }

    private Task<JsonElement> ReadConfigAsync(CancellationToken cancellationToken) =>
        _worker.RequestAsync("config/read", new { cwd = workingDirectory, includeLayers = true }, cancellationToken: cancellationToken);

    private async Task WriteSettingsAsync(IReadOnlyDictionary<string, JsonElement> values, string[] keys, string version,
        CancellationToken cancellationToken)
    {
        var write = await _worker.RequestAsync("config/batchWrite", new
        {
            filePath = generatedUserConfiguration,
            expectedVersion = version,
            reloadUserConfig = true,
            edits = keys.Select(key => new
            {
                keyPath = key,
                mergeStrategy = "replace",
                value = values.TryGetValue(key, out var value) ? value : JsonSerializer.SerializeToElement<object?>(null),
            }).ToArray(),
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!IsWriteForRuntime(write)) throw new InvalidDataException("Codex did not confirm the managed user-layer revision.");
    }

    private bool IsWriteForRuntime(JsonElement result) => result.GetProperty("status").ValueEquals("ok") &&
        CodexProfileRevisionStore.PathEquals(result.GetProperty("filePath").GetString(), generatedUserConfiguration);

    private string? FindVersion(JsonElement readback)
    {
        foreach (var layer in readback.GetProperty("layers").EnumerateArray())
        {
            var name = layer.GetProperty("name");
            if (name.GetProperty("type").ValueEquals("user") && name.TryGetProperty("file", out var file) &&
                CodexProfileRevisionStore.PathEquals(file.GetString(), generatedUserConfiguration))
            {
                return layer.GetProperty("version").GetString();
            }
        }

        return null;
    }

    private static string EffectiveProvider(JsonElement readback)
    {
        var config = readback.GetProperty("config");
        return config.TryGetProperty("model_provider", out var provider) ? provider.GetString() ?? "openai" : "openai";
    }

    private static bool Matches(JsonElement readback, IReadOnlyDictionary<string, JsonElement> values, IEnumerable<string> keys,
        bool allowAdditionalDesktopSettings = false)
    {
        var config = readback.GetProperty("config");
        foreach (var key in keys)
        {
            var expected = values.GetValueOrDefault(key);
            var observed = ReadField(config, key);
            if (allowAdditionalDesktopSettings && key == "desktop" &&
                expected.ValueKind == JsonValueKind.Object && observed.ValueKind == JsonValueKind.Object)
            {
                // The managed picker owns only its declared keys. Native Desktop also reads workspace settings from this table.
                if (expected.EnumerateObject().Any(property => !ConfigEquals(property.Value, ReadField(observed, property.Name))))
                    return false;
            }
            else if (!ConfigEquals(expected, observed))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ConfigEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return right.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;
        return right.ValueKind != JsonValueKind.Undefined && JsonElement.DeepEquals(left, right);
    }
}

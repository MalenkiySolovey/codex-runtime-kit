using System.Text.Json;

namespace Codex.RuntimeKit.AppServer;

public sealed record CodexNativeReasoningOption(string Effort, string? Description);

public sealed record CodexNativeModel(
    string Id,
    string Model,
    string DisplayName,
    string? DefaultEffort,
    IReadOnlyList<CodexNativeReasoningOption> Efforts,
    bool Hidden,
    bool IsDefault,
    string? MultiAgentVersion)
{
    internal IReadOnlyList<string>? InputModalities { get; init; }
}

/// <summary>Reads the model view under the supplied worker's authorization.</summary>
public static class CodexNativeModelView
{
    public static async Task<IReadOnlyList<CodexNativeModel>> ReadAsync(
        ICodexAppServerRequests worker,
        string? providerId,
        bool includeHidden,
        CancellationToken cancellationToken = default) =>
        await ReadAsync(worker, providerId, includeHidden, cancellationToken, maximumPages: 128).ConfigureAwait(false);

    internal static async Task<IReadOnlyList<CodexNativeModel>> ReadAsync(
        ICodexAppServerRequests worker, string? providerId, bool includeHidden, CancellationToken cancellationToken, int maximumPages)
    {
        ArgumentNullException.ThrowIfNull(worker);
        var models = new List<CodexNativeModel>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var query = new Dictionary<string, object> { ["limit"] = 128, ["includeHidden"] = includeHidden };
            if (providerId is not null) query.Add("modelProvider", providerId);
            if (cursor is not null) query.Add("cursor", cursor);
            var result = await worker.RequestAsync("model/list", query, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("The Codex worker returned an invalid model/list result.");
            }

            foreach (var model in data.EnumerateArray())
            {
                models.Add(ParseModel(model));
            }

            cursor = ReadString(result, "nextCursor");
            if (cursor is not null && (!visited.Add(cursor) || visited.Count >= maximumPages))
            {
                throw new InvalidDataException("The Codex worker returned invalid model/list pagination.");
            }
        } while (cursor is not null);

        return models.AsReadOnly();
    }

    private static CodexNativeModel ParseModel(JsonElement value)
    {
        var id = ReadString(value, "id") ?? ReadString(value, "model") ??
            throw new InvalidDataException("The Codex worker returned an entry with no model ID.");
        var model = ReadString(value, "model") ?? id;
        var options = new List<CodexNativeReasoningOption>();
        if (value.TryGetProperty("supportedReasoningEfforts", out var efforts) && efforts.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in efforts.EnumerateArray())
            {
                if (ReadString(element, "reasoningEffort") is { } effort)
                {
                    options.Add(new(effort, ReadString(element, "description")));
                }
            }
        }

        IReadOnlyList<string>? modalities = null;
        if (value.TryGetProperty("inputModalities", out var input))
        {
            if (input.ValueKind != JsonValueKind.Array || input.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
                throw new InvalidDataException("The Codex worker returned invalid model input modalities.");
            modalities = input.EnumerateArray().Select(item => item.GetString()!).ToArray();
        }
        return new(id, model, ReadString(value, "displayName") ?? model, ReadString(value, "defaultReasoningEffort"),
            options.AsReadOnly(), ReadBoolean(value, "hidden"), ReadBoolean(value, "isDefault"), ReadString(value, "multiAgentVersion"))
        {
            InputModalities = modalities,
        };
    }

    private static string? ReadString(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var element) &&
        element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static bool ReadBoolean(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.True;
}

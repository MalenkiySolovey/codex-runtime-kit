using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    // The existing exclusive backend lease, single Desktop and logical view gate
    // serialize this registry with chat replacement. No independent sync writer.
    private readonly Dictionary<Guid, string> _observedProjects = [];
    private Guid _projectConnection;
    private bool SupportsWorkspaceProjects => _protocolVersion is "0.177.1" or "0.177.4";

    private async Task<JsonElement> RouteProjectAsync(string method, JsonElement parameters, Guid? connection,
        CancellationToken cancellationToken)
    {
        if (!SupportsWorkspaceProjects || _startWorkspaceReader is null || connection is null ||
            Volatile.Read(ref _desktop) is not { } desktop || desktop.Id != connection)
            throw new CodexMultiplexerException("Project changes require a verified Desktop workspace.");

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        await _logicalViewGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            if (_projectConnection != desktop.Id)
            {
                _observedProjects.Clear();
                _projectConnection = desktop.Id;
            }
            var request = PrepareParameters(method, parameters);
            Guid? thread = null;
            if (method == "thread/metadata/update")
            {
                // Only project assignment. The native empty string removes a membership.
                if (ReadGuid(parameters, "threadId") is not { } asked ||
                    ReadString(parameters, "projectId") is not { } projectId ||
                    (projectId.Length != 0 && ReadGuid(parameters, "projectId") is null) ||
                    request.Any(pair => pair.Key is not ("threadId" or "projectId") && pair.Value is not null))
                    throw new CodexMultiplexerException("Only a thread project assignment is supported.");
                thread = CurrentProjectThread(asked);
                request = new JsonObject { ["threadId"] = thread.Value.ToString("D"), ["projectId"] = projectId };
            }
            if (method == "project/import" && request["threads"] is JsonArray members)
            {
                var translated = new JsonArray();
                var seen = new HashSet<Guid>();
                foreach (var member in members)
                {
                    if (member is not JsonValue value || !value.TryGetValue<string>(out var text) ||
                        !Guid.TryParseExact(text, "D", out var id) || id == Guid.Empty)
                        throw new CodexMultiplexerException("The project contains an invalid thread ID.");
                    var current = CurrentProjectThread(id);
                    if (seen.Add(current)) translated.Add(current.ToString("D"));
                }
                request["threads"] = translated;
            }

            return await WithWorkspaceReaderAsync(async (control, token) =>
            {
                VerifyVersion(control.Handshake);
                if (method is "project/update" or "project/delete")
                {
                    if (ReadGuid(parameters, "projectId") is not { } project ||
                        !_observedProjects.TryGetValue(project, out var observed))
                        throw new CodexMultiplexerException("Read the project before changing it.");
                    var fresh = await control.RequestAsync("project/read", new { projectId = project },
                        cancellationToken: token).ConfigureAwait(false);
                    if (ProjectRevision(Property(fresh, "project")) != observed)
                        throw new CodexMultiplexerException("The project changed. Refresh before editing it.");
                }
                if (Volatile.Read(ref _desktop) != desktop)
                    throw new CodexMultiplexerException("The Desktop connection changed.");
                control.ProjectNotification = frame => PublishProjectChange(desktop, frame);
                var result = await control.RequestAsync(method, request, cancellationToken: token).ConfigureAwait(false);
                if (method == "project/list")
                {
                    if (Property(result, "data") is not { ValueKind: JsonValueKind.Array } data)
                        throw new InvalidDataException("Invalid project listing.");
                    foreach (var item in data.EnumerateArray()) ObserveProject(item);
                }
                else if (method is "project/read" or "project/create" or "project/import" or "project/update")
                    ObserveProject(Property(result, "project"));
                else if (method == "project/delete" && ReadGuid(parameters, "projectId") is { } deleted)
                    _observedProjects.Remove(deleted);
                if (thread is { } expected && ReadThreadId(result) != expected)
                    throw new InvalidDataException("The workspace returned a different thread.");
                var envelope = JsonSerializer.SerializeToElement(new { result });
                return thread is { } id ? ProjectLogicalFrame(envelope, id) : envelope;
            }, lifetime.Token).ConfigureAwait(false);
        }
        catch (CodexAppServerRpcException error)
        {
            return JsonSerializer.SerializeToElement(new { error = new { code = error.Code ?? -32600, message = error.Message } });
        }
        finally { _logicalViewGate.Release(); }
    }

    private Guid CurrentProjectThread(Guid id)
    {
        var state = _bindings.ReadLogicalThread(id);
        var current = state?.CurrentNativeId ?? id;
        if (state?.Pending is not null || _bindings.HasPendingReplacement(current) ||
            (state is not null && id != state.LogicalThreadId && id != current))
            throw new CodexMultiplexerException("Refresh the chat after its connection change.");
        return current;
    }

    private void ObserveProject(JsonElement item)
    {
        if (ReadGuid(item, "id") is not { } id) throw new InvalidDataException("Invalid project identity.");
        _observedProjects[id] = ProjectRevision(item);
    }

    // Thread activity changes recency independently of edits to the project.
    private static string ProjectRevision(JsonElement project) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = Property(project, "id"), name = Property(project, "name"),
            roots = Property(project, "roots"), metadata = Property(project, "metadata"),
        })));

    private void PublishProjectChange(DesktopClient desktop, JsonElement frame)
    {
        var parameters = Property(frame, "params");
        var method = ReadString(frame, "method");
        var projectId = ReadGuid(parameters, "projectId");
        if (method == "project/changed" && projectId.HasValue &&
            ReadString(parameters, "changeType") is "created" or "updated" or "deleted")
        {
            var changeType = ReadString(parameters, "changeType");
            desktop.Publish(JsonSerializer.SerializeToElement(new { method, @params = new { projectId, changeType } }), null);
        }
        if (method == "thread/project/updated" && ReadGuid(parameters, "threadId") is { } native &&
            (projectId.HasValue || Property(parameters, "projectId").ValueKind == JsonValueKind.Null) &&
            _bindings.CurrentNativeIdOf(native) == native && _bindings.ReadLogicalThread(native)?.Pending is null)
        {
            var threadId = _bindings.LogicalIdOf(native);
            desktop.Publish(JsonSerializer.SerializeToElement(new { method, @params = new { threadId, projectId } }), null);
        }
    }
}

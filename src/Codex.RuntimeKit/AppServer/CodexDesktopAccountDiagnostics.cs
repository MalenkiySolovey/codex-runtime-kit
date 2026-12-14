using System.Diagnostics.Tracing;
using System.Text.Json;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

[EventSource(Name = "Codex-RuntimeKit-DesktopAccount")]
internal sealed class CodexDesktopAccountDiagnostics : EventSource
{
    internal static readonly CodexDesktopAccountDiagnostics Log = new();

    internal enum Operation { None, AccountRead, AuthSummary, AuthTokenRead, RoutingRequirements, AccountUpdated }
    internal enum Delivery { Sent, RejectedBeforeQueue, Superseded, SendFailed }
    internal enum Response { Reply, RpcError, RouteRejected, Notification }
    internal enum AuthMode { Unspecified, ChatGpt, ChatGptExternalTokens, ApiKey, Other }

    // Only classified states and local counters cross into ETW or EventPipe.
    [Event(1, Level = EventLevel.Informational)]
    public void Publication(int connection, long sequence, int operation, bool qualifiedHost,
        long revision, long workerGeneration, int response, int delivery,
        int authMode, bool tokenPresent, bool accountPresent, bool routingReady) =>
        WriteEvent(1, connection, sequence, operation, qualifiedHost, revision, workerGeneration,
            response, delivery, authMode, tokenPresent, accountPresent, routingReady);

    internal readonly record struct Observation(long Sequence, Operation Operation, bool QualifiedHost,
        Response Response, AuthMode Mode, bool TokenPresent, bool AccountPresent, bool RoutingReady)
    {
        internal static Observation Capture(long sequence, Operation operation, bool qualifiedHost,
            JsonElement frame, bool rejected = false)
        {
            var result = Property(frame, "result");
            var parameters = Property(frame, "params");
            var account = Property(result, "account");
            var mode = operation switch
            {
                Operation.AccountUpdated => ReadString(parameters, "authMode"),
                Operation.AccountRead => ReadString(account, "type"),
                Operation.AuthTokenRead or Operation.AuthSummary => ReadString(result, "authMethod"),
                _ => null,
            };
            return new(sequence, operation, qualifiedHost,
                operation == Operation.AccountUpdated ? Response.Notification : rejected ? Response.RouteRejected :
                Property(frame, "error").ValueKind == JsonValueKind.Object ? Response.RpcError : Response.Reply,
                mode switch { null => AuthMode.Unspecified, "chatgpt" => AuthMode.ChatGpt,
                    "chatgptAuthTokens" => AuthMode.ChatGptExternalTokens,
                    "apiKey" or "apikey" => AuthMode.ApiKey, _ => AuthMode.Other },
                operation == Operation.AuthTokenRead && Property(result, "authToken") is { ValueKind: JsonValueKind.String } token &&
                    !token.ValueEquals(string.Empty),
                operation == Operation.AccountRead && account.ValueKind == JsonValueKind.Object,
                operation == Operation.AccountUpdated && ReadString(parameters, "reason") == "workspaceRoutingReady");
        }
    }
}

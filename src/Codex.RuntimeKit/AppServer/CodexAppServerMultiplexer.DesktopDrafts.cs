using System.Text.Json.Nodes;

namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    internal const string DesktopDraftStartField = "codex_runtime_kit.draft_start";
    private const string UnverifiedDraftStart = "The chat draft's connection could not be verified. Reopen the draft before sending.";
    private readonly Dictionary<string, DesktopDraftStart> _desktopDraftStarts = new(StringComparer.Ordinal);
    private bool _requireDesktopDraftStart;

    private enum DesktopDraftRejection
    {
        MarkerOutsideStart,
        MarkerMissing,
        MarkerMalformed,
        GrantMismatch,
        GrantStale,
        ClaimChanged,
    }

    internal void RequireDesktopDraftStarts()
    {
        lock (_selection) _requireDesktopDraftStart = true;
    }

    internal string? IssueDesktopDraftStart(Guid connection, long admissionRevision, string draftId, Guid? pinnedProfile)
    {
        if (!IsDesktopDraftId(draftId)) return null;
        lock (_selection)
        {
            if (admissionRevision != _membershipRevision || !OwnsDesktopConnection(connection) ||
                _desktopThread is not null || _desktopDraftId != draftId || _desktopDraftProfile != pinnedProfile)
                return null;
            var profile = pinnedProfile ?? _defaultProfile;
            if (!_enabledProfiles.Contains(profile)) return null;
            var now = _draftTimeProvider.GetUtcNow();
            DesktopDraftTicket? previousTicket = null;
            if (_desktopDraftStarts.TryGetValue(draftId, out var issued))
            {
                if (issued.Claimed) return null;
                if (issued.Connection == connection && issued.AdmissionRevision == admissionRevision && issued.Profile == profile)
                {
                    if (issued.Ticket.Expires > now.AddSeconds(30)) return issued.Ticket.Value;
                    // The native host can still be preparing a start with the previous ticket.
                    if (issued.Ticket.Expires > now) previousTicket = issued.Ticket;
                }
            }
            else if (_desktopDraftStarts.Count >= 64)
            {
                var oldest = _desktopDraftStarts.MinBy(entry => entry.Value.Ticket.Expires);
                _desktopDraftStarts.Remove(oldest.Key);
            }
            var ticket = new DesktopDraftTicket(Guid.NewGuid().ToString("N"), now.AddMinutes(2));
            _desktopDraftStarts[draftId] = new(draftId, connection, profile, admissionRevision, ticket, previousTicket);
            return ticket.Value;
        }
    }

    private DesktopDraftStart? ClaimDesktopDraftStart(string method, JsonObject request, Guid? connection)
    {
        JsonNode? value = null;
        var config = request["config"] as JsonObject;
        var supplied = config?.TryGetPropertyValue(DesktopDraftStartField, out value) == true;
        if (method != "thread/start" || connection is not { } desktop)
        {
            if (supplied) throw RejectDraftStart(DesktopDraftRejection.MarkerOutsideStart);
            return null;
        }
        lock (_selection)
        {
            if (!supplied)
            {
                if (!_requireDesktopDraftStart) return null;
                throw RejectDraftStart(DesktopDraftRejection.MarkerMissing);
            }
            if (value is not JsonObject marker || marker.Count != 2 ||
                marker["draftId"] is not JsonValue id || !id.TryGetValue<string>(out var draftId) || !IsDesktopDraftId(draftId) ||
                marker["ticket"] is not JsonValue token || !token.TryGetValue<string>(out var ticket) || ticket.Length != 32)
                throw RejectDraftStart(DesktopDraftRejection.MarkerMalformed);
            if (!_desktopDraftStarts.TryGetValue(draftId, out var issued) || issued.Claimed ||
                issued.Connection != desktop)
                throw RejectDraftStart(DesktopDraftRejection.GrantMismatch);

            var selected = issued.Ticket;
            if (selected.Value != ticket)
            {
                if (issued.PreviousTicket is not { } previous || previous.Value != ticket)
                    throw RejectDraftStart(DesktopDraftRejection.GrantMismatch);
                selected = previous;
            }
            var claimed = issued with { Ticket = selected, PreviousTicket = null, Claimed = true };
            if (!IsCurrentDesktopDraftStart(claimed))
                throw RejectDraftStart(DesktopDraftRejection.GrantStale);

            // This marker belongs to the Desktop transport, not the worker or its configuration.
            config!.Remove(DesktopDraftStartField);
            if (config.Count == 0) request.Remove("config");
            _desktopDraftStarts[draftId] = claimed;
            return claimed;
        }
    }

    private void VerifyDesktopDraftStart(DesktopDraftStart claimed)
    {
        lock (_selection)
            if (!_desktopDraftStarts.TryGetValue(claimed.DraftId, out var issued) || issued != claimed ||
                !IsCurrentDesktopDraftStart(claimed))
                throw RejectDraftStart(DesktopDraftRejection.ClaimChanged);
    }

    private static CodexMultiplexerException RejectDraftStart(DesktopDraftRejection reason) =>
        new($"{UnverifiedDraftStart} (draft.{reason})");

    private bool IsCurrentDesktopDraftStart(DesktopDraftStart issued) =>
        issued.AdmissionRevision == _membershipRevision && issued.Ticket.Expires > _draftTimeProvider.GetUtcNow() &&
        _enabledProfiles.Contains(issued.Profile) && OwnsDesktopConnection(issued.Connection);

    private bool OwnsDesktopConnection(Guid connection) =>
        Volatile.Read(ref _desktop) is { Initialized: true } client && client.Id == connection;

    internal static bool IsDesktopDraftId(string? id) => id is { Length: 36 } && Guid.TryParseExact(id, "D", out var guid) &&
        guid != Guid.Empty && string.Equals(id, guid.ToString("D"), StringComparison.Ordinal);

    private readonly record struct DesktopDraftTicket(string Value, DateTimeOffset Expires);

    private sealed record DesktopDraftStart(string DraftId, Guid Connection, Guid Profile, long AdmissionRevision,
        DesktopDraftTicket Ticket, DesktopDraftTicket? PreviousTicket, bool Claimed = false);
}

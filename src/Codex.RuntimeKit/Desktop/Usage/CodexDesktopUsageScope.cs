using System.Text;
using Codex.RuntimeKit.Configuration;

namespace Codex.RuntimeKit.Desktop.Usage;

/// <summary>Identifies one verified API presentation in an owned multi-provider Desktop.</summary>
public sealed record CodexDesktopUsageScope(Guid ConnectionId, long AdmissionRevision, Guid ProfileId, string ConfigurationRevision)
{
    public Guid? LogicalThreadId { get; init; }
    public int? ThreadGeneration { get; init; }
    public long? DesktopViewRevision { get; init; }
    public bool IsPinnedDraft { get; init; }

    internal string Marker => CodexProfileRevisionStore.Hash(Encoding.UTF8.GetBytes(FormattableString.Invariant(
        $"{ConnectionId:N}:{AdmissionRevision}:{ProfileId:N}:{ConfigurationRevision}:{LogicalThreadId:N}:{ThreadGeneration}:{DesktopViewRevision}:{IsPinnedDraft}")));
}

/// <summary>Local identity check for a provider observation. Only the scope marker goes to the renderer.</summary>
public sealed record CodexDesktopApiUsageBinding(CodexDesktopUsageScope Scope, Guid CredentialReference, string CredentialRevision);

using Codex.RuntimeKit.Desktop.Extensions;
using Codex.RuntimeKit.Desktop.Usage;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexDesktopManagedProfileAttachmentTests
{
    [Fact]
    public void UsageScopeChangesWithEveryPresentationIdentityBoundary()
    {
        var scope = new CodexDesktopUsageScope(Guid.NewGuid(), 1, Guid.NewGuid(), new('a', 64));

        Assert.Matches("^[0-9a-f]{64}$", scope.Marker);
        Assert.Equal(scope.Marker, (scope with { }).Marker);
        Assert.NotEqual(scope.Marker, (scope with { AdmissionRevision = 3 }).Marker);
        Assert.NotEqual(scope.Marker, (scope with { ProfileId = Guid.NewGuid() }).Marker);
        Assert.NotEqual(scope.Marker, (scope with { ConnectionId = Guid.NewGuid() }).Marker);
        Assert.NotEqual(scope.Marker, (scope with { ConfigurationRevision = new('b', 64) }).Marker);
    }

    [Fact]
    public void EmbeddedSelectorTemplateMatchesTheReviewedHash()
    {
        using var stream = typeof(CodexDesktopManagedProfileAttachment).Assembly
            .GetManifestResourceStream(CodexDesktopManagedProfileAttachment.ResourceName);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        var template = reader.ReadToEnd().ReplaceLineEndings("\n");
        Assert.Equal(CodexDesktopManagedProfileAttachment.TemplateSha256, CodexDesktopExtensionHost.ComputeSha256(template));
    }
}

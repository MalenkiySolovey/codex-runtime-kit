using System.Text.Json;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Lifecycle;
using Codex.RuntimeKit.Lifecycle;
using Codex.RuntimeKit.Tests.TestSupport;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexDesktopThreadScopeTests
{
    [Fact]
    public void SharedWorkspaceAdmitsOnlyBoundThreadsAndRetainsTheActiveWriter()
    {
        using var directory = new TemporaryDirectory();
        var owner = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var bindings = new CodexThreadBindings(new(directory.Path));
        var ownerThread = Guid.NewGuid();
        var foreignThread = Guid.NewGuid();
        var revision = Revision(owner);
        bindings.BindNativeThread(ownerThread, revision);
        bindings.BindNativeThread(foreignThread, Revision(foreign));
        using var scope = new CodexDesktopThreadScope(bindings, revision, "openai", null, Guid.NewGuid());

        Assert.False(scope.TryAdmit(Request(1, "thread/resume", new { threadId = foreignThread })));
        Assert.False(scope.TryAdmit(Request(2, "thread/resume", new { threadId = ownerThread, modelProvider = "another" })));
        Assert.True(scope.TryAdmit(Request(3, "thread/list", new { })));

        var list = JsonSerializer.SerializeToElement(new { id = 3, result = new { data = new[] { new { id = ownerThread }, new { id = foreignThread } } } });
        using var response = JsonDocument.Parse(scope.InspectNativeFrame(list, JsonSerializer.SerializeToUtf8Bytes(list))!.Value);
        Assert.Equal(ownerThread, response.RootElement.GetProperty("result").GetProperty("data")[0].GetProperty("id").GetGuid());
        Assert.Single(response.RootElement.GetProperty("result").GetProperty("data").EnumerateArray());

        Assert.True(scope.TryAdmit(Request(4, "turn/start", new { threadId = ownerThread })));
        Assert.ThrowsAny<IOException>(() => bindings.AcquireThreadWriter(ownerThread, owner));
        Assert.True(scope.TryAdmit(Request(5, "turn/interrupt", new { threadId = ownerThread })));
        using var replacedCredential = new CodexDesktopThreadScope(bindings,
            revision with { CredentialRevision = "another-revision" }, "openai", null, Guid.NewGuid());
        Assert.False(replacedCredential.TryAdmit(Request(6, "thread/resume", new { threadId = ownerThread })));
        var completed = JsonSerializer.SerializeToElement(new { method = "turn/completed", @params = new { threadId = ownerThread } });
        Assert.NotNull(scope.InspectNativeFrame(completed, JsonSerializer.SerializeToUtf8Bytes(completed)));
        using var writer = bindings.AcquireThreadWriter(ownerThread, owner);
    }

    private static CodexProfileRevision Revision(Guid profileId) =>
        new(profileId, profileId, "credential", "route", "runtime", "source", "config", null, null, "config.toml", "revision");

    [Fact]
    public void ResumeFillsTheBoundDefaultAndPreservesExplicitModelSelections()
    {
        using var directory = new TemporaryDirectory();
        var owner = Guid.NewGuid();
        var thread = Guid.NewGuid();
        var bindings = new CodexThreadBindings(new(directory.Path));
        var revision = Revision(owner);
        bindings.BindNativeThread(thread, revision);
        using var scope = new CodexDesktopThreadScope(bindings, revision, "openai", "new-model", Guid.NewGuid());

        var implicitModel = Request(1, "thread/resume", new { threadId = thread });
        using var forwarded = JsonDocument.Parse(scope.ApplyResumeDefault(implicitModel, JsonSerializer.SerializeToUtf8Bytes(implicitModel)));
        Assert.Equal("new-model", forwarded.RootElement.GetProperty("params").GetProperty("model").GetString());

        var explicitModel = Request(2, "thread/resume", new { threadId = thread, model = "selected-model" });
        var payload = JsonSerializer.SerializeToUtf8Bytes(explicitModel);
        Assert.True(scope.ApplyResumeDefault(explicitModel, payload).Span.SequenceEqual(payload));
    }

    private static JsonElement Request(int id, string method, object parameters) =>
        JsonSerializer.SerializeToElement(new { id, method, @params = parameters });
}

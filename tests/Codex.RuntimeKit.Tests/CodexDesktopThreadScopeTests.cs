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

    [Fact]
    public void OnlySuccessfulNativeSubscriptionsAreRestoredAfterAnIdleReplacement()
    {
        using var directory = new TemporaryDirectory();
        var revision = Revision(Guid.NewGuid());
        var thread = Guid.NewGuid();
        var bindings = new CodexThreadBindings(new(directory.Path));
        bindings.BindNativeThread(thread, revision);
        using var scope = new CodexDesktopThreadScope(bindings, revision, "openai", null, Guid.NewGuid());
        var subscriptions = new List<(Guid Id, bool Subscribed)>();
        void Observe(JsonElement frame) => scope.InspectNativeFrame(frame, JsonSerializer.SerializeToUtf8Bytes(frame),
            setSubscription: (id, subscribed) => subscriptions.Add((id, subscribed)));

        Assert.True(scope.TryAdmit(Request(1, "thread/resume", new { threadId = thread })));
        Observe(JsonSerializer.SerializeToElement(new { id = 1, result = new { thread = new { id = thread } } }));
        Assert.True(scope.TryAdmit(Request(2, "thread/unsubscribe", new { threadId = thread })));
        Observe(JsonSerializer.SerializeToElement(new { id = 2, error = new { code = -32600 } }));
        Assert.Single(subscriptions);
        Assert.True(scope.TryAdmit(Request(3, "thread/unsubscribe", new { threadId = thread })));
        Observe(JsonSerializer.SerializeToElement(new { id = 3, result = new { status = "unsubscribed" } }));

        Assert.Equal([(thread, true), (thread, false)], subscriptions);
    }

    [Fact]
    public void SuccessfulThreadSelectionsTakePrecedenceOverAChangedProfileDefault()
    {
        using var directory = new TemporaryDirectory();
        var revision = Revision(Guid.NewGuid());
        var thread = Guid.NewGuid();
        var bindings = new CodexThreadBindings(new(directory.Path));
        using var first = new CodexDesktopThreadScope(bindings, revision, "openai", "profile-model", Guid.NewGuid());
        void Observe(JsonElement frame) => first.InspectNativeFrame(frame, JsonSerializer.SerializeToUtf8Bytes(frame));

        Assert.True(first.TryAdmit(Request(1, "thread/start", new { model = "picked-model" })));
        Observe(JsonSerializer.SerializeToElement(new { id = 1, result = new { thread = new { id = thread } } }));
        Assert.True(first.TryAdmit(Request(2, "turn/start", new { threadId = thread, model = "rejected-model", effort = "max" })));
        Observe(JsonSerializer.SerializeToElement(new { id = 2, error = new { code = -32600 } }));
        Assert.Equal(new CodexDesktopThreadScope.ModelSelection("picked-model", null), first.GetSelection(thread));
        Assert.True(first.TryAdmit(Request(3, "turn/start", new { threadId = thread, effort = "high" })));
        Observe(JsonSerializer.SerializeToElement(new { id = 3, result = new { turn = new { id = Guid.NewGuid() } } }));

        using var successor = new CodexDesktopThreadScope(bindings, revision, "openai", "new-default", Guid.NewGuid());
        successor.RecordSelection(thread, first.GetSelection(thread));
        var resume = Request(4, "thread/resume", new { threadId = thread });
        using var restored = JsonDocument.Parse(successor.ApplyResumeDefault(resume, JsonSerializer.SerializeToUtf8Bytes(resume)));
        Assert.Equal("picked-model", restored.RootElement.GetProperty("params").GetProperty("model").GetString());
        Assert.Equal("high", successor.GetSelection(thread).Effort);
    }

    private static JsonElement Request(int id, string method, object parameters) =>
        JsonSerializer.SerializeToElement(new { id, method, @params = parameters });
}

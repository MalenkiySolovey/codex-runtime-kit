using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Desktop.Lifecycle;
using Codex.RuntimeKit.Lifecycle;
using Codex.RuntimeKit.Tests.TestSupport;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexThreadBindingReplacementTests
{
    [Fact]
    public void MainWorkspaceSharesNativeRolloutsAndSqliteWithoutExposingNativeAuth()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TemporaryDirectory();
        var primary = Path.Combine(directory.Path, "primary");
        var managed = Path.Combine(directory.Path, "managed");
        Directory.CreateDirectory(primary);
        File.WriteAllText(Path.Combine(primary, "auth.json"), "{}");

        var workspace = new CodexManagedWorkspace(managed, primary, primary);
        try
        {
            workspace.ValidateCredentialStorage();
            Assert.Equal(primary, workspace.SqliteHome);
            Assert.False(File.Exists(Path.Combine(workspace.RootDirectory, "auth.json")));
            var saved = Path.Combine(primary, "sessions", "rollout.jsonl");
            var alias = Path.Combine(workspace.SessionsDirectory, "rollout.jsonl");
            File.WriteAllText(saved, "synthetic history");
            Assert.Equal("synthetic history", File.ReadAllText(alias));
            Assert.Equal(saved, workspace.ResolveRolloutPath(alias));
            Assert.Equal(saved, workspace.ResolveRolloutPath(saved));
            Assert.Throws<InvalidDataException>(() => workspace.ResolveRolloutPath(Path.Combine(primary, "outside.jsonl")));

            var archive = Path.Combine(workspace.ArchivedSessionsDirectory, "rollout.jsonl");
            File.Move(alias, archive);
            Assert.Equal("synthetic history", File.ReadAllText(Path.Combine(primary, "archived_sessions", "rollout.jsonl")));
            Assert.Equal("{}", File.ReadAllText(Path.Combine(primary, "auth.json")));
        }
        finally
        {
            Directory.Delete(workspace.SessionsDirectory);
            Directory.Delete(workspace.ArchivedSessionsDirectory);
            Directory.Delete(workspace.NativeWriterLocksDirectory);
        }
    }

    [Fact]
    public void MainWorkspaceRejectsAnExistingUnownedConversationDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TemporaryDirectory();
        var primary = Path.Combine(directory.Path, "primary");
        var managed = Path.Combine(directory.Path, "managed");
        Directory.CreateDirectory(primary);
        var unowned = Path.Combine(managed, "sessions");
        Directory.CreateDirectory(unowned);
        File.WriteAllText(Path.Combine(unowned, "unowned.jsonl"), "original data");

        Assert.Throws<InvalidDataException>(() => new CodexManagedWorkspace(managed, primary, primary));
        Assert.Equal("original data", File.ReadAllText(Path.Combine(unowned, "unowned.jsonl")));
    }

    [Fact]
    public void NativeReplacementAdvancesGenerationAndUsesTargetAuthorizationMetadata()
    {
        using var directory = new TemporaryDirectory();
        var workspace = new CodexManagedWorkspace(directory.Path);
        var bindings = new CodexThreadBindings(workspace);
        var thread = Guid.NewGuid();
        var source = Revision(Guid.NewGuid(), "source-credential", "source-route", "source-revision");
        var target = Revision(Guid.NewGuid(), "target-credential", "target-route", "target-revision");
        var original = bindings.BindNativeThread(thread, source);

        using var writer = bindings.AcquireThreadWriter(thread, source.ProfileId);
        var prepared = bindings.BeginNativeReplacement(thread, original, source, target, Identity(1), writer);
        Assert.Equal(original, bindings.Resolve(thread, source));
        Assert.Throws<InvalidOperationException>(() => bindings.CommitNativeReplacement(prepared, writer));
        var armed = bindings.ArmReplacementTarget(prepared, Identity(2), writer);
        var replacement = bindings.CommitNativeReplacement(armed, writer);

        Assert.Equal(thread, replacement.ThreadId);
        Assert.Equal(target.ProfileId, replacement.ProfileId);
        Assert.Equal(original.Generation + 1, replacement.Generation);
        Assert.Equal(original.ParentThreadId, replacement.ParentThreadId);
        Assert.Equal(target.CredentialReference, replacement.CredentialReference);
        Assert.Equal(target.CredentialRevision, replacement.CredentialRevision);
        Assert.Equal(target.RouteRevision, replacement.RouteRevision);
        Assert.Equal(target.RevisionId, replacement.InitialProfileRevisionId);
        Assert.Equal(replacement, bindings.Resolve(thread, target));
        Assert.Equal(armed, new CodexThreadBindings(workspace).ReadReplacementIntent(thread));
        Assert.Throws<UnauthorizedAccessException>(() => bindings.Resolve(thread, source));
        bindings.ClearReplacementIntent(armed, writer);
        Assert.False(bindings.HasPendingReplacement(thread));
    }

    [Fact]
    public void NativeReplacementRejectsAStaleAdmissionBindingWithoutChangingOwner()
    {
        using var directory = new TemporaryDirectory();
        var workspace = new CodexManagedWorkspace(directory.Path);
        var bindings = new CodexThreadBindings(workspace);
        var thread = Guid.NewGuid();
        var source = Revision(Guid.NewGuid(), "source-credential", "source-route", "source-revision");
        var target = Revision(Guid.NewGuid(), "target-credential", "target-route", "target-revision");
        var original = bindings.BindNativeThread(thread, source);
        var stale = original with { Generation = original.Generation + 1 };

        using var writer = bindings.AcquireThreadWriter(thread, source.ProfileId);
        Assert.Throws<InvalidOperationException>(() =>
            bindings.BeginNativeReplacement(thread, stale, source, target, Identity(1), writer));

        var current = bindings.Resolve(thread, source);
        Assert.Equal(original, current);
        Assert.Null(bindings.ReadReplacementIntent(thread));
    }

    [Fact]
    public void RetiredSourceIntentRoundTripsAndCannotArmSourceRollback()
    {
        using var directory = new TemporaryDirectory();
        var workspace = new CodexManagedWorkspace(directory.Path);
        var thread = Guid.NewGuid();
        var source = Revision(Guid.NewGuid(), "source-credential", "source-route", "source-revision");
        var target = Revision(Guid.NewGuid(), "target-credential", "target-route", "target-revision");
        var bindings = new CodexThreadBindings(workspace);
        var original = bindings.BindNativeThread(thread, source);
        using var lease = bindings.AcquireThreadWriter(thread, source.ProfileId);
        var identity = Identity(1);
        var pending = bindings.BeginNativeReplacement(thread, original, source, target, identity, lease, sourceAlreadyReleased: true);

        Assert.True(pending.SourceAlreadyReleased);
        Assert.Equal(identity, pending.SourceWriter);
        Assert.Equal(pending, new CodexThreadBindings(workspace).ReadReplacementIntent(thread));
        Assert.Throws<InvalidOperationException>(() => bindings.ArmReplacementRollback(pending, Identity(2), lease));
        var armed = bindings.ArmReplacementTarget(pending, Identity(3), lease);
        Assert.True(armed.SourceAlreadyReleased);
        Assert.Equal(armed.Target, bindings.CommitNativeReplacement(armed, lease));
    }

    [Fact]
    public void PendingIntentSurvivesLeaseReleaseAndOtherManagedClientsCanOnlyRead()
    {
        using var directory = new TemporaryDirectory();
        var workspace = new CodexManagedWorkspace(directory.Path);
        var bindings = new CodexThreadBindings(workspace);
        var thread = Guid.NewGuid();
        var source = Revision(Guid.NewGuid(), "source-credential", "source-route", "source-revision");
        var target = Revision(Guid.NewGuid(), "target-credential", "target-route", "target-revision");
        var original = bindings.BindNativeThread(thread, source);
        using (var writer = bindings.AcquireThreadWriter(thread, source.ProfileId))
            bindings.BeginNativeReplacement(thread, original, source, target, Identity(1), writer);

        var reopened = new CodexThreadBindings(workspace);
        var turnBlocked = Assert.Throws<CodexMultiplexerException>(() => reopened.AcquireTurn(thread, source.ProfileId,
            source, source.RevisionId, Guid.NewGuid(), Guid.NewGuid()));
        Assert.True(turnBlocked.OutcomeUncertain);
        Assert.Throws<CodexMultiplexerException>(() => reopened.AcquireThreadWriter(thread, source.ProfileId));
        using var scope = new CodexDesktopThreadScope(reopened, source, "openai", null, Guid.NewGuid());
        Assert.True(scope.TryAdmit(Request("thread/read")));
        Assert.True(scope.TryAdmit(Request("thread/goal/get")));
        Assert.False(scope.TryAdmit(Request("thread/resume")));
        Assert.False(scope.TryAdmit(Request("thread/archive")));

        System.Text.Json.JsonElement Request(string method) =>
            System.Text.Json.JsonSerializer.SerializeToElement(new { method, @params = new { threadId = thread } });
    }

    [Fact]
    public void AWriterLeaseForAnotherThreadCannotAdvanceAReplacement()
    {
        using var directory = new TemporaryDirectory();
        var bindings = new CodexThreadBindings(new(directory.Path));
        var thread = Guid.NewGuid();
        var other = Guid.NewGuid();
        var source = Revision(Guid.NewGuid(), "source-credential", "source-route", "source-revision");
        var target = Revision(Guid.NewGuid(), "target-credential", "target-route", "target-revision");
        var original = bindings.BindNativeThread(thread, source);
        bindings.BindNativeThread(other, source);

        using var writer = bindings.AcquireThreadWriter(other, source.ProfileId);
        Assert.Throws<InvalidOperationException>(() =>
            bindings.BeginNativeReplacement(thread, original, source, target, Identity(1), writer));
        Assert.Null(bindings.ReadReplacementIntent(thread));
    }

    [Fact]
    public void LogicalReplacementMovesOnceAndAllNativeAliasesResolveAfterRestart()
    {
        using var directory = new TemporaryDirectory();
        var workspace = new CodexManagedWorkspace(directory.Path);
        var bindings = new CodexThreadBindings(workspace);
        var root = Guid.NewGuid();
        var middle = Guid.NewGuid();
        var final = Guid.NewGuid();
        var a = Revision(Guid.NewGuid(), "a", "a", "a");
        var b = Revision(Guid.NewGuid(), "b", "b", "b");
        var c = Revision(Guid.NewGuid(), "c", "c", "c");
        var first = bindings.BindNativeThread(root, a);
        var second = Replace(first, b, middle);
        var third = Replace(second, c, final);

        var restarted = new CodexThreadBindings(workspace);
        Assert.Equal(root, third.LogicalThreadId);
        Assert.Equal(middle, third.ParentThreadId);
        Assert.Equal(3, third.Generation);
        Assert.Equal(final, restarted.CurrentNativeIdOf(root));
        Assert.Equal(final, restarted.CurrentNativeIdOf(middle));
        Assert.Equal(final, restarted.CurrentNativeIdOf(final));
        Assert.Collection(restarted.ReadLogicalThread(root)!.History,
            step => Assert.Equal((root, middle, true), (step.SourceNativeId, step.TargetNativeId, step.Committed)),
            step => Assert.Equal((middle, final, true), (step.SourceNativeId, step.TargetNativeId, step.Committed)));
        Assert.Throws<CodexMultiplexerException>(() => restarted.AcquireThreadWriter(root, a.ProfileId));
        using var writer = restarted.AcquireThreadWriter(final, c.ProfileId);
        Assert.ThrowsAny<IOException>(() => bindings.AcquireReplacementRecoveryWriter(root));

        CodexThreadBinding Replace(CodexThreadBinding source, CodexProfileRevision target, Guid destination)
        {
            using var lease = bindings.AcquireThreadWriter(source.ThreadId, source.ProfileId);
            var intent = bindings.BeginLogicalReplacement(source, target.ProfileId, "synthetic", Identity(2), originalCreatedAt: 1796169728L, lease);
            Assert.Equal(source.ThreadId, bindings.CurrentNativeIdOf(root));
            intent = bindings.RecordLogicalDestination(intent, destination, lease);
            Assert.Throws<InvalidOperationException>(() => bindings.CommitLogicalReplacement(intent, source, target, lease));
            intent = bindings.ArmLogicalSourceArchive(intent, lease);
            var replacement = bindings.CommitLogicalReplacement(intent, source, target, lease);
            Assert.Equal(destination, bindings.CurrentNativeIdOf(root));
            Assert.Throws<CodexMultiplexerException>(() => bindings.RequireNoPendingReplacement(destination));
            bindings.FinishLogicalReplacement(intent with { Committed = true }, lease);
            return replacement;
        }
    }

    [Fact]
    public void LogicalReplacementRecoversUncommittedDestinationWithoutMovingTheOriginal()
    {
        using var directory = new TemporaryDirectory();
        var workspace = new CodexManagedWorkspace(directory.Path);
        var bindings = new CodexThreadBindings(workspace);
        var root = Guid.NewGuid();
        var destination = Guid.NewGuid();
        var source = Revision(Guid.NewGuid(), "a", "a", "a");
        var original = bindings.BindNativeThread(root, source);
        CodexLogicalReplacementIntent pending;
        using (var lease = bindings.AcquireThreadWriter(root, source.ProfileId))
        {
            pending = bindings.BeginLogicalReplacement(original, Guid.NewGuid(), "synthetic", Identity(2), originalCreatedAt: 1796169728L, lease);
            pending = bindings.RecordLogicalDestination(pending, destination, lease);
            pending = bindings.ArmLogicalSourceArchive(pending, lease);
        }

        var restarted = new CodexThreadBindings(workspace);
        Assert.Equal(root, restarted.CurrentNativeIdOf(root));
        Assert.Equal(pending, restarted.ReadLogicalThread(root)?.Pending);
        Assert.Throws<CodexMultiplexerException>(() => restarted.AcquireThreadWriter(root, source.ProfileId));
        using (var lease = restarted.AcquireReplacementRecoveryWriter(root))
            restarted.FinishLogicalReplacement(pending, lease);
        Assert.Equal(original, restarted.Find(root));
        Assert.Null(restarted.Find(destination));
        Assert.False(Assert.Single(restarted.ReadLogicalThread(root)!.History).Committed);
    }

    private static CodexThreadWriterIdentity Identity(int pid) => new(pid, DateTimeOffset.UtcNow, Environment.ProcessPath!);

    private static CodexProfileRevision Revision(Guid profile, string credential, string route, string revision) =>
        new(profile, Guid.NewGuid(), credential, route, "runtime", "source", "effective", null, null,
            "config.toml", revision);
}

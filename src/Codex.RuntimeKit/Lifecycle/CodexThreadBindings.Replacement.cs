using System.Text.Json;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;

namespace Codex.RuntimeKit.Lifecycle;

internal sealed record CodexThreadWriterIdentity(int ProcessId, DateTimeOffset StartedAt, string ExecutablePath);

// Source is either a possible writer or a previously retired one. Each resume is armed before dispatch.
internal sealed record CodexThreadReplacementIntent(int Version, Guid TransactionId, CodexThreadBinding Source,
    CodexThreadBinding Target, CodexThreadWriterIdentity SourceWriter, CodexThreadWriterIdentity? TargetWriter = null,
    CodexThreadWriterIdentity? RestoringSourceWriter = null)
{
    public bool SourceAlreadyReleased { get; init; }
}

public sealed partial class CodexThreadBindings
{
    private const int LiveReplacementIntentVersion = 1;
    private const int RetiredReplacementIntentVersion = 2;
    private const int MaxReplacementIntentBytes = 16 * 1024;

    internal CodexThreadReplacementIntent BeginNativeReplacement(Guid thread, CodexThreadBinding expected,
        CodexProfileRevision source, CodexProfileRevision target, CodexThreadWriterIdentity sourceWriter, IDisposable writer,
        bool sourceAlreadyReleased = false)
    {
        VerifyWriterLease(thread, writer);
        if (Resolve(thread, source) != expected)
            throw new InvalidOperationException("The native thread binding changed during replacement admission.");
        var replacement = expected with
        {
            ProfileId = target.ProfileId,
            Generation = checked(expected.Generation + 1),
            CredentialReference = target.CredentialReference,
            CredentialRevision = target.CredentialRevision,
            RouteRevision = target.RouteRevision,
            InitialProfileRevisionId = target.RevisionId,
        };
        var intent = new CodexThreadReplacementIntent(sourceAlreadyReleased ? RetiredReplacementIntentVersion : LiveReplacementIntentVersion,
            Guid.NewGuid(), expected, replacement, sourceWriter)
        { SourceAlreadyReleased = sourceAlreadyReleased };
        ValidateReplacementIntent(thread, intent);
        var path = ReplacementIntentPath(thread);
        Directory.CreateDirectory(_workspace.ReplacementIntentsDirectory);
        WriteReplacementFile(path, intent, overwrite: false, MaxReplacementIntentBytes);
        return intent;
    }

    internal CodexThreadReplacementIntent ArmReplacementTarget(CodexThreadReplacementIntent intent,
        CodexThreadWriterIdentity target, IDisposable writer)
    {
        if (intent.TargetWriter is not null || intent.RestoringSourceWriter is not null)
            throw new InvalidOperationException("The target can only be armed from the prepared replacement.");
        return AdvanceReplacementIntent(intent, intent with { TargetWriter = target }, writer);
    }

    internal CodexThreadReplacementIntent ArmReplacementRollback(CodexThreadReplacementIntent intent,
        CodexThreadWriterIdentity source, IDisposable writer)
    {
        if (intent.SourceAlreadyReleased || intent.RestoringSourceWriter is not null)
            throw new InvalidOperationException("The source writer cannot be restored for this replacement.");
        return AdvanceReplacementIntent(intent, intent with { RestoringSourceWriter = source }, writer);
    }

    private CodexThreadReplacementIntent AdvanceReplacementIntent(CodexThreadReplacementIntent expected,
        CodexThreadReplacementIntent next, IDisposable writer)
    {
        var thread = expected.Source.ThreadId;
        VerifyReplacementLease(expected, writer);
        if (ReadBinding(thread) != expected.Source)
            throw new InvalidOperationException("The native thread binding changed before writer admission.");
        ValidateReplacementIntent(thread, next);
        WriteReplacementFile(ReplacementIntentPath(thread), next, overwrite: true, MaxReplacementIntentBytes);
        return next;
    }

    internal CodexThreadBinding CommitNativeReplacement(CodexThreadReplacementIntent intent, IDisposable writer)
    {
        var thread = intent.Source.ThreadId;
        VerifyReplacementLease(intent, writer);
        if (intent.TargetWriter is null || intent.RestoringSourceWriter is not null || ReadBinding(thread) != intent.Source)
            throw new InvalidOperationException("The native thread replacement is not eligible for publication.");

        // Binding rename is the only commit point. No subsequent cleanup may revert it.
        WriteReplacementFile(BindingPath(thread), intent.Target, overwrite: true);
        return intent.Target;
    }

    internal void ClearReplacementIntent(CodexThreadReplacementIntent intent, IDisposable writer)
    {
        var thread = intent.Source.ThreadId;
        VerifyReplacementLease(intent, writer);
        if (!MatchesReplacementOwner(intent, ReadBinding(thread)))
            throw new InvalidOperationException("The persisted binding does not match this replacement.");
        File.Delete(ReplacementIntentPath(thread));
    }

    internal static bool MatchesReplacementOwner(CodexThreadReplacementIntent intent, CodexThreadBinding binding) =>
        binding == intent.Source || (binding == intent.Target && intent.TargetWriter is not null && intent.RestoringSourceWriter is null);

    internal CodexThreadReplacementIntent? ReadReplacementIntent(Guid thread)
    {
        var path = ReplacementIntentPath(thread);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is 0 or > MaxReplacementIntentBytes)
                throw new InvalidDataException("The persisted native thread replacement has an invalid length.");
            var intent = JsonSerializer.Deserialize<CodexThreadReplacementIntent>(stream);
            if (intent is null) throw new InvalidDataException("The persisted native thread replacement is missing.");
            ValidateReplacementIntent(thread, intent);
            return intent;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal bool HasPendingReplacement(Guid thread)
    {
        try { _ = File.GetAttributes(ReplacementIntentPath(thread)); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return true; }
    }

    // Shutdown must not interpret an unreadable directory or orphaned journal as an empty one.
    internal void RequireResolvedReplacementsForShutdown()
    {
        var native = _workspace.ReplacementIntentsDirectory;
        var logical = _workspace.LogicalReplacementsDirectory;
        foreach (var entry in ReadJournalDirectory(native))
        {
            if (!CodexProfileRevisionStore.PathEquals(entry, logical)) throw Unresolved();
            foreach (var journal in ReadJournalDirectory(logical, required: true))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(journal), "D", out var id) ||
                    id == Guid.Empty || !CodexProfileRevisionStore.PathEquals(journal, LogicalStatePath(id)) ||
                    ReadLogicalState(id) is not { Pending: null })
                    throw Unresolved();
            }
        }

        static string[] ReadJournalDirectory(string path, bool required = false)
        {
            CodexProfileFiles.ValidateLocalPath(path);
            try { return Directory.GetFileSystemEntries(path); }
            catch (DirectoryNotFoundException) when (!required) { return []; }
        }

        static CodexMultiplexerException Unresolved() => new("A chat replacement is still unresolved.");
    }

    internal void RequireNoPendingReplacement(Guid thread)
    {
        RequireCurrentLogicalWriter(thread);
        if (HasPendingReplacement(thread))
            throw new CodexMultiplexerException("This chat has a pending replacement. Read its history or retry after recovery.", true);
    }

    internal IDisposable AcquireReplacementRecoveryWriter(Guid thread) => AcquireWriter(thread);

    private void VerifyReplacementLease(CodexThreadReplacementIntent intent, IDisposable writer)
    {
        var thread = intent.Source.ThreadId;
        VerifyWriterLease(thread, writer);
        if (ReadReplacementIntent(thread) != intent)
            throw new InvalidOperationException("The persisted native thread replacement changed.");
    }

    private void VerifyWriterLease(Guid thread, IDisposable writer)
    {
        if (writer is not FileStream stream || stream.SafeFileHandle.IsClosed ||
            !CodexProfileRevisionStore.PathEquals(stream.Name, WriterPath(LogicalIdOf(thread))))
            throw new InvalidOperationException("The native thread replacement requires its exclusive writer lease.");
    }

    private string ReplacementIntentPath(Guid thread)
    {
        if (thread == Guid.Empty) throw new ArgumentException("A native thread ID is required.", nameof(thread));
        var path = Path.Combine(_workspace.ReplacementIntentsDirectory, $"{thread:D}.json");
        CodexProfileFiles.ValidateLocalPath(path);
        return path;
    }

    private static void ValidateReplacementIntent(Guid thread, CodexThreadReplacementIntent intent)
    {
        if (intent.Version != (intent.SourceAlreadyReleased ? RetiredReplacementIntentVersion : LiveReplacementIntentVersion) ||
            intent.SourceAlreadyReleased && intent.RestoringSourceWriter is not null || intent.TransactionId == Guid.Empty ||
            !ValidBinding(intent.Source) || !ValidBinding(intent.Target) || intent.Source.ProfileId == intent.Target.ProfileId ||
            intent.Source.Generation == int.MaxValue || intent.Target.Generation != intent.Source.Generation + 1 ||
            intent.Source.ParentThreadId != intent.Target.ParentThreadId || !IsValidReplacementWriter(intent.SourceWriter) ||
            (intent.TargetWriter is { } target && (!IsValidReplacementWriter(target) || SameProcess(intent.SourceWriter, target))) ||
            (intent.RestoringSourceWriter is { } restored && (!IsValidReplacementWriter(restored) || SameProcess(intent.SourceWriter, restored) ||
                (intent.TargetWriter is { } previous && SameProcess(previous, restored)))))
            throw new InvalidDataException("The persisted native thread replacement could not be verified.");

        bool ValidBinding(CodexThreadBinding? value) => value is { Generation: > 0, CredentialReference: { } credential } &&
            value.ThreadId == thread && value.ParentThreadId != thread && value.ProfileId != Guid.Empty && credential != Guid.Empty &&
            !string.IsNullOrWhiteSpace(value.CredentialRevision) && !string.IsNullOrWhiteSpace(value.RouteRevision) &&
            !string.IsNullOrWhiteSpace(value.InitialProfileRevisionId);

        static bool SameProcess(CodexThreadWriterIdentity left, CodexThreadWriterIdentity right) =>
            left.ProcessId == right.ProcessId && left.StartedAt == right.StartedAt;
    }

    private static bool IsValidReplacementWriter(CodexThreadWriterIdentity? value) =>
        value is { ProcessId: > 0, ExecutablePath: { Length: > 0 } image } &&
        value.StartedAt > DateTimeOffset.UnixEpoch && Path.IsPathFullyQualified(image);

    private static void WriteReplacementFile<T>(string path, T value, bool overwrite, int? maxLength = null)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value);
                if (maxLength is { } maximum && stream.Length > maximum)
                    throw new InvalidDataException("The native thread replacement is too large to persist.");
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}

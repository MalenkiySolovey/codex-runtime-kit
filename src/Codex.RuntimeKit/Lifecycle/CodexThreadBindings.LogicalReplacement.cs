using System.Text.Json;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;

namespace Codex.RuntimeKit.Lifecycle;

/// <summary>Identities and outcome only; no transcript, configuration, or authorization material.</summary>
public sealed record CodexManagedThreadMigration(Guid TransactionId, Guid SourceNativeId, Guid TargetNativeId, bool Committed);

internal sealed record CodexLogicalReplacementIntent(Guid TransactionId, Guid SourceNativeId, Guid TargetProfileId,
    string TargetProvider, CodexThreadWriterIdentity TargetWriter, Guid? DestinationId = null,
    bool ArchiveRequested = false, bool Committed = false, bool ForkDispatched = false);

internal sealed record CodexLogicalThreadState(int Version, Guid LogicalThreadId, Guid CurrentNativeId,
    CodexLogicalReplacementIntent? Pending, CodexManagedThreadMigration[] History, long? OriginalCreatedAt = null);

public sealed partial class CodexThreadBindings
{
    private const int LogicalReplacementVersion = 1;
    private const int MaxLogicalReplacementBytes = 128 * 1024;
    private const int MaxLogicalReplacements = 256;

    internal Guid LogicalIdOf(Guid id) => Find(id)?.LogicalThreadId ?? id;

    internal CodexLogicalThreadState? ReadLogicalThread(Guid id) => ReadLogicalState(LogicalIdOf(id));

    internal Guid CurrentNativeIdOf(Guid id) => ReadLogicalThread(id)?.CurrentNativeId ?? id;

    internal void RequireCurrentLogicalWriter(Guid nativeId)
    {
        if (ReadLogicalThread(nativeId) is not { } state) return;
        if (state.CurrentNativeId != nativeId || state.Pending is not null)
            throw new CodexMultiplexerException("This chat is being replaced or is no longer the current continuation.", state.Pending is not null);
    }

    internal CodexLogicalReplacementIntent BeginLogicalReplacement(CodexThreadBinding source,
        Guid targetProfileId, string targetProvider, CodexThreadWriterIdentity targetWriter, long originalCreatedAt, IDisposable writer)
    {
        var logical = LogicalIdOf(source.ThreadId);
        VerifyWriterLease(logical, writer);
        var state = ReadLogicalState(logical) ?? new(LogicalReplacementVersion, logical, logical, null, []);
        if (state.Pending is not null || state.CurrentNativeId != source.ThreadId || ReadBinding(source.ThreadId) != source ||
            source.ProfileId == targetProfileId || state.History.Length >= MaxLogicalReplacements)
            throw new InvalidOperationException("The logical chat is not eligible for another replacement.");
        var intent = new CodexLogicalReplacementIntent(Guid.NewGuid(), source.ThreadId, targetProfileId, targetProvider, targetWriter);
        Directory.CreateDirectory(_workspace.LogicalReplacementsDirectory);
        SaveLogicalState(state with { Pending = intent, OriginalCreatedAt = state.OriginalCreatedAt ?? originalCreatedAt });
        return intent;
    }

    internal CodexLogicalReplacementIntent RecordLogicalDestination(CodexLogicalReplacementIntent intent, Guid destination,
        IDisposable writer)
    {
        var state = VerifyLogicalIntent(intent, writer);
        if (intent.DestinationId is not null || intent.Committed || destination == Guid.Empty ||
            destination == state.LogicalThreadId || Find(destination) is not null ||
            state.History.Any(step => step.TargetNativeId == destination))
            throw new InvalidOperationException("The fork did not produce a new native destination.");
        var next = intent with { DestinationId = destination, ForkDispatched = true };
        SaveLogicalState(state with { Pending = next });
        return next;
    }

    internal CodexLogicalReplacementIntent ArmLogicalFork(CodexLogicalReplacementIntent intent, IDisposable writer)
    {
        var state = VerifyLogicalIntent(intent, writer);
        if (intent.ForkDispatched) throw new InvalidOperationException("The native fork is already armed.");
        var next = intent with { ForkDispatched = true };
        SaveLogicalState(state with { Pending = next });
        return next;
    }

    internal CodexThreadBinding CommitLogicalReplacement(CodexLogicalReplacementIntent intent,
        CodexThreadBinding source, CodexProfileRevision target, IDisposable writer)
    {
        var state = VerifyLogicalIntent(intent, writer);
        if (!intent.ArchiveRequested || intent.Committed || intent.DestinationId is not { } destination ||
            source.ThreadId != intent.SourceNativeId ||
            target.ProfileId != intent.TargetProfileId || ReadBinding(source.ThreadId) != source)
            throw new InvalidOperationException("The logical replacement is not eligible for publication.");

        var binding = new CodexThreadBinding(destination, target.ProfileId, checked(source.Generation + 1), source.ThreadId)
        {
            LogicalThreadId = state.LogicalThreadId,
            CredentialReference = target.CredentialReference,
            CredentialRevision = target.CredentialRevision,
            RouteRevision = target.RouteRevision,
            InitialProfileRevisionId = target.RevisionId,
        };
        if (Find(destination) is { } existing)
        {
            if (existing != binding) throw new InvalidOperationException("The destination has a different owner.");
        }
        else WriteReplacementFile(BindingPath(destination), binding, overwrite: false);

        // The destination binding alone is provisional. This rename is the only logical commit point.
        SaveLogicalState(state with { CurrentNativeId = destination, Pending = intent with { Committed = true } });
        return binding;
    }

    internal CodexLogicalReplacementIntent ArmLogicalSourceArchive(CodexLogicalReplacementIntent intent, IDisposable writer)
    {
        var state = VerifyLogicalIntent(intent, writer);
        if (intent.DestinationId is null || intent.ArchiveRequested || intent.Committed)
            throw new InvalidOperationException("There is no staged destination for this source archive.");
        var next = intent with { ArchiveRequested = true };
        SaveLogicalState(state with { Pending = next });
        return next;
    }

    internal void FinishLogicalReplacement(CodexLogicalReplacementIntent intent, IDisposable writer)
    {
        var state = VerifyLogicalIntent(intent, writer);
        CodexManagedThreadMigration[] history = intent.DestinationId is { } destination
            ? [.. state.History, new(intent.TransactionId, intent.SourceNativeId, destination, intent.Committed)]
            : state.History;
        SaveLogicalState(state with { Pending = null, History = history });
    }

    private CodexLogicalThreadState VerifyLogicalIntent(CodexLogicalReplacementIntent intent, IDisposable writer)
    {
        var logical = LogicalIdOf(intent.SourceNativeId);
        VerifyWriterLease(logical, writer);
        var state = ReadLogicalState(logical);
        if (state is null || state.Pending != intent)
            throw new InvalidOperationException("The logical replacement journal changed.");
        return state;
    }

    internal IReadOnlyList<CodexLogicalThreadState> ReadPendingLogicalReplacements()
    {
        if (!Directory.Exists(_workspace.LogicalReplacementsDirectory)) return [];
        CodexProfileFiles.ValidateLocalPath(_workspace.LogicalReplacementsDirectory);
        return Directory.EnumerateFiles(_workspace.LogicalReplacementsDirectory, "*.json")
            .Select(path => Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var id) ? ReadLogicalState(id) : null)
            .OfType<CodexLogicalThreadState>().Where(state => state.Pending is not null).ToArray();
    }

    private CodexLogicalThreadState? ReadLogicalState(Guid logical)
    {
        try
        {
            using var stream = new FileStream(LogicalStatePath(logical), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is 0 or > MaxLogicalReplacementBytes)
                throw new InvalidDataException("The logical replacement journal has an invalid length.");
            var state = JsonSerializer.Deserialize<CodexLogicalThreadState>(stream) ??
                throw new InvalidDataException("The logical replacement journal is missing.");
            ValidateLogicalState(logical, state);
            return state;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private void SaveLogicalState(CodexLogicalThreadState state)
    {
        ValidateLogicalState(state.LogicalThreadId, state);
        WriteReplacementFile(LogicalStatePath(state.LogicalThreadId), state, overwrite: true, MaxLogicalReplacementBytes);
    }

    private string LogicalStatePath(Guid logical)
    {
        if (logical == Guid.Empty) throw new ArgumentException("A logical thread ID is required.", nameof(logical));
        var path = Path.Combine(_workspace.LogicalReplacementsDirectory, $"{logical:D}.json");
        CodexProfileFiles.ValidateLocalPath(path);
        return path;
    }

    private static void ValidateLogicalState(Guid logical, CodexLogicalThreadState state)
    {
        const string invalid = "The logical replacement journal could not be verified.";
        if (state.Version != LogicalReplacementVersion || state.LogicalThreadId != logical ||
            state.History is not { Length: <= MaxLogicalReplacements } || state.OriginalCreatedAt is < 0)
            throw new InvalidDataException(invalid);
        var current = logical;
        var nativeIds = new HashSet<Guid> { logical };
        var transactions = new HashSet<Guid>();
        foreach (var step in state.History)
        {
            if (step is null || step.SourceNativeId != current || step.TransactionId == Guid.Empty ||
                !transactions.Add(step.TransactionId) || step.TargetNativeId == Guid.Empty || !nativeIds.Add(step.TargetNativeId))
                throw new InvalidDataException(invalid);
            if (step.Committed) current = step.TargetNativeId;
        }
        if (state.Pending is { } pending)
        {
            if (pending.SourceNativeId != current || pending.TransactionId == Guid.Empty || !transactions.Add(pending.TransactionId) ||
                pending.TargetProfileId == Guid.Empty || string.IsNullOrWhiteSpace(pending.TargetProvider) ||
                !IsValidReplacementWriter(pending.TargetWriter) ||
                (pending.DestinationId is { } destination && (destination == Guid.Empty || !nativeIds.Add(destination))) ||
                (pending.ArchiveRequested && pending.DestinationId is null) ||
                (pending.Committed && !pending.ArchiveRequested)) throw new InvalidDataException(invalid);
            if (pending.Committed) current = pending.DestinationId!.Value;
        }
        if (state.CurrentNativeId != current) throw new InvalidDataException(invalid);
    }
}

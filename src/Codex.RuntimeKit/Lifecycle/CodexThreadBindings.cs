using System.Text.Json;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;

namespace Codex.RuntimeKit.Lifecycle;

public sealed record CodexThreadBinding(Guid ThreadId, Guid ProfileId, int Generation, Guid? ParentThreadId)
{
    public Guid? LogicalThreadId { get; init; }
    public Guid? CredentialReference { get; init; }
    public string? CredentialRevision { get; init; }
    public string? RouteRevision { get; init; }
    public string? InitialProfileRevisionId { get; init; }
}

public sealed record CodexTurnBinding(CodexThreadBinding Thread, CodexProfileRevision Revision, Guid WorkerId, Guid ExecutionId)
{
    public long WorkerGeneration { get; init; }
}

/// <summary>Shared paths used by native Codex, plus the managed metadata and writer coordination beside them.</summary>
public sealed class CodexManagedWorkspace
{
    private readonly CodexMainConversationStorage? _mainHistory;

    public CodexManagedWorkspace(string rootDirectory)
    {
        CodexProfileFiles.ValidateLocalPath(rootDirectory);
        RootDirectory = Path.GetFullPath(rootDirectory);
    }

    public CodexManagedWorkspace(string rootDirectory, string mainCodexHome, string mainSqliteHome)
        : this(rootDirectory)
    {
        _mainHistory = new(mainCodexHome, mainSqliteHome);
        _mainHistory.Prepare(RootDirectory);
    }

    public string RootDirectory { get; }
    public string SqliteHome => _mainHistory?.SqliteHome ?? RootDirectory;
    internal bool UsesMainHistory => _mainHistory is not null;
    public string SessionsDirectory => Path.Combine(RootDirectory, "sessions");
    public string ArchivedSessionsDirectory => Path.Combine(RootDirectory, "archived_sessions");
    public string SessionIndexPath => Path.Combine(RootDirectory, "session_index.jsonl");
    public string HistoryPath => Path.Combine(RootDirectory, "history.jsonl");
    public string NativeWriterLocksDirectory => Path.Combine(RootDirectory, "thread-writer-locks");
    public string RulesDirectory => Path.Combine(RootDirectory, "rules");
    public string SkillsDirectory => Path.Combine(RootDirectory, "skills");
    public string PluginsDirectory => Path.Combine(RootDirectory, "plugins");
    internal string BindingsDirectory => Path.Combine(RootDirectory, "managed-thread-bindings");
    internal string ManagedWriterLocksDirectory => Path.Combine(BindingsDirectory, "writers");
    internal string ReplacementIntentsDirectory => Path.Combine(BindingsDirectory, "replacements");
    internal string LogicalReplacementsDirectory => Path.Combine(ReplacementIntentsDirectory, "logical");

    /// <summary>Resolves a native live or archived rollout path within the canonical workspace.</summary>
    public string ResolveRolloutPath(string nativePath, bool archived = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativePath);
        if (OperatingSystem.IsWindows() && nativePath.StartsWith(@"\\?\", StringComparison.Ordinal))
            nativePath = nativePath[4..];

        var path = Path.GetFullPath(nativePath);
        var root = archived ? ArchivedSessionsDirectory : SessionsDirectory;
        var relative = Path.GetRelativePath(root, path);
        if (_mainHistory is { } history)
        {
            history.Validate(RootDirectory);
            var nativeRoot = history.SessionsPath(archived);
            if (!IsRolloutRelativePath(relative)) relative = Path.GetRelativePath(nativeRoot, path);
            if (IsRolloutRelativePath(relative)) path = Path.Combine(nativeRoot, relative);
        }

        if (!IsRolloutRelativePath(relative))
            throw new InvalidDataException("The native rollout is outside the selected workspace.");

        CodexProfileFiles.ValidateLocalPath(path);
        return path;

        static bool IsRolloutRelativePath(string relative) =>
            !Path.IsPathRooted(relative) && relative is not ("." or "..") &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            string.Equals(Path.GetExtension(relative), ".jsonl", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Prepares one caller-owned worker against this workspace's canonical native paths.</summary>
    public AppServerClientOptions PrepareWorker(string executable, string project, string workerDirectory,
        CodexProfileRevisionStore store, CodexProfileRevision revision)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(revision);
        return PrepareWorker(executable, project, workerDirectory, store.ReadEffectiveConfiguration(revision));
    }

    internal AppServerClientOptions PrepareWorker(string executable, string project, string workerDirectory, string configuration)
    {
        CodexProfileFiles.ValidateLocalPath(workerDirectory);
        var relative = Path.GetRelativePath(RootDirectory, workerDirectory);
        var upward = ".." + Path.DirectorySeparatorChar;
        var reverse = Path.GetRelativePath(workerDirectory, RootDirectory);
        if (IsInside(relative) || IsInside(reverse))
        {
            throw new InvalidDataException("The worker's private directory overlaps the common Codex workspace.");
        }

        bool IsInside(string path) => !Path.IsPathRooted(path) && path != ".." && !path.StartsWith(upward, StringComparison.Ordinal);

        if (_mainHistory is null)
        {
            foreach (var path in new[] { SessionsDirectory, ArchivedSessionsDirectory, NativeWriterLocksDirectory })
                CodexProfileFiles.ValidateLocalPath(path);
        }
        foreach (var path in new[] { SessionIndexPath, HistoryPath, RulesDirectory, SkillsDirectory, PluginsDirectory,
                     Path.Combine(RootDirectory, "config.toml") })
            CodexProfileFiles.ValidateLocalPath(path);

        ValidateCredentialStorage();

        var logDirectory = Path.Combine(workerDirectory, "log");
        var temporary = Path.Combine(workerDirectory, "tmp");
        CodexProfileFiles.ValidateLocalPath(logDirectory);
        CodexProfileFiles.ValidateLocalPath(temporary);
        Directory.CreateDirectory(logDirectory);
        Directory.CreateDirectory(temporary);
        Directory.CreateDirectory(RootDirectory);

        return new AppServerClientOptions
        {
            ExecutablePath = executable,
            CodexHome = RootDirectory,
            SqliteHome = SqliteHome,
            WorkingDirectory = project,
            TemporaryDirectory = temporary,
            ExecutableArgumentPrefix = CodexProfileConfiguration.CreateWorkspaceStartupArguments(
                configuration, SqliteHome, logDirectory),
        };
    }

    internal void ValidateCredentialStorage()
    {
        _mainHistory?.Validate(RootDirectory);
        foreach (var path in new[] { CodexRuntimeAuthFile.GetPath(RootDirectory), Path.Combine(RootDirectory, ".credentials.json") })
        {
            CodexProfileFiles.ValidateLocalPath(path);
            if (File.Exists(path))
                throw new InvalidDataException("The common workspace must keep account and MCP authorization in private storage.");
        }
    }

    internal FileStream AcquireManagedBackendLease(bool exclusive)
    {
        var path = Path.Combine(RootDirectory, ".managed-backend.lock");
        CodexProfileFiles.ValidateLocalPath(path);
        Directory.CreateDirectory(RootDirectory);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, exclusive ? FileShare.None : FileShare.ReadWrite);
    }

    /// <summary>Serializes native initialization for callers using the same local workspace.</summary>
    public async Task<FileStream> AcquireStartupLeaseAsync(CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(RootDirectory, ".managed-runtime-start.lock");
        CodexProfileFiles.ValidateLocalPath(path);
        Directory.CreateDirectory(RootDirectory);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException exception) when ((exception.HResult & 0xFFFF) is 11 or 32 or 33)
            {
                await Task.Delay(125, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>Persists thread ownership beside native state. Only native Codex writes conversation data.</summary>
public sealed partial class CodexThreadBindings(CodexManagedWorkspace workspace)
{
    private readonly CodexManagedWorkspace _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
    internal CodexManagedWorkspace Workspace => _workspace;

    /// <summary>Records profile ownership for callers that only coordinate access to native history.</summary>
    public CodexThreadBinding BindNativeThread(Guid threadId, Guid profileId, Guid? parentThreadId = null) =>
        RecordBinding(threadId, profileId, parentThreadId, revision: null);

    /// <summary>Binds a new native thread to the credential and route used to create it.</summary>
    public CodexThreadBinding BindNativeThread(Guid threadId, CodexProfileRevision revision, Guid? parentThreadId = null)
    {
        ArgumentNullException.ThrowIfNull(revision);
        if (revision.CredentialReference == Guid.Empty || string.IsNullOrWhiteSpace(revision.CredentialRevision) ||
            string.IsNullOrWhiteSpace(revision.RouteRevision) || string.IsNullOrWhiteSpace(revision.RevisionId))
        {
            throw new InvalidDataException("A verified profile revision is required to bind the native thread.");
        }

        return RecordBinding(threadId, revision.ProfileId, parentThreadId, revision);
    }

    private CodexThreadBinding RecordBinding(Guid threadId, Guid profileId, Guid? parentThreadId, CodexProfileRevision? revision)
    {
        if (threadId == Guid.Empty || profileId == Guid.Empty || parentThreadId == threadId)
        {
            throw new ArgumentException("A native thread ID and owner profile are required.");
        }

        if (parentThreadId is { } parent)
        {
            if (revision is null) Resolve(parent, profileId);
            else Resolve(parent, revision);
        }
        var path = BindingPath(threadId);
        Directory.CreateDirectory(_workspace.BindingsDirectory);
        var temporary = Path.Combine(_workspace.BindingsDirectory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            var created = new CodexThreadBinding(threadId, profileId, 1, parentThreadId)
            {
                CredentialReference = revision?.CredentialReference,
                CredentialRevision = revision?.CredentialRevision,
                RouteRevision = revision?.RouteRevision,
                InitialProfileRevisionId = revision?.RevisionId,
            };
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, created);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: false);
            return created;
        }
        catch (IOException) when (File.Exists(path))
        {
            var existing = revision is null ? Resolve(threadId, profileId) : Resolve(threadId, revision);
            if (existing.ParentThreadId != parentThreadId)
            {
                throw new InvalidOperationException("The native thread is already bound with a different continuation.");
            }

            return existing;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public CodexThreadBinding Resolve(Guid threadId, Guid authorizedProfileId)
    {
        var binding = ReadBinding(threadId);
        if (binding.ProfileId != authorizedProfileId)
            throw new UnauthorizedAccessException("The native thread is bound to another connection.");

        return binding;
    }

    /// <summary>Reads managed ownership without granting execution rights.</summary>
    public CodexThreadBinding? Find(Guid threadId)
    {
        try { return ReadBinding(threadId); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private CodexThreadBinding ReadBinding(Guid threadId)
    {
        var path = BindingPath(threadId);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var binding = JsonSerializer.Deserialize<CodexThreadBinding>(stream);
        if (binding is null || binding.ThreadId != threadId || binding.Generation <= 0 || binding.ProfileId == Guid.Empty)
        {
            throw new InvalidDataException("The native thread binding is invalid.");
        }

        return binding;
    }

    /// <summary>Resolves the thread only within its persisted authorization and route.</summary>
    public CodexThreadBinding Resolve(Guid threadId, CodexProfileRevision revision)
    {
        ArgumentNullException.ThrowIfNull(revision);
        var binding = Resolve(threadId, revision.ProfileId);
        if (binding.CredentialReference != revision.CredentialReference || binding.CredentialRevision != revision.CredentialRevision ||
            binding.RouteRevision != revision.RouteRevision || string.IsNullOrWhiteSpace(binding.InitialProfileRevisionId))
        {
            throw new UnauthorizedAccessException("The native thread's bound authorization or route could not be confirmed.");
        }

        return binding;
    }

    public CodexTurnLease AcquireTurn(Guid threadId, Guid authorizedProfileId, CodexProfileRevision appliedRevision,
        string eligibleRevisionId, Guid workerId, Guid executionId) =>
        AcquireTurn(threadId, authorizedProfileId, appliedRevision, eligibleRevisionId, workerId, executionId, 0);

    internal CodexTurnLease AcquireTurn(Guid threadId, Guid authorizedProfileId, CodexProfileRevision appliedRevision,
        string eligibleRevisionId, Guid workerId, Guid executionId, long workerGeneration)
    {
        ArgumentNullException.ThrowIfNull(appliedRevision);
        if (appliedRevision.ProfileId != authorizedProfileId)
        {
            throw new UnauthorizedAccessException("The applied configuration belongs to another connection.");
        }

        if (eligibleRevisionId != appliedRevision.RevisionId || workerId == Guid.Empty || executionId == Guid.Empty)
        {
            throw new InvalidOperationException("The worker is not on an eligible revision for this execution.");
        }

        var writer = AcquireWriter(threadId);
        try
        {
            RequireNoPendingReplacement(threadId);
            var thread = Resolve(threadId, appliedRevision);
            return new CodexTurnLease(new(thread, appliedRevision, workerId, executionId) { WorkerGeneration = workerGeneration }, writer);
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    public IDisposable AcquireThreadWriter(Guid threadId, Guid authorizedProfileId)
    {
        var writer = AcquireWriter(threadId);
        try
        {
            RequireNoPendingReplacement(threadId);
            Resolve(threadId, authorizedProfileId);
            return writer;
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    private FileStream AcquireWriter(Guid threadId)
    {
        var path = WriterPath(LogicalIdOf(threadId));
        Directory.CreateDirectory(_workspace.ManagedWriterLocksDirectory);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private string WriterPath(Guid threadId)
    {
        if (threadId == Guid.Empty) throw new ArgumentException("A native thread ID is required.", nameof(threadId));
        var path = Path.Combine(_workspace.ManagedWriterLocksDirectory, $"{threadId:D}.lock");
        CodexProfileFiles.ValidateLocalPath(path);
        return path;
    }

    private string BindingPath(Guid threadId)
    {
        if (threadId == Guid.Empty) throw new ArgumentException("A native thread ID is required.", nameof(threadId));
        var path = Path.Combine(_workspace.BindingsDirectory, $"{threadId:D}.json");
        CodexProfileFiles.ValidateLocalPath(path);
        return path;
    }
}

public sealed class CodexTurnLease : IDisposable
{
    private readonly FileStream _writer;

    internal CodexTurnLease(CodexTurnBinding binding, FileStream writer)
    {
        Binding = binding;
        _writer = writer;
    }

    public CodexTurnBinding Binding { get; }
    public void Dispose() => _writer.Dispose();
}

using System.Text.Json;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;

namespace Codex.RuntimeKit.Lifecycle;

public sealed record CodexThreadBinding(Guid ThreadId, Guid ProfileId, int Generation, Guid? ParentThreadId);

public sealed record CodexTurnBinding(CodexThreadBinding Thread, CodexProfileRevision Revision, Guid WorkerId, Guid ExecutionId);

/// <summary>Shared paths used by native Codex, plus the managed metadata and writer coordination beside them.</summary>
public sealed class CodexManagedWorkspace
{
    public CodexManagedWorkspace(string rootDirectory)
    {
        CodexProfileFiles.ValidateLocalPath(rootDirectory);
        RootDirectory = Path.GetFullPath(rootDirectory);
    }

    public string RootDirectory { get; }
    public string SqliteHome => RootDirectory;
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

    /// <summary>Resolves a native live or archived rollout path within the canonical workspace.</summary>
    public string ResolveRolloutPath(string nativePath, bool archived = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativePath);
        if (OperatingSystem.IsWindows() && nativePath.StartsWith(@"\\?\", StringComparison.Ordinal))
            nativePath = nativePath[4..];

        CodexProfileFiles.ValidateLocalPath(nativePath);
        var path = Path.GetFullPath(nativePath);
        var root = archived ? ArchivedSessionsDirectory : SessionsDirectory;
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative is "." or ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(relative), ".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The native rollout is outside the selected workspace.");
        }

        return path;
    }

    /// <summary>Prepares one caller-owned worker against this workspace's canonical native paths.</summary>
    public AppServerClientOptions PrepareWorker(string executable, string project, string workerDirectory,
        CodexProfileRevisionStore store, CodexProfileRevision revision)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(revision);
        CodexProfileFiles.ValidateLocalPath(workerDirectory);
        var relative = Path.GetRelativePath(RootDirectory, workerDirectory);
        var upward = ".." + Path.DirectorySeparatorChar;
        var reverse = Path.GetRelativePath(workerDirectory, RootDirectory);
        if (IsInside(relative) || IsInside(reverse))
        {
            throw new InvalidDataException("The worker's private directory overlaps the common Codex workspace.");
        }

        bool IsInside(string path) => !Path.IsPathRooted(path) && path != ".." && !path.StartsWith(upward, StringComparison.Ordinal);

        foreach (var path in new[] { SessionsDirectory, ArchivedSessionsDirectory, SessionIndexPath, HistoryPath, NativeWriterLocksDirectory,
                     RulesDirectory, SkillsDirectory, PluginsDirectory, Path.Combine(RootDirectory, "config.toml") })
        {
            CodexProfileFiles.ValidateLocalPath(path);
        }

        var credentials = CodexRuntimeAuthFile.GetPath(RootDirectory);
        CodexProfileFiles.ValidateLocalPath(credentials);
        if (File.Exists(credentials))
        {
            throw new InvalidDataException("The common workspace cannot contain a shared credential file.");
        }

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
                store.ReadEffectiveConfiguration(revision), SqliteHome, logDirectory),
        };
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
public sealed class CodexThreadBindings(CodexManagedWorkspace workspace)
{
    private readonly CodexManagedWorkspace _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));

    public CodexThreadBinding BindNativeThread(Guid threadId, Guid profileId, Guid? parentThreadId = null)
    {
        if (threadId == Guid.Empty || profileId == Guid.Empty || parentThreadId == threadId)
        {
            throw new ArgumentException("A native thread ID and owner profile are required.");
        }

        if (parentThreadId is { } parent) Resolve(parent, profileId);
        var path = BindingPath(threadId);
        Directory.CreateDirectory(_workspace.BindingsDirectory);
        var temporary = Path.Combine(_workspace.BindingsDirectory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            var created = new CodexThreadBinding(threadId, profileId, 1, parentThreadId);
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
            var existing = Resolve(threadId, profileId);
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
        var path = BindingPath(threadId);
        using var stream = File.OpenRead(path);
        var binding = JsonSerializer.Deserialize<CodexThreadBinding>(stream);
        if (binding is null || binding.ThreadId != threadId || binding.Generation <= 0)
        {
            throw new InvalidDataException("The native thread binding is invalid.");
        }

        if (binding.ProfileId == Guid.Empty || binding.ProfileId != authorizedProfileId)
        {
            throw new UnauthorizedAccessException("The native thread is bound to another connection.");
        }

        return binding;
    }

    public CodexTurnLease AcquireTurn(Guid threadId, Guid authorizedProfileId, CodexProfileRevision appliedRevision,
        string eligibleRevisionId, Guid workerId, Guid executionId)
    {
        ArgumentNullException.ThrowIfNull(appliedRevision);
        var thread = Resolve(threadId, authorizedProfileId);
        if (appliedRevision.ProfileId != authorizedProfileId)
        {
            throw new UnauthorizedAccessException("The applied configuration belongs to another connection.");
        }

        if (eligibleRevisionId != appliedRevision.RevisionId || workerId == Guid.Empty || executionId == Guid.Empty)
        {
            throw new InvalidOperationException("The worker is not on an eligible revision for this execution.");
        }

        return new CodexTurnLease(new(thread, appliedRevision, workerId, executionId), AcquireWriter(threadId));
    }

    public IDisposable AcquireThreadWriter(Guid threadId, Guid authorizedProfileId)
    {
        Resolve(threadId, authorizedProfileId);
        return AcquireWriter(threadId);
    }

    private FileStream AcquireWriter(Guid threadId)
    {
        var path = Path.Combine(_workspace.ManagedWriterLocksDirectory, $"{threadId:D}.lock");
        CodexProfileFiles.ValidateLocalPath(path);
        Directory.CreateDirectory(_workspace.ManagedWriterLocksDirectory);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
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

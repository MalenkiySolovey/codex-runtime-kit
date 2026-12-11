using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Codex.RuntimeKit.Configuration;
using Microsoft.Win32.SafeHandles;

namespace Codex.RuntimeKit.Lifecycle;

/// <summary>Shares the main Codex conversation directories without exposing its credentials to workers.</summary>
internal sealed class CodexMainConversationStorage
{
    private const uint SetReparsePoint = 0x000900A4;
    private const uint MountPointTag = 0xA0000003;
    private readonly string _codexHome;

    internal CodexMainConversationStorage(string codexHome, string sqliteHome)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The main Codex workspace requires Windows.");
        CodexProfileFiles.ValidateLocalPath(codexHome);
        CodexProfileFiles.ValidateLocalPath(sqliteHome);
        _codexHome = Path.GetFullPath(codexHome);
        SqliteHome = Path.GetFullPath(sqliteHome);
        if (!Directory.Exists(_codexHome) || !Directory.Exists(SqliteHome))
            throw new DirectoryNotFoundException("The main Codex conversation storage could not be located.");
    }

    internal string SqliteHome { get; }

    internal string SessionsPath(bool archived) =>
        Path.Combine(_codexHome, archived ? "archived_sessions" : "sessions");

    internal void Validate(string workspace)
    {
        foreach (var name in new[] { "sessions", "archived_sessions", "thread-writer-locks" })
            ValidateLink(Path.Combine(workspace, name), Path.Combine(_codexHome, name));
        CodexProfileFiles.ValidateLocalPath(SqliteHome);
        foreach (var path in Directory.EnumerateFiles(SqliteHome, "state_*.sqlite*"))
            CodexProfileFiles.ValidateLocalPath(path);
    }

    internal void Prepare(string workspace)
    {
        if (Overlaps(workspace, _codexHome) || Overlaps(workspace, SqliteHome))
            throw new InvalidDataException("The managed worker home overlaps the main Codex conversation storage.");

        Directory.CreateDirectory(workspace);
        foreach (var name in new[] { "sessions", "archived_sessions", "thread-writer-locks" })
        {
            var target = Path.Combine(_codexHome, name);
            CodexProfileFiles.ValidateLocalPath(target);
            Directory.CreateDirectory(target);
            var link = new DirectoryInfo(Path.Combine(workspace, name));
            if (link.LinkTarget is null && !link.Exists && !File.Exists(link.FullName)) CreateJunction(link.FullName, target);
            ValidateLink(link.FullName, target);
        }
    }

    private static bool Overlaps(string left, string right) =>
        IsContained(left, right) || IsContained(right, left);

    private static bool IsContained(string parent, string path)
    {
        var relative = Path.GetRelativePath(parent, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static void ValidateLink(string link, string target)
    {
        CodexProfileFiles.ValidateLocalPath(target);
        var resolved = new DirectoryInfo(link).ResolveLinkTarget(returnFinalTarget: false);
        if (resolved is null || !CodexProfileRevisionStore.PathEquals(resolved.FullName, target))
            throw new InvalidDataException("A primary conversation directory does not point to the verified main Codex home.");
    }

    private static void CreateJunction(string path, string target)
    {
        // Only create a junction at a new path in the private workspace. A user-created
        // directory or an unexpected link is never removed or accepted by this service.
        if (!CreateDirectory(path, IntPtr.Zero))
            throw new IOException("Windows could not create the private Codex conversation mount point.",
                new Win32Exception(Marshal.GetLastWin32Error()));
        var substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        var print = Encoding.Unicode.GetBytes(target);
        var data = new byte[16 + substitute.Length + 2 + print.Length + 2];
        BinaryPrimitives.WriteUInt32LittleEndian(data, MountPointTag);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), checked((ushort)(data.Length - 8)));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), checked((ushort)substitute.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), checked((ushort)(substitute.Length + 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), checked((ushort)print.Length));
        substitute.CopyTo(data.AsSpan(16));
        print.CopyTo(data.AsSpan(16 + substitute.Length + 2));
        using var handle = CreateFile(path, 0x40000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || !DeviceIoControl(handle, SetReparsePoint, data, data.Length,
            IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            throw new IOException("Windows could not share the main Codex conversation directory.",
                new Win32Exception(Marshal.GetLastWin32Error()));
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr security);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint controlCode, byte[] input, int inputSize,
        IntPtr output, int outputSize, out int returnedBytes, IntPtr overlapped);
}

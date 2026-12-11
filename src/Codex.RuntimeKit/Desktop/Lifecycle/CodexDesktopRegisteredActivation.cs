using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Codex.RuntimeKit.Desktop.Discovery;
using Codex.RuntimeKit.Lifecycle;
using Microsoft.Win32.SafeHandles;

namespace Codex.RuntimeKit.Desktop.Lifecycle;

internal static class CodexDesktopRegisteredActivation
{
    private const uint AppExecutionAliasTag = 0x8000001B;
    private const uint GetReparsePoint = 0x000900A8;
    private const uint OpenReparsePoint = 0x00200000;
    private const int MorePackageNameCapacityRequired = 122;
    private const int ReparseHeaderLength = 8;

    internal static string Resolve(CodexDesktopInstallation installation)
    {
        if (!OperatingSystem.IsWindows() || new CodexDesktopDiscovery().Discover().Installation != installation)
            throw new NotSupportedException("The selected Desktop is not the registered Windows Store application.");

        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "chatgpt-desktop.exe");

        // Read the alias itself. Launching the executable in WindowsApps directly loses its MSIX identity.
        using var handle = CreateFile(alias, 0, 7, IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero);
        var buffer = new byte[16 * 1024];
        if (handle.IsInvalid ||
            !DeviceIoControl(handle, GetReparsePoint, IntPtr.Zero, 0, buffer, buffer.Length, out var length, IntPtr.Zero) ||
            !MatchesAlias(buffer.AsSpan(0, length), installation))
        {
            throw new NotSupportedException("The Windows launch alias does not match the verified Codex Store installation.");
        }

        return alias;
    }

    internal static bool MatchesAlias(ReadOnlySpan<byte> buffer, CodexDesktopInstallation installation)
    {
        if (buffer.Length < ReparseHeaderLength + sizeof(uint) ||
            BinaryPrimitives.ReadUInt32LittleEndian(buffer) != AppExecutionAliasTag ||
            BinaryPrimitives.ReadUInt16LittleEndian(buffer[4..]) != buffer.Length - ReparseHeaderLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[ReparseHeaderLength..]) != 3 ||
            buffer.Length % 2 != 0)
        {
            return false;
        }

        var fields = Encoding.Unicode.GetString(buffer[(ReparseHeaderLength + sizeof(uint))..]).Split('\0');
        return fields is [var family, var application, var executable, "0", ""] &&
            string.Equals(family, installation.PackageFamilyName, StringComparison.Ordinal) &&
            string.Equals(application, installation.ApplicationUserModelId, StringComparison.Ordinal) &&
            string.Equals(executable, installation.ExecutablePath, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsExpectedProcess(Process process, CodexDesktopInstallation installation)
    {
        if (!string.Equals(CodexProcessLifecycle.TryGetExecutablePath(process), installation.ExecutablePath,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        uint length = 0;
        var handle = process.SafeHandle;
        if (GetPackageFullName(handle, ref length, null) != MorePackageNameCapacityRequired || length is 0 or > 512)
            return false;

        var packageName = new StringBuilder((int)length);
        return GetPackageFullName(handle, ref length, packageName) == 0 &&
            string.Equals(packageName.ToString(), Path.GetFileName(Path.TrimEndingDirectorySeparator(installation.InstallLocation)),
                StringComparison.Ordinal);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint controlCode, IntPtr input, int inputLength,
        [Out] byte[] output, int outputLength, out int returnedLength, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFullName(SafeProcessHandle process, ref uint length, StringBuilder? packageName);
}

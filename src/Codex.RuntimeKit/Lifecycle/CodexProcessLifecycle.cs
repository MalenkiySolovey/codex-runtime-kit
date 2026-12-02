using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Codex.RuntimeKit.Desktop.Lifecycle;
using Microsoft.Win32.SafeHandles;

namespace Codex.RuntimeKit.Lifecycle;

public enum CodexProcessRecoveryState
{
    Exited,
    Running,
    Unverified,
}

/// <summary>Verifies a persisted process identity and stops only a caller-owned process.</summary>
public static class CodexProcessLifecycle
{
    private static readonly TimeSpan DesktopQuitTimeout = TimeSpan.FromSeconds(18);

    public static CodexProcessRecoveryState Recover(CodexManagedLaunchRecord record, out Process? runningProcess)
    {
        ArgumentNullException.ThrowIfNull(record);
        runningProcess = null;
        if (record.ProcessId <= 0)
            return record.ProcessStartMayHaveBeenIssued == false ? CodexProcessRecoveryState.Exited : CodexProcessRecoveryState.Unverified;
        return Recover(record.ProcessId, record.ProcessStartedAt, record.ProcessExecutablePath, out runningProcess);
    }

    internal static bool HasNativeWriterExited(CodexThreadWriterIdentity writer)
    {
        var state = Recover(writer.ProcessId, writer.StartedAt, writer.ExecutablePath, out var running);
        running?.Dispose();
        return state == CodexProcessRecoveryState.Exited;
    }

    private static CodexProcessRecoveryState Recover(int processId, DateTimeOffset expectedStart, string? executable,
        out Process? runningProcess)
    {
        runningProcess = null;
        if (processId <= 0 || expectedStart == default) return CodexProcessRecoveryState.Unverified;

        Process? candidate = null;
        try
        {
            try { candidate = Process.GetProcessById(processId); }
            catch (ArgumentException) { return CodexProcessRecoveryState.Exited; }
            var startedAt = TryGetStartTime(candidate);
            if (startedAt is null || startedAt < expectedStart) return CodexProcessRecoveryState.Unverified;
            if (startedAt > expectedStart || candidate.HasExited) return CodexProcessRecoveryState.Exited;
            if (executable is not null && !CodexDesktopManagedLauncher.HasExpectedExecutable(candidate, executable))
                return CodexProcessRecoveryState.Unverified;

            runningProcess = candidate;
            candidate = null;
            return CodexProcessRecoveryState.Running;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or UnauthorizedAccessException or NotSupportedException)
        {
            return CodexProcessRecoveryState.Unverified;
        }
        finally
        {
            candidate?.Dispose();
        }
    }

    public static async Task StopAsync(Process process, CodexLaunchRuntimeKind runtimeKind, Guid sessionId,
        CodexDesktopExitSupervisor supervisor, DesktopExitSupervisorIdentity? identity,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var desktop = runtimeKind == CodexLaunchRuntimeKind.Desktop;
        identity = desktop ? identity : null;
        try
        {
            if (!HasExitedOrDetached(process))
            {
                using var supervisorHandle = supervisor.TryRequestStop(sessionId, identity);
                var graceful = await RequestGracefulStopAsync(process, identity is null,
                    identity is null ? TimeSpan.FromSeconds(10) : DesktopQuitTimeout, cancellationToken).ConfigureAwait(false);
                if (!graceful)
                {
                    if (desktop)
                        throw new TimeoutException("The managed Codex Desktop process is still running. Use that instance's Quit command to finish closing the profile.");

                    process.Kill(entireProcessTree: true);
                }
            }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("Windows could not stop the managed Codex process.", ex);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await WaitForExitOrDetachedAsync(process, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("The managed Codex process did not exit. Credential write-back was left pending.");
        }
    }

    public static async Task<bool> StopFailedLaunchAsync(Process process, CodexLaunchRuntimeKind runtimeKind,
        bool supervisorOwnsLifetime)
    {
        try
        {
            if (process.HasExited) return true;
            if (runtimeKind == CodexLaunchRuntimeKind.Desktop)
                return await RequestGracefulStopAsync(process, !supervisorOwnsLifetime,
                    supervisorOwnsLifetime ? DesktopQuitTimeout : TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);

            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or TimeoutException or ArgumentException)
        {
            return HasExitedOrDetached(process);
        }

        return process.HasExited;
    }

    public static DateTimeOffset? TryGetStartTime(Process process)
    {
        try { return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { return null; }
    }

    public static string? TryGetExecutablePath(Process process)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var path = new StringBuilder(1024);
                var size = path.Capacity;
                if (QueryFullProcessImageName(process.SafeHandle, 0, path, ref size)) return path.ToString();
            }

            return process.MainModule?.FileName;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { return null; }
    }

    internal static int? TryGetWindowsParentProcessId(int processId)
    {
        if (!OperatingSystem.IsWindows() || processId <= 0) return null;
        using var snapshot = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
        if (snapshot.IsInvalid) return null;
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32First(snapshot, ref entry)) return null;
        do
        {
            if (entry.ProcessId == (uint)processId) return checked((int)entry.ParentProcessId);
        } while (Process32Next(snapshot, ref entry));
        return null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClass;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Executable;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder imageName, ref int size);

    internal static async Task<bool> RequestGracefulStopAsync(
        Process process, bool requestWindowClose, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (HasExitedOrDetached(process)) return true;
        if (requestWindowClose)
        {
            try { process.CloseMainWindow(); }
            catch (InvalidOperationException) when (HasExitedOrDetached(process)) { return true; }
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await WaitForExitOrDetachedAsync(process, timeoutSource.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return HasExitedOrDetached(process);
        }
    }

    private static bool HasExitedOrDetached(Process process)
    {
        try { return process.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    private static async Task WaitForExitOrDetachedAsync(Process process, CancellationToken cancellationToken)
    {
        try { await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
        catch (InvalidOperationException)
        {
            // The owner can dispose its process handle after receiving Exited.
        }
    }
}

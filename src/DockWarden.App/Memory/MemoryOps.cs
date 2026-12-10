using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DockWarden.Core;
using DockWarden.Core.Memory;

namespace DockWarden.App.Memory;

/// <summary>
/// Reads memory use (no admin, no process handles: the system process list already carries the numbers)
/// and performs the user-confirmed actions: trim, close, end, purge cached (admin) and WSL cache drop.
/// </summary>
internal static class MemoryOps
{
    // ---------- reading ----------

    public static SystemMem ReadSystem(IReadOnlyList<ProcessMem>? processes = null)
    {
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref ms);
        var pi = new PERFORMANCE_INFORMATION { cb = (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>() };
        GetPerformanceInfo(ref pi, pi.cb);
        var page = (long)pi.PageSize;
        var compressed = processes?.Where(p => p.Name.Equals("Memory Compression", StringComparison.OrdinalIgnoreCase)).Sum(p => p.WorkingSet) ?? 0;
        return new SystemMem((long)ms.ullTotalPhys, (long)ms.ullAvailPhys, (long)pi.SystemCache * page,
            (long)pi.CommitTotal * page, (long)pi.CommitLimit * page, compressed);
    }

    public static List<ProcessMem> ReadProcesses()
    {
        var list = new List<ProcessMem>(400);
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try { list.Add(new ProcessMem(p.Id, p.ProcessName, p.WorkingSet64, p.PrivateMemorySize64, p.SessionId)); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { } // exited meanwhile
            }
        }
        return list;
    }

    public static long WorkingSetOf(IEnumerable<int> pids)
    {
        long sum = 0;
        foreach (var pid in pids)
        {
            try { using var p = Process.GetProcessById(pid); sum += p.WorkingSet64; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
        }
        return sum;
    }

    // ---------- trim ----------

    public sealed record TrimResult(int Trimmed, int Denied, long Before, long After)
    {
        public long Freed => Math.Max(0, Before - After);
    }

    /// <summary>Asks Windows to page out the processes' working sets. Nothing closes; pages come back when used.</summary>
    public static TrimResult Trim(IReadOnlyCollection<int> pids)
    {
        var before = WorkingSetOf(pids);
        int ok = 0, denied = 0;
        foreach (var pid in pids)
        {
            var h = OpenProcess(PROCESS_SET_QUOTA | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) { denied++; continue; }
            try { if (EmptyWorkingSet(h)) ok++; else denied++; }
            finally { CloseHandle(h); }
        }
        Thread.Sleep(300);
        return new TrimResult(ok, denied, before, WorkingSetOf(pids));
    }

    // ---------- close / end ----------

    public sealed record CloseResult(int Asked, int Exited, IReadOnlyList<int> StillRunning);

    /// <summary>Asks each process with a window to close (like clicking X), then waits. Unsaved-work prompts stay up for the user.</summary>
    public static async Task<CloseResult> CloseAsync(IReadOnlyCollection<int> pids, TimeSpan wait)
    {
        var asked = 0;
        foreach (var pid in pids)
        {
            try { using var p = Process.GetProcessById(pid); if (p.CloseMainWindow()) asked++; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
        }
        var deadline = DateTime.UtcNow + wait;
        List<int> alive;
        do
        {
            await Task.Delay(400);
            alive = pids.Where(IsAlive).ToList();
        } while (alive.Count > 0 && DateTime.UtcNow < deadline);
        return new CloseResult(asked, pids.Count - alive.Count, alive);
    }

    public sealed record EndResult(int Ended, int Failed);

    /// <summary>Force-ends processes. Callers only pass ordinary apps (never Windows, services, WSL or DockWarden).</summary>
    public static EndResult End(IReadOnlyCollection<int> pids)
    {
        int ok = 0, failed = 0;
        foreach (var pid in pids)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill();
                p.WaitForExit(5000);
                ok++;
            }
            catch (ArgumentException) { ok++; } // already gone
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { failed++; }
        }
        return new EndResult(ok, failed);
    }

    private static bool IsAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { return false; }
    }

    // ---------- cached (standby list), admin ----------

    public sealed class Declined() : Exception("The admin prompt was declined. Nothing was cleared.");

    /// <summary>Helper-process entry (elevated): empties the standby list. Exit code 0 on success; error text in outFile.</summary>
    public static int PurgeStandbyHelper(string outFile)
    {
        try { PurgeStandbyInProcess(); return 0; }
        catch (Exception ex)
        {
            try { File.WriteAllText(outFile, ex.Message); } catch (IOException) { }
            return 1;
        }
    }

    public static async Task PurgeStandbyAsync()
    {
        if (Storage.FastScan.IsElevated) { await Task.Run(PurgeStandbyInProcess); return; }
        var dir = Path.Combine(AppPaths.AppDataDir, "tmp");
        Directory.CreateDirectory(dir);
        var err = Path.Combine(dir, $"purge-{Guid.NewGuid():N}.err");
        var psi = new ProcessStartInfo(Environment.ProcessPath ?? Application.ExecutablePath)
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            Arguments = $"--mem-purge-standby \"{err}\"",
        };
        try
        {
            using var p = Process.Start(psi) ?? throw new IOException("Could not start the admin helper.");
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await p.WaitForExitAsync(cts.Token);
            if (p.ExitCode != 0) throw new IOException("Clearing cached memory failed: " + (File.Exists(err) ? await File.ReadAllTextAsync(err) : $"exit {p.ExitCode}"));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { throw new Declined(); }
        finally { try { File.Delete(err); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    private static void PurgeStandbyInProcess()
    {
        EnablePrivilege("SeProfileSingleProcessPrivilege");
        var command = MemoryPurgeStandbyList;
        var status = NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(int));
        if (status != 0) throw new Win32Exception(RtlNtStatusToDosError(status));
    }

    private static void EnablePrivilege(string name)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token)) throw new Win32Exception();
        try
        {
            if (!LookupPrivilegeValue(null, name, out var luid)) throw new Win32Exception();
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) || Marshal.GetLastWin32Error() != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not enable " + name + " (needs admin).");
        }
        finally { CloseHandle(token); }
    }

    // ---------- interop ----------

    private const uint PROCESS_SET_QUOTA = 0x0100, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x20, TOKEN_QUERY = 0x8, SE_PRIVILEGE_ENABLED = 0x2;
    private const int SystemMemoryListInformation = 80, MemoryPurgeStandbyList = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public long Luid;
        public uint Attributes;
    }

    [DllImport("kernel32", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    [DllImport("kernel32", EntryPoint = "K32GetPerformanceInfo", SetLastError = true)] private static extern bool GetPerformanceInfo(ref PERFORMANCE_INFORMATION pi, uint cb);
    [DllImport("kernel32", EntryPoint = "K32EmptyWorkingSet", SetLastError = true)] private static extern bool EmptyWorkingSet(IntPtr process);
    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);
    [DllImport("advapi32", SetLastError = true)] private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, uint len, IntPtr prev, IntPtr retLen);
    [DllImport("ntdll")] private static extern int NtSetSystemInformation(int infoClass, ref int info, int length);
    [DllImport("ntdll")] private static extern int RtlNtStatusToDosError(int status);
}

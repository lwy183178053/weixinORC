using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClientE2E.Tests.Helpers;

public static class ProcessTreeHelper
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessBasicInformation = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInfo
    {
        public nint ExitStatus;
        public nint PebBaseAddress;
        public nuint AffinityMask;
        public nint BasePriority;
        public nuint UniqueProcessId;
        public nuint InheritedFromUniqueProcessId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        nint processHandle,
        int processInformationClass,
        out ProcessBasicInfo processInformation,
        int processInformationLength,
        out int returnLength);

    public static List<int> GetDirectChildProcessIds(int parentPid, string processName)
    {
        var result = new List<int>();
        var processes = Process.GetProcessesByName(processName);
        foreach (var proc in processes)
        {
            using (proc)
            {
                try
                {
                    if (TryGetParentProcessId(proc.Id, out int ppid) && ppid == parentPid)
                    {
                        result.Add(proc.Id);
                    }
                }
                catch
                {
                    // Process may have exited concurrently
                }
            }
        }
        return result;
    }

    public static async Task<List<int>> WaitForDirectChildrenExitAsync(
        int parentPid,
        string processName,
        TimeSpan timeout,
        IReadOnlySet<int>? ignorePids = null)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var remaining = GetDirectChildProcessIds(parentPid, processName)
                .Where(pid => ignorePids is null || !ignorePids.Contains(pid))
                .ToList();
            if (remaining.Count == 0 || DateTimeOffset.UtcNow >= deadline)
            {
                return remaining;
            }
            await Task.Delay(50);
        }
    }

    private static bool TryGetParentProcessId(int pid, out int parentPid)
    {
        parentPid = 0;
        nint hProcess = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (hProcess == 0)
        {
            return false;
        }
        try
        {
            int status = NtQueryInformationProcess(
                hProcess,
                ProcessBasicInformation,
                out var pbi,
                Marshal.SizeOf<ProcessBasicInfo>(),
                out _);
            if (status != 0)
            {
                return false;
            }
            parentPid = unchecked((int)pbi.InheritedFromUniqueProcessId);
            return true;
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }
}

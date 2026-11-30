using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.ResourceMonitor;

public enum InspectorThreadAction { Suspend, Resume, LowestPriority, BelowNormalPriority, NormalPriority, AboveNormalPriority, HighestPriority }
public enum InspectorWindowAction { Show, Hide, BringToFront }
public enum InspectorServiceAction { Stop, Pause, Resume }

public static class InspectorActions
{
    public static void Thread(ProcessIdentity identity, int threadId, long threadCreated, InspectorThreadAction action)
    {
        if (identity.ProcessId == Environment.ProcessId)
            throw new InvalidOperationException("The inspector cannot modify its own threads.");
        using var process = OpenProcess(0x1000, false, (uint)identity.ProcessId);
        EnsureProcess(process, identity);
        var access = 0x0800u | (action is InspectorThreadAction.Suspend or InspectorThreadAction.Resume ? 0x0002u : 0x0020u);
        using var thread = OpenThread(access, false, (uint)threadId);
        if (thread.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open thread");
        if (GetProcessIdOfThread(thread) != identity.ProcessId ||
            !GetThreadTimes(thread, out var created, out var exited, out _, out _) || created != threadCreated || exited != 0)
            throw new InvalidOperationException("Thread exited or its identity changed.");
        EnsureProcess(process, identity);
        if (action is InspectorThreadAction.Suspend or InspectorThreadAction.Resume)
        {
            var previous = action == InspectorThreadAction.Suspend ? SuspendThread(thread) : ResumeThread(thread);
            if (previous == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error(), "Thread operation failed");
            return;
        }
        var priority = action switch
        {
            InspectorThreadAction.LowestPriority => -2,
            InspectorThreadAction.BelowNormalPriority => -1,
            InspectorThreadAction.NormalPriority => 0,
            InspectorThreadAction.AboveNormalPriority => 1,
            InspectorThreadAction.HighestPriority => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        if (!SetThreadPriority(thread, priority)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot set thread priority");
    }

    public static void Window(ProcessIdentity identity, nint window, int threadId, string title, string windowClass, InspectorWindowAction action)
    {
        using var process = OpenProcess(0x1000, false, (uint)identity.ProcessId);
        EnsureProcess(process, identity);
        if (!IsWindow(window) || GetWindowThreadProcessId(window, out var owner) != threadId || owner != identity.ProcessId)
            throw new InvalidOperationException("Window closed or its identity changed.");
        var currentTitle = new StringBuilder(1024);
        var currentClass = new StringBuilder(256);
        _ = GetWindowText(window, currentTitle, currentTitle.Capacity);
        _ = GetClassName(window, currentClass, currentClass.Capacity);
        if (!string.Equals(title == "(untitled)" ? "" : title, currentTitle.ToString(), StringComparison.Ordinal) ||
            !string.Equals(windowClass, currentClass.ToString(), StringComparison.Ordinal))
            throw new InvalidOperationException("Window title or class changed; refresh the list.");
        EnsureProcess(process, identity);
        if (action == InspectorWindowAction.BringToFront)
        {
            if (!SetForegroundWindow(window)) throw new InvalidOperationException("Windows did not allow the window to be brought to the foreground.");
        }
        else if (!ShowWindowAsync(window, action == InspectorWindowAction.Show ? 5 : 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot change window visibility");
    }

    public static void Service(ProcessIdentity identity, string serviceName, InspectorServiceAction action)
    {
        if (identity.ProcessId <= 4 || identity.ProcessId == Environment.ProcessId)
            throw new InvalidOperationException("The selected process cannot be controlled.");
        if (string.IsNullOrWhiteSpace(serviceName) || serviceName.Length >= 256 || serviceName.Contains('\0'))
            throw new ArgumentException("Service name is invalid.", nameof(serviceName));
        var (access, control, accepted, expectedState) = action switch
        {
            InspectorServiceAction.Stop => (0x20u, 1u, 1u, 0u),
            InspectorServiceAction.Pause => (0x40u, 2u, 2u, 4u),
            InspectorServiceAction.Resume => (0x40u, 3u, 2u, 7u),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        using var process = OpenProcess(0x1000, false, (uint)identity.ProcessId);
        EnsureProcess(process, identity);
        var manager = OpenSCManager(null, null, 1);
        if (manager == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open service manager");
        try
        {
            var service = OpenService(manager, serviceName, 0x4u | access);
            if (service == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open service");
            try
            {
                if (!QueryServiceStatusEx(service, 0, out var current, (uint)Marshal.SizeOf<ServiceStatusProcess>(), out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot query service");
                if (current.ProcessId != identity.ProcessId || (current.ControlsAccepted & accepted) == 0 ||
                    (expectedState != 0 && current.CurrentState != expectedState) ||
                    (action == InspectorServiceAction.Stop && current.CurrentState is not (4 or 7)))
                    throw new InvalidOperationException("Service moved, changed state, or does not accept this control; refresh the list.");
                EnsureProcess(process, identity);
                if (!ControlService(service, control, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Service control failed");
            }

            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    public static void SetPrivilege(ProcessIdentity identity, string privilegeName, bool enabled)
    {
        if (identity.ProcessId <= 4 || identity.ProcessId == Environment.ProcessId)
            throw new InvalidOperationException("The selected process cannot be controlled.");
        if (string.IsNullOrWhiteSpace(privilegeName) || privilegeName.Length > 256 || privilegeName.Contains('\0'))
            throw new ArgumentException("Privilege name is invalid.", nameof(privilegeName));
        using var process = OpenProcess(0x1000, false, (uint)identity.ProcessId);
        EnsureProcess(process, identity);
        if (!OpenProcessToken(process, 0x28, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open process token");
        using (token)
        {
            if (!LookupPrivilegeValue(null, privilegeName, out var luid))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot find privilege");
            if (PrivilegeEnabled(token, luid) == enabled)
                throw new InvalidOperationException("Privilege state changed; refresh the list.");
            EnsureProcess(process, identity);
            if (!OpenProcessToken(process, 0x8, out var currentToken))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot recheck process token");
            using (currentToken)
            {
                var previous = TokenIdentity(token);
                var current = TokenIdentity(currentToken);
                if (previous.Low != current.Low || previous.High != current.High)
                    throw new InvalidOperationException("Process token changed; refresh the list.");
            }
            var privileges = new TokenPrivileges
            {
                Count = 1,
                Low = luid.Low,
                High = luid.High,
                Attributes = enabled ? 2u : 0u
            };
            if (!AdjustTokenPrivileges(token, false, ref privileges, 0, 0, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot change privilege");
            var error = Marshal.GetLastWin32Error();
            if (error != 0)
                throw new Win32Exception(error, "Privilege was not changed");
        }
    }

    private static bool PrivilegeEnabled(SafeAccessTokenHandle token, Luid luid)
    {
        _ = GetTokenInformation(token, 3, 0, 0, out var needed);
        if (needed < 4 || needed > 1024 * 1024)
            throw new InvalidOperationException("Token privileges are unavailable.");
        var buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetTokenInformation(token, 3, buffer, needed, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read token privileges");
            var count = unchecked((uint)Marshal.ReadInt32(buffer));
            if (4L + count * 12L > needed)
                throw new InvalidOperationException("Token privilege data is incomplete.");
            for (var index = 0; index < count; index++)
            {
                var offset = 4 + (int)index * 12;
                if (unchecked((uint)Marshal.ReadInt32(buffer, offset)) == luid.Low &&
                    Marshal.ReadInt32(buffer, offset + 4) == luid.High)
                    return (Marshal.ReadInt32(buffer, offset + 8) & 2) != 0;
            }
            throw new InvalidOperationException("Privilege is not present in the process token.");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static Luid TokenIdentity(SafeAccessTokenHandle token)
    {
        if (!GetTokenStatistics(token, 10, out var statistics, (uint)Marshal.SizeOf<TokenStatistics>(), out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot verify process token");
        return statistics.TokenId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenStatistics
    {
        public Luid TokenId, AuthenticationId;
        public long ExpirationTime;
        public uint TokenType, ImpersonationLevel, DynamicCharged, DynamicAvailable, GroupCount, PrivilegeCount;
        public Luid ModifiedId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint Count, Low;
        public int High;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode;
        public uint CheckPoint, WaitHint, ProcessId, ServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode;
        public uint CheckPoint, WaitHint;
    }

    private static void EnsureProcess(SafeProcessHandle process, ProcessIdentity identity)
    {
        if (process.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open process");
        if (!GetProcessTimes(process, out var created, out var exited, out _, out _) || created != identity.CreateTime || exited != 0)
            throw new InvalidOperationException("Process exited or its identity changed.");
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeWaitHandle OpenThread(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetThreadTimes(SafeWaitHandle thread, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int GetProcessIdOfThread(SafeWaitHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint SuspendThread(SafeWaitHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(SafeWaitHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetThreadPriority(SafeWaitHandle thread, int priority);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(nint window, out int processId);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int length);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder text, int length);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenService(nint manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(nint service, int level, out ServiceStatusProcess status, uint size, out uint needed);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(nint service, uint control, out ServiceStatus status);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(nint handle);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out Luid luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll,
        ref TokenPrivileges privileges, uint bufferLength, nint previous, nint returnLength);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass, nint buffer, uint size, out uint needed);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    private static extern bool GetTokenStatistics(SafeAccessTokenHandle token, int infoClass, out TokenStatistics statistics, uint size, out uint needed);
}

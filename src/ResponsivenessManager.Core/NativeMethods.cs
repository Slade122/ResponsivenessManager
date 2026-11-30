using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core;

internal static unsafe partial class NativeMethods
{
    public const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    public const int SystemProcessInformation = 5;
    public const int SystemModuleInformation = 11;
    public const int SystemProcessorCycleTimeInformation = 108;
    public const uint GwOwner = 4;
    public const uint WmNull = 0;
    public const uint SmtoAbortIfHung = 0x0002;
    public const uint DwmwaCloaked = 14;
    public const int ErrorTimeout = 1460;
    public const int ErrorInvalidWindowHandle = 1400;

    [LibraryImport("ntdll.dll")]
    public static partial int NtQuerySystemInformation(int informationClass, void* buffer, uint length, out uint returnLength);

    [LibraryImport("ntdll.dll")]
    public static partial int NtQuerySystemInformationEx(int informationClass, void* input, uint inputLength, void* buffer, uint length, out uint returnLength);

    [LibraryImport("user32.dll")]
    public static partial int EnumWindows(delegate* unmanaged<nint, nint, int> callback, nint parameter);

    [LibraryImport("user32.dll")]
    public static partial int IsWindowVisible(nint window);

    [LibraryImport("user32.dll")]
    public static partial int IsIconic(nint window);

    [LibraryImport("user32.dll")]
    public static partial nint GetWindow(nint window, uint command);

    [LibraryImport("user32.dll")]
    public static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    public static partial int IsHungAppWindow(nint window);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    public static partial nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeoutMs, out nint result);

    [LibraryImport("dwmapi.dll")]
    public static partial int DwmGetWindowAttribute(nint window, uint attribute, out int value, uint size);
}

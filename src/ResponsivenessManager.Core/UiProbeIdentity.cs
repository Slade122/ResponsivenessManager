namespace ResponsivenessManager.Core;

/// <summary>A measured HWND/thread locator within a process lifetime, not a durable window-lifetime identifier.</summary>
public sealed record UiProbeIdentity(long WindowHandle, int ThreadId)
{
    internal bool IsValid => WindowHandle != 0 && ThreadId > 0;
}

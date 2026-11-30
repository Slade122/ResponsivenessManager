using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Services;

public enum OverlayState
{
    NotRunning,
    Hidden,
    Visible,
}

/// <summary>Controls the optional FrameOverlay display through its window messages.</summary>
public static class OverlayController
{
    private const string WindowClass = "FrameOverlayWindow";
    private const uint SetVisibleMessage = 0x8001;
    private const uint QuitMessage = 0x8002;

    public static OverlayState State
    {
        get
        {
            var window = FindWindowW(WindowClass, IntPtr.Zero);
            return window == IntPtr.Zero ? OverlayState.NotRunning : IsWindowVisible(window) ? OverlayState.Visible : OverlayState.Hidden;
        }
    }

    public static bool SetVisible(bool visible)
    {
        var window = FindWindowW(WindowClass, IntPtr.Zero);
        return window != IntPtr.Zero && PostMessageW(window, SetVisibleMessage, visible ? 1 : 0, 0);
    }

    /// <summary>Requests a graceful exit for the running overlay, even if it is hidden.</summary>
    /// <returns>Whether an overlay window received the queued quit request.</returns>
    public static bool Quit()
    {
        var window = FindWindowW(WindowClass, IntPtr.Zero);
        if (window == IntPtr.Zero) return false;
        if (PostMessageW(window, QuitMessage, 0, 0)) return true;
        Trace.WriteLine($"Cannot request FrameOverlay exit: Windows error {Marshal.GetLastPInvokeError()}.");
        return false;
    }

    /// <summary>The running overlay's path, else the configured one, else the default build location.</summary>
    public static string? Locate(string? configured)
    {
        foreach (var process in Process.GetProcessesByName("FrameOverlay"))
        {
            try
            {
                if (process.MainModule?.FileName is { } running && File.Exists(running)) return running;
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Trace.WriteLine($"Cannot inspect optional overlay location: {exception.Message}");
            }
            finally { process.Dispose(); }
        }
        if (configured is { Length: > 0 } && File.Exists(configured)) return configured;
        var bundled = Path.Combine(AppContext.BaseDirectory, "FrameOverlay.exe");
        if (File.Exists(bundled)) return bundled;
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "source", "FrameOverlay", "FrameOverlay.exe");
        return File.Exists(fallback) ? fallback : null;
    }

    /// <summary>Starts FrameOverlay and waits briefly for its control window to become available.</summary>
    /// <param name="path">Path to the FrameOverlay executable.</param>
    /// <param name="visible">Whether to start with the overlay visible.</param>
    /// <returns>A task that completes when the control window can receive commands.</returns>
    public static async Task StartAsync(string path, bool visible = true)
    {
        using var process = await Task.Run(() => Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = true,
            Arguments = visible ? "" : "--hidden",
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!,
        })).ConfigureAwait(false);
        if (process is null) throw new InvalidOperationException("Windows returned no FrameOverlay process.");

        var started = Stopwatch.GetTimestamp();
        while (State == OverlayState.NotRunning)
        {
            if (process.HasExited)
                throw new InvalidOperationException($"FrameOverlay exited before opening its window (code {process.ExitCode}).");
            if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(3))
                throw new TimeoutException("FrameOverlay did not open its window within three seconds.");
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string className, IntPtr windowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr window, uint message, nint wParam, nint lParam);
}

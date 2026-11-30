using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private bool mouseTimingOpen;

    private async void MouseInputTiming_Click(object sender, RoutedEventArgs args)
    {
        if (mouseTimingOpen) return;
        mouseTimingOpen = true;
        try
        {
            var prompt = NewDialog("Mouse input timing");
            prompt.Content = new TextBlock
            {
                Text = "Estimates Windows mouse-read to input-queue delay.\n" +
                    "Hold still and click 10 times, one second apart.\n" +
                    "Stops after 30 seconds; no input or trace files saved.",
                TextWrapping = TextWrapping.Wrap,
            };
            prompt.PrimaryButtonText = "Start test";
            prompt.CloseButtonText = "Cancel";
            if (await ShowDialogAsync(prompt) != ContentDialogResult.Primary) return;

            var summary = await MeasureMouseInputAsync();
            if (summary is null) return;
            var result = NewDialog("Mouse input timing");
            result.Content = new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap };
            result.CloseButtonText = "Close";
            await ShowDialogAsync(result);
        }
        finally
        {
            mouseTimingOpen = false;
        }
    }

    private async Task<string?> MeasureMouseInputAsync()
    {
        try
        {
            using var target = new MouseTimingTarget(WindowHandle);
            using var timing = await Task.Run(() => new MouseInputTiming(target.Handle));
            target.Show();
            using var timer = new CancellationTokenSource();
            var deadline = Task.Delay(TimeSpan.FromSeconds(30), timer.Token);
            if (await Task.WhenAny(target.Completion, deadline) == target.Completion)
            {
                await timer.CancelAsync();
                if (!await target.Completion) return null;
            }
            target.Hide();
            var estimates = await timing.FinishAsync(target.Clicks);
            int accepted = estimates.Count;
            int rejected = target.Clicks.Count - accepted;
            string count = $"{accepted} isolated samples; {rejected} rejected.";
            if (accepted < 5)
                return $"No estimate: fewer than five unambiguous clicks. {count}\n\n" +
                    "Hold the pointer still and click about once per second.";
            var sorted = estimates.Order().ToArray();
            double median = (sorted[(accepted - 1) / 2] + sorted[accepted / 2]) / 2;
            return $"Estimated Windows mouse read → input queued: {median:F3} ms median\n" +
                $"Range: {sorted[0]:F3}–{sorted[^1]:F3} ms. {count}\n\n" +
                "Only isolated clicks are counted. The estimate excludes device polling, app handling, and display.";
        }
        catch (Exception error) when (error is Win32Exception or UnauthorizedAccessException or
            InvalidOperationException or TimeoutException or System.Runtime.InteropServices.COMException)
        {
            return $"Input timing unavailable: {error.Message}";
        }
    }

    private sealed class MouseTimingTarget : IDisposable
    {
        private const int ClickGoal = 10;
        private readonly TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SubclassProcedure procedure;
        public readonly List<MouseTimingClick> Clicks = [];
        public nint Handle { get; }
        public Task<bool> Completion => completion.Task;

        public MouseTimingTarget(nint owner)
        {
            const uint staticWindowWithCaption = 0x00C80000 | 0x00000301;
            const int useDefault = int.MinValue;
            Handle = CreateWindowEx(0, "STATIC", "Hold the pointer still and click here (0/10)",
                staticWindowWithCaption, useDefault, useDefault, 560, 240, owner, 0, 0, 0);
            if (Handle == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            procedure = WindowMessage;
            if (!SetWindowSubclass(Handle, procedure, 1, 0))
            {
                DestroyWindow(Handle);
                throw new InvalidOperationException("The mouse test window could not receive input.");
            }
        }

        public void Show()
        {
            ShowWindow(Handle, 5);
            SetForegroundWindow(Handle);
        }

        public void Hide() => ShowWindow(Handle, 0);

        public void Dispose()
        {
            DestroyWindow(Handle);
            GC.KeepAlive(procedure);
        }

        private nint WindowMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
        {
            if (message is 0x0010 or 0x0082)
            {
                completion.TrySetResult(false);
                if (message == 0x0010) return 0;
                RemoveWindowSubclass(hwnd, procedure, id);
            }
            if (message == 0x0201 && !completion.Task.IsCompleted &&
                GetCurrentInputMessageSource(out var source) && source.DeviceType == 2 && source.Origin == 1)
            {
                Clicks.Add(new(Stopwatch.GetTimestamp(), unchecked((uint)GetMessageTime())));
                if (Clicks.Count == ClickGoal)
                    completion.TrySetResult(true);
                else
                    SetWindowText(hwnd, $"Hold the pointer still and click here ({Clicks.Count}/{ClickGoal})");
                return 0;
            }
            return DefSubclassProc(hwnd, message, wParam, lParam);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct InputMessageSource
        {
            public uint DeviceType;
            public uint Origin;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate nint SubclassProcedure(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);

        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateWindowEx(uint extendedStyle, string className, string title, uint style,
            int x, int y, int width, int height, nint owner, nint menu, nint module, nint parameter);
        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(nint hwnd);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(nint hwnd, int command);
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(nint hwnd);
        [DllImport("user32.dll", EntryPoint = "SetWindowTextW", CharSet = CharSet.Unicode)]
        private static extern bool SetWindowText(nint hwnd, string text);
        [DllImport("user32.dll")]
        private static extern int GetMessageTime();
        [DllImport("user32.dll")]
        private static extern bool GetCurrentInputMessageSource(out InputMessageSource source);
        [DllImport("comctl32.dll")]
        private static extern bool SetWindowSubclass(nint hwnd, SubclassProcedure callback, nuint id, nuint data);
        [DllImport("comctl32.dll")]
        private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProcedure callback, nuint id);
        [DllImport("comctl32.dll")]
        private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    }
}

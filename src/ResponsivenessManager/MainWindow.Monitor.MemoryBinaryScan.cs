using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private CancellationTokenSource? memoryBinaryScanCancellation;
    private Button memoryBinaryScanButton = null!;
    private TextBlock memoryBinaryScanStatus = null!;
    private string? memoryBinaryScanOutcome;
    private string? memoryBinaryScanDetails;

    private Button BuildMemoryBinaryScanButton()
    {
        memoryBinaryScanButton = new Button
        {
            Content = "Scan binaries",
            Style = (Style)Application.Current.Resources["FlatButtonStyle"],
        };
        AutomationProperties.SetAutomationId(memoryBinaryScanButton, "MemoryScanBinaries");
        ToolTipService.SetToolTip(memoryBinaryScanButton,
            "Search local driver binaries for pool tags. Skips offline files; matches are possible owners only.");
        memoryBinaryScanButton.Click += async (_, _) => await ScanMemoryBinariesAsync();
        return memoryBinaryScanButton;
    }

    private void ApplyMemoryBinaryCacheStatus()
    {
        if (memoryBinaryScanCancellation is not null) return;
        var scanner = PoolTagBinaryScanner.Default;
        memoryBinaryScanStatus.Text = memoryBinaryScanOutcome ?? (scanner.ScanTime is { } time
            ? $"Binary strings: {scanner.CachedFiles:N0} cached files | {time.LocalDateTime:g}" +
                (scanner.InvalidatedFiles == 0 ? "" : $" | {scanner.InvalidatedFiles:N0} invalidated") +
                (scanner.Problem is null ? "" : " | cache warning")
            : scanner.Problem is null ? "Binary strings: not scanned" : "Binary strings: cache unavailable");
        ToolTipService.SetToolTip(memoryBinaryScanStatus, memoryBinaryScanDetails ?? scanner.Problem ??
            "Unchanged local files reuse cached matches; ownership is unverified.\n" + scanner.CachePath);
    }

    private async Task ScanMemoryBinariesAsync()
    {
        if (memoryBinaryScanCancellation is { } running)
        {
            running.Cancel();
            memoryBinaryScanStatus.Text = "Cancelling binary scan...";
            return;
        }
        var tags = monitorData.PoolTags.Select(row => row.Tag).ToArray();
        if (tags.Length == 0)
        {
            memoryBinaryScanStatus.Text = "Pool tags unavailable; wait for a sample before scanning.";
            return;
        }
        using var cancellation = new CancellationTokenSource();
        memoryBinaryScanCancellation = cancellation;
        memoryBinaryScanOutcome = null;
        memoryBinaryScanDetails = null;
        memoryBinaryScanButton.Content = "Cancel scan";
        memoryBinaryScanStatus.Text = "Reading loaded kernel images...";
        var progress = new Progress<PoolTagBinaryProgress>(value => DispatcherQueue.TryEnqueue(() =>
        {
            if (!closed && ReferenceEquals(memoryBinaryScanCancellation, cancellation) && !cancellation.IsCancellationRequested)
                memoryBinaryScanStatus.Text = $"Binary strings: {value.Completed:N0} / {value.Total:N0} files | {value.FileName}";
        }));
        try
        {
            var result = await Task.Run(() => PoolTagBinaryScanner.Default.ScanLoaded(tags, progress, cancellation.Token), cancellation.Token);
            if (closed) return;
            memoryBinaryScanOutcome = $"Binary strings: {result.Scanned:N0} scanned | {result.Reused:N0} cached | {result.Skipped:N0} skipped" +
                (result.SaveError is null ? "" : " | cache not saved");
            memoryBinaryScanDetails = "Four-byte string matches only; not proven allocation ownership or purpose.\n" +
                string.Join("\n", result.Errors.Prepend(result.SaveError).Where(message => !string.IsNullOrEmpty(message))) +
                "\nCache: " + PoolTagBinaryScanner.Default.CachePath;
            memoryBinaryScanStatus.Text = memoryBinaryScanOutcome;
            monitorData = monitorData with
            {
                PoolTags = monitorData.PoolTags.Select(row => row with
                {
                    BinaryCandidates = PoolTagBinaryScanner.Default.Find(row.Tag),
                }).ToArray(),
            };
            ApplyMemoryPoolTable(monitorData.PoolTags);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            memoryBinaryScanOutcome = "Binary scan cancelled; previous cache kept.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            memoryBinaryScanOutcome = "Binary scan failed: " + exception.Message;
        }
        finally
        {
            memoryBinaryScanCancellation = null;
            if (!closed)
            {
                memoryBinaryScanButton.Content = "Scan binaries";
                memoryBinaryScanStatus.Text = memoryBinaryScanOutcome ?? "Binary scan finished.";
                if (memoryBinaryScanDetails is not null) ToolTipService.SetToolTip(memoryBinaryScanStatus, memoryBinaryScanDetails);
            }
        }
    }
}

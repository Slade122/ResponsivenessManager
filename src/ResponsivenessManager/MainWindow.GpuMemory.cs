using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Core;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private IReadOnlyList<(ulong? Luid, string Name)> processGpuMemoryAdapters = [];

    private void UpdateGpuMemoryHeaders(MonitorSnapshot snapshot)
    {
        var adapters = snapshot.GpuAdapters.Select(sample => ((ulong?)sample.Adapter.Luid, sample.Adapter.Name)).ToList();
        foreach (var allocation in snapshot.Processes.SelectMany(row => row.GpuMemoryAllocations)
                     .Where(allocation => allocation.DedicatedBytes is null or > 0))
            if (!adapters.Any(adapter => adapter.Item1 == allocation.AdapterLuid))
                adapters.Add((allocation.AdapterLuid, allocation.AdapterName));
        if (adapters.Count == 0) adapters.Add((null, "Unattributed"));
        if (adapters.SequenceEqual(processGpuMemoryAdapters)) return;
        processGpuMemoryAdapters = adapters;
        foreach (var previous in GpuMemoryHeaders.Children.OfType<Button>()) headerLabels.Remove(previous);
        GpuMemoryHeaders.Children.Clear();
        for (var index = 0; index < adapters.Count; index++)
        {
            var (luid, name) = adapters[index];
            var button = new Button
            {
                Width = 96,
                Style = (Style)Application.Current.Resources["HeaderButtonStyle"],
                HorizontalContentAlignment = HorizontalAlignment.Right,
                Content = luid is null ? "Other VRAM" : $"GPU {index} VRAM",
                Tag = $"GpuMemory:{luid}",
            };
            ToolTipService.SetToolTip(button, $"{name}. Dedicated allocation accounting, not verified physical residency.");
            button.Click += SortHeader_Click;
            GpuMemoryHeaders.Children.Add(button);
        }
        UpdateSortArrows();
        processColumns.SetFixedWidth(VramColumn, adapters.Count * 96);
    }
}

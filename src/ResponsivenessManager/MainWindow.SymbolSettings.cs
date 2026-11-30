using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Core.Collectors;
using Windows.Storage.Pickers;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private async void SymbolSettings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = NewDialog("Symbol settings");
        SymbolSettingsDialog.Configure(dialog, this, settings.Symbols, next =>
        {
            var previous = settings.Symbols;
            settings.Symbols = next;
            if (!settings.TrySave(out var saveError))
            {
                settings.Symbols = previous;
                return "Could not save symbol settings: " + saveError;
            }
            Volatile.Write(ref symbolConfiguration, next);
            Notify("Symbol settings saved.");
            return null;
        });
        await ShowDialogAsync(dialog);
    }
}

internal static class SymbolSettingsDialog
{
    public static void Configure(ContentDialog dialog, Window owner, SymbolSettings? saved, Func<SymbolSettings, string?> save)
    {
        var current = saved ?? SymbolSettings.Default();
        var cache = new TextBox { Header = "Symbol cache folder", Text = current.CacheDirectory ?? "", HorizontalAlignment = HorizontalAlignment.Stretch };
        var browse = new Button { Content = "Browse..." };
        browse.Click += async (_, _) =>
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null) cache.Text = folder.Path;
        };
        var cacheRow = new Grid { ColumnSpacing = 8 };
        cacheRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cacheRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cacheRow.Children.Add(cache);
        Grid.SetColumn(browse, 1);
        browse.VerticalAlignment = VerticalAlignment.Bottom;
        cacheRow.Children.Add(browse);

        var folders = new TextBox
        {
            Header = "Additional symbol folders (one per line)",
            AcceptsReturn = true,
            Text = string.Join(Environment.NewLine, current.LocalDirectories ?? []),
            MinHeight = 65,
            PlaceholderText = @"C:\MySymbols"
        };
        var downloads = new CheckBox { Content = "Download missing symbols", IsChecked = current.DownloadSymbols };
        var microsoft = new CheckBox { Content = "Microsoft public symbol server", IsChecked = current.MicrosoftServer };
        var servers = new TextBox
        {
            Header = "Custom symbol servers (one URL per line)",
            AcceptsReturn = true,
            Text = string.Join(Environment.NewLine, current.CustomServers ?? []),
            MinHeight = 65,
            PlaceholderText = "https://symbols.example.com"
        };
        void UpdateEnabled()
        {
            microsoft.IsEnabled = downloads.IsChecked == true;
            servers.IsEnabled = downloads.IsChecked == true;
        }
        downloads.Checked += (_, _) => UpdateEnabled();
        downloads.Unchecked += (_, _) => UpdateEnabled();
        UpdateEnabled();

        var error = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = ViewModels.HeatBrushes.ForLevel(1),
            Visibility = Visibility.Collapsed
        };
        var content = new StackPanel { Spacing = 12 };
        if (saved is null)
            content.Children.Add(new TextBlock
            {
                Text = "Until saved, stall traces keep the existing symbol path, which may allow downloads.",
                TextWrapping = TextWrapping.Wrap
            });
        content.Children.Add(cacheRow);
        content.Children.Add(folders);
        content.Children.Add(downloads);
        content.Children.Add(microsoft);
        content.Children.Add(servers);
        content.Children.Add(new TextBlock
        {
            Text = "Symbol downloads send PDB names/IDs to servers. Use HTTPS; never put credentials in URLs.",
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(error);
        dialog.Content = new ScrollViewer { Content = content, MaxHeight = 560, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        dialog.PrimaryButtonText = "Save";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Primary;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            static string[] Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var next = new SymbolSettings
            {
                CacheDirectory = cache.Text.Trim(),
                LocalDirectories = Lines(folders.Text),
                DownloadSymbols = downloads.IsChecked == true,
                MicrosoftServer = microsoft.IsChecked == true,
                CustomServers = Lines(servers.Text)
            };
            var message = next.Validate();
            if (message is null) message = save(next);
            if (message is not null)
            {
                args.Cancel = true;
                error.Text = message;
                error.Visibility = Visibility.Visible;
            }
        };
    }
}

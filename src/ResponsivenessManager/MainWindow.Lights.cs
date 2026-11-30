using ResponsivenessManager.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private const int LedControlTab = 11;
    private NativeLighting? lighting;
    private bool lightingBusy;
    private bool lightingLoaded;
    private bool lightingClosing;
    private DispatcherTimer? lightingKeepAlive;
    private readonly Dictionary<string, StackPanel> lightingEditors = [];
    private LightingTarget? lightingSelection;

    private void LedControlView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width - LedControlView.Padding.Left - LedControlView.Padding.Right < 760;
        LedDevicesColumn.Width = new GridLength(compact ? 0 : 220);
        LedLayoutGrid.ColumnSpacing = compact ? 0 : 20;
        LedTargets.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        LedTargetPicker.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetLightingBusy(bool busy)
    {
        lightingBusy = busy;
        LedRefresh.IsEnabled = LedRelease.IsEnabled = LedTargets.IsEnabled =
            LedTargetPicker.IsEnabled = LedEditor.IsEnabled = !busy;
    }

    private void ClearLightingControls()
    {
        lightingSelection = null;
        LedTargets.ItemsSource = LedTargetPicker.ItemsSource = null;
        LedControlsPanel.Children.Clear();
        lightingEditors.Clear();
    }

    private void LedTarget_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.FirstOrDefault() is not LightingTarget target || target == lightingSelection) return;
        lightingSelection = target;
        LedTargets.SelectedItem = LedTargetPicker.SelectedItem = target;
        LedControlsPanel.Children.Clear();
        if (!lightingEditors.TryGetValue(target.Id, out var editor))
        {
            editor = BuildLightingControls(target, target.Id == "sync");
            lightingEditors.Add(target.Id, editor);
        }
        LedControlsPanel.Children.Add(editor);
    }

    private void LedControlVisibilityChanged(bool visible)
    {
        if (visible && !lightingLoaded) _ = InitializeLightingAsync();
    }

    private async void LedRefresh_Click(object sender, RoutedEventArgs e) => await InitializeLightingAsync();
    private async void LedRelease_Click(object sender, RoutedEventArgs e)
    {
        if (await StopLightingAsync())
        {
            ClearLightingControls();
            LedControlStatus.Text = "Released";
        }
    }

    private async Task InitializeLightingAsync()
    {
        if (lightingBusy) return;
        SetLightingBusy(true);
        LedControlStatus.Text = "Discovering...";
        ClearLightingControls();
        lightingKeepAlive?.Stop();
        try
        {
            lighting ??= new NativeLighting(OpenCommanderLightingAsync);
            var discovered = await lighting.DiscoverAsync();
            lightingLoaded = true;
            LedControlStatus.Text = discovered.Targets.Length == 0 ? "No supported lighting devices accessible." :
                $"{discovered.Targets.Length} controllers";
            var targets = discovered.Targets.ToList();
            if (targets.Count > 1)
                targets.Insert(0, new("sync", "Sync all", "", [new("All devices", 0, 0, 1)],
                    LightingSynchronization.CommonEffects(discovered.Targets)));
            LedTargets.ItemsSource = LedTargetPicker.ItemsSource = targets;
            if (targets.Count > 0) LedTargets.SelectedItem = targets[0];
            if (discovered.Notices.Length > 0)
                LedControlStatus.Text += "\n" + string.Join("\n", discovered.Notices);
        }
        catch (Exception exception) { LedControlStatus.Text = $"Lighting discovery failed: {exception.Message}"; }
        finally
        {
            SetLightingBusy(false);
            UpdateLightingKeepAlive();
        }
    }

    private StackPanel BuildLightingControls(LightingTarget target, bool synchronized = false)
    {
        var panel = new StackPanel { Spacing = 16 };
        panel.Children.Add(new TextBlock { Text = target.Name, FontSize = ResponsivenessManager.Services.Ui.FontSize(18), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap });
        var body = new Grid { ColumnSpacing = 24, RowSpacing = 16 };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var detail = new StackPanel { Spacing = 10 };
        var detailText = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var detailSwatch = new Border { Height = 48, CornerRadius = new CornerRadius(4) };
        detail.Children.Add(detailText);
        detail.Children.Add(detailSwatch);
        panel.Children.Add(ActivityReadings.Row(body, detail));
        var settings = new StackPanel { Spacing = 16, HorizontalAlignment = HorizontalAlignment.Stretch };
        var zones = new ComboBox { Header = "Lighting zone", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var zone in target.Zones) zones.Items.Add(new ComboBoxItem { Content = zone.Name, Tag = zone });
        zones.SelectedIndex = 0;
        if (target.Zones.Length > 1) settings.Children.Add(zones);
        var effects = new ComboBox { Header = "Effect", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var effect in target.Effects)
            effects.Items.Add(new ComboBoxItem { Content = effect == LedEffect.Spectrum ? "Spectrum cycle" : effect.ToString(), Tag = effect });
        effects.SelectedIndex = Array.IndexOf(target.Effects, LedEffect.Static);
        settings.Children.Add(effects);
        var picker = new ColorPicker
        {
            IsAlphaEnabled = false, IsAlphaSliderVisible = false, IsAlphaTextInputVisible = false,
            IsColorChannelTextInputVisible = false, IsMoreButtonVisible = false,
            Width = 320, HorizontalAlignment = HorizontalAlignment.Left,
            Color = ThemePalette.SeriesSky
        };
        body.Children.Add(picker);
        body.Children.Add(settings);
        body.SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < 560;
            body.ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            body.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetRow(settings, compact ? 1 : 0);
            Grid.SetColumn(settings, compact ? 0 : 1);
        };
        var brightness = new Slider { Header = "Brightness (%)", Minimum = 0, Maximum = 100, Value = 100, StepFrequency = 1 };
        settings.Children.Add(brightness);
        void UpdateDetail()
        {
            var zone = (zones.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Unavailable";
            var effect = (effects.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Unavailable";
            var color = picker.Color;
            detailText.Text = $"{target.Name}\nZone: {zone}\nEffect: {effect}\nBrightness: {brightness.Value:0}%\n" +
                $"Color: #{color.R:X2}{color.G:X2}{color.B:X2}\n\nEditor preview only; not a confirmed device state.";
            detailSwatch.Background = new SolidColorBrush(color);
        }
        zones.SelectionChanged += (_, _) => UpdateDetail();
        effects.SelectionChanged += (_, _) => UpdateDetail();
        picker.ColorChanged += (_, _) => UpdateDetail();
        brightness.ValueChanged += (_, _) => UpdateDetail();
        UpdateDetail();
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var apply = new Button { Content = synchronized ? "Apply to all" : "Apply" };
        settings.Children.Add(apply);
        settings.Children.Add(result);
        effects.SelectionChanged += (_, _) =>
        {
            var effect = (LedEffect)((ComboBoxItem)effects.SelectedItem).Tag;
            brightness.IsEnabled = effect is LedEffect.Static or LedEffect.Breathing;
            picker.IsEnabled = brightness.IsEnabled;
            if (!brightness.IsEnabled) brightness.Value = 100;
        };
        apply.Click += async (_, _) =>
        {
            if (lightingBusy) return;
            SetLightingBusy(true);
            apply.Content = "Applying...";
            result.Text = "";
            try
            {
                var effect = (LedEffect)((ComboBoxItem)effects.SelectedItem).Tag;
                if (synchronized)
                    await lighting!.ApplySynchronizedAsync(effect, picker.Color, (int)brightness.Value);
                else
                    await lighting!.ApplyAsync(target.Id, (LedZone)((ComboBoxItem)zones.SelectedItem).Tag,
                        effect, picker.Color, (int)brightness.Value);
                result.Text = "Sent";
            }
            catch (Exception exception) { result.Text = $"Lighting command failed: {exception.Message}. Partial changes are possible; release lighting before retrying."; }
            finally
            {
                SetLightingBusy(false);
                apply.Content = synchronized ? "Apply to all" : "Apply";
                UpdateLightingKeepAlive();
            }
        };
        return panel;
    }

    private void UpdateLightingKeepAlive()
    {
        if (lighting?.NeedsKeepAlive != true) { lightingKeepAlive?.Stop(); return; }
        if (lightingKeepAlive is null)
        {
            lightingKeepAlive = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            lightingKeepAlive.Tick += async (_, _) =>
            {
                if (lightingBusy || lighting is null) return;
                lightingBusy = true;
                try { await lighting.KeepAliveAsync(); }
                catch (Exception exception)
                {
                    lightingKeepAlive.Stop();
                    LedControlStatus.Text = $"Lighting keepalive failed: {exception.Message}. Release controls before retrying.";
                    Notify(LedControlStatus.Text);
                }
                finally { lightingBusy = false; }
            };
        }
        lightingKeepAlive.Start();
    }

    private async Task<bool> StopLightingAsync()
    {
        if (lightingBusy) { Notify("Wait for the lighting operation to finish before releasing or closing."); return false; }
        SetLightingBusy(true);
        lightingKeepAlive?.Stop();
        try
        {
            if (lighting is not null) await lighting.DisposeAsync();
            lighting = null;
            lightingLoaded = false;
            return true;
        }
        catch (Exception exception) { Notify($"Lighting release failed: {exception.Message}"); return false; }
        finally
        {
            SetLightingBusy(false);
            UpdateLightingKeepAlive();
        }
    }
}

using ResponsivenessManager.Services;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace ResponsivenessManager.Controls;

internal sealed class ResourceActivityMeter : Grid
{
    private readonly SpriteVisual fill;
    private readonly ImplicitAnimationCollection? transitions;
    public double? Fraction { get; private set; }

    public ResourceActivityMeter(Color color)
    {
        Height = 3;
        var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        var root = compositor.CreateContainerVisual();
        root.RelativeSizeAdjustment = Vector2.One;
        root.Clip = compositor.CreateInsetClip();
        var track = compositor.CreateSpriteVisual();
        track.RelativeSizeAdjustment = Vector2.One;
        track.Brush = ThemePalette.CompositionBrush(compositor, ThemePalette.GridLine);
        root.Children.InsertAtTop(track);
        fill = compositor.CreateSpriteVisual();
        fill.RelativeSizeAdjustment = Vector2.One;
        fill.Brush = ThemePalette.CompositionBrush(compositor, color);
        fill.Scale = new Vector3(0, 1, 1);
        root.Children.InsertAtTop(fill);
        ElementCompositionPreview.SetElementChildVisual(this, root);
        if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            var animation = compositor.CreateVector3KeyFrameAnimation();
            animation.Target = "Scale";
            animation.Duration = TimeSpan.FromMilliseconds(300);
            animation.InsertExpressionKeyFrame(1, "this.FinalValue");
            transitions = compositor.CreateImplicitAnimationCollection();
            transitions["Scale"] = animation;
        }
    }

    public void Update(double? measured, double maximum)
    {
        var next = measured is >= 0 && double.IsFinite(measured.Value) && double.IsFinite(maximum) && maximum > 0
            ? Math.Clamp(measured.Value / maximum, 0, 1) : (double?)null;
        fill.IsVisible = next.HasValue;
        if (next is { } fraction && next != Fraction)
        {
            if (Fraction is null) fill.ImplicitAnimations = null;
            fill.Scale = new Vector3((float)fraction, 1, 1);
            fill.ImplicitAnimations = transitions;
        }
        Fraction = next;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new MeterPeer(this);

    private sealed class MeterPeer(ResourceActivityMeter owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        private ResourceActivityMeter Meter => (ResourceActivityMeter)Owner;
        protected override string GetClassNameCore() => nameof(ResourceActivityMeter);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;
        protected override object? GetPatternCore(PatternInterface pattern) =>
            pattern == PatternInterface.RangeValue && Meter.Fraction.HasValue ? this : base.GetPatternCore(pattern);
        public bool IsReadOnly => true;
        public double LargeChange => 0;
        public double SmallChange => 0;
        public double Minimum => 0;
        public double Maximum => 100;
        public double Value => Meter.Fraction is { } fraction ? fraction * 100 : throw new InvalidOperationException("Measurement unavailable.");
        public void SetValue(double value) => throw new InvalidOperationException("Resource measurements are read-only.");
    }
}

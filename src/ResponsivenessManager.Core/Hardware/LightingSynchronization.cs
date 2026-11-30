namespace ResponsivenessManager.Core.Hardware;

public static class LightingSynchronization
{
    public static LedEffect[] CommonEffects(LightingTarget[] targets) => targets.Length == 0 ? [] :
        targets.Skip(1).Aggregate(targets[0].Effects.AsEnumerable(), (effects, target) => effects.Intersect(target.Effects)).ToArray();

    public static async Task ApplyAsync(LightingTarget[] targets, LedEffect effect, int brightness, Func<LightingTarget, LedZone, Task> apply)
    {
        if (targets.Length == 0) throw new InvalidOperationException("No lighting devices are available.");
        if (brightness is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(brightness));
        if (!CommonEffects(targets).Contains(effect) || targets.Any(target => target.Zones.Length == 0))
            throw new NotSupportedException("Select an effect supported by every lighting device.");
        var failures = new List<Exception>();
        foreach (var target in targets)
            foreach (var zone in target.Zones)
            {
                try { await apply(target, zone); }
                catch (Exception exception) { failures.Add(new IOException($"{target.Name} / {zone.Name}: {exception.Message}", exception)); }
            }
        if (failures.Count > 0) throw new AggregateException("Sync incomplete", failures);
    }
}

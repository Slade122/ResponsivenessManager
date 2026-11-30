using System.Globalization;

namespace ResponsivenessManager.Core.ResourceMonitor;

/// <summary>Sorts the quantities displayed by inspector tables by value rather than their formatted text.</summary>
public static class InspectorSort
{
    public static IComparable? Key(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || text is "--" or "Unavailable" or "unavailable" or "Warming up" or "Resolving…")
            return null;

        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            ulong.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var address))
            return new KeyValue(address, null);
        if (text.Length == 23 && text[4] == '-' && DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var timestamp))
            return new KeyValue(timestamp.Ticks, null);
        if (text.Contains(':') && TimeSpan.TryParse(text, CultureInfo.CurrentCulture, out var duration))
            return new KeyValue((decimal)duration.TotalSeconds, null);

        var number = text.AsSpan();
        var scale = 1m;
        if (number.EndsWith("%", StringComparison.Ordinal))
            number = number[..^1];
        else
        {
            var space = number.LastIndexOf(' ');
            if (space >= 0)
            {
                var suffix = number[(space + 1)..];
                scale = suffix switch
                {
                    "KB" or "KB/s" => 1024,
                    "MB" or "MB/s" => 1024 * 1024,
                    "GB" or "GB/s" => 1024m * 1024 * 1024,
                    "TB" or "TB/s" => 1024m * 1024 * 1024 * 1024,
                    "Mbps" or "ms" => 1,
                    _ => 0
                };
                if (scale != 0) number = number[..space];
            }
        }

        var approximate = number.StartsWith("<", StringComparison.Ordinal) ||
            number.StartsWith("+<", StringComparison.Ordinal) || number.StartsWith("-<", StringComparison.Ordinal);
        string? normalized = null;
        if (approximate)
        {
            normalized = number.ToString().Replace("<", "", StringComparison.Ordinal);
            number = normalized.AsSpan();
        }
        if (scale != 0 && decimal.TryParse(number, NumberStyles.Float | NumberStyles.AllowThousands,
            CultureInfo.CurrentCulture, out var value))
        {
            try { return new KeyValue(value * scale * (approximate ? 0.5m : 1m), null); }
            catch (OverflowException) { }
        }
        return new KeyValue(0, text);
    }

    private readonly record struct KeyValue(decimal Number, string? Text) : IComparable
    {
        public int CompareTo(object? other)
        {
            if (other is not KeyValue value) throw new ArgumentException("Expected an inspector sort key.", nameof(other));
            if (Text is null) return value.Text is null ? Number.CompareTo(value.Number) : -1;
            return value.Text is null ? 1 : StringComparer.OrdinalIgnoreCase.Compare(Text, value.Text);
        }
    }
}

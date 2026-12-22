using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace QuakeO.Views;

public sealed class LocationViewbox : Viewbox
{
    private readonly TextBlock _label = new() { FontSize = 50 };
    private string _name = "";
    private Size? _fittedSize;

    public LocationViewbox() => Child = _label;

    internal void SetLocation(string name, FontFamily font)
    {
        if (_name == name && _label.FontFamily == font)
            return;
        _name = name;
        _label.FontFamily = font;
        _fittedSize = null;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // The auto-sized information note has already taken its share of the height.
        if (_fittedSize != availableSize)
        {
            var (text, spacing) = Fit(availableSize);
            _label.LetterSpacing = spacing;
            _label.Text = text;
            _fittedSize = availableSize;
        }
        return base.MeasureOverride(availableSize);
    }

    private (string Text, double Spacing) Fit(Size size)
    {
        if (string.IsNullOrWhiteSpace(_name) || size.Width <= 0 || size.Height <= 0 ||
            !double.IsFinite(size.Width) || !double.IsFinite(size.Height))
            return (_name, 0);

        using var layout = new TextLayout(_name, new Typeface(_label.FontFamily), _label.FontSize, _label.Foreground);
        if (layout.TextLines.Count != 1 || layout.Width <= 0)
            return (_name, 0);

        var line = layout.TextLines[0];
        var best = _name;
        var bestWidth = line.Width;
        // Use the same natural line metrics as TextBlock, including the embedded CJK font's descent.
        var scale = Math.Min(size.Width / line.Width, size.Height / line.Height);
        if (scale >= size.Height / (2 * line.Height))
            return (best, Spacing());

        // Shape the name only once. Try balanced lines without splitting a grapheme.
        var starts = StringInfo.ParseCombiningCharacters(_name);
        var widths = new double[starts.Length + 1];
        for (var i = 1; i < starts.Length; i++)
            widths[i] = line.GetDistanceFromCharacterHit(new CharacterHit(starts[i], 0));
        widths[^1] = line.Width;

        for (var count = 2; count <= Math.Min(4, starts.Length); count++)
        {
            var heightScale = size.Height / (count * line.Height);
            if (heightScale <= scale)
                break;
            var parts = new string[count];
            var lineWidth = size.Width / heightScale;
            var start = 0;
            var widest = 0d;
            for (var row = 0; row < count; row++)
            {
                var remaining = count - row;
                var end = remaining == 1 ? starts.Length : FindBreak(start, remaining, lineWidth);
                widest = Math.Max(widest, widths[end] - widths[start]);
                parts[row] = _name[starts[start]..(end == starts.Length ? _name.Length : starts[end])].Trim();
                start = end;
            }
            var candidate = Math.Min(heightScale, size.Width / widest);
            if (candidate > scale)
            {
                scale = candidate;
                bestWidth = widest;
                best = string.Join('\n', parts);
            }
        }
        return (best, Spacing());

        // Use spare width without stretching the glyphs or spacing them too far apart.
        double Spacing() => _label.FontSize * Math.Clamp(size.Width / (scale * bestWidth) - 1, 0, 0.12);

        int FindBreak(int start, int remaining, double lineWidth)
        {
            var target = (line.Width - widths[start]) / remaining;
            var end = start + 1;
            var cost = double.PositiveInfinity;
            for (var i = start + 1; i <= starts.Length - remaining + 1; i++)
            {
                var width = widths[i] - widths[start];
                var rest = (line.Width - widths[i]) / (remaining - 1);
                // Prefer a natural boundary when the longer line still fits at the same size.
                var overflow = Math.Max(0, Math.Max(width, rest) - Math.Max(target, lineWidth));
                var score = Math.Abs(width - target) + 3 * overflow + BreakPenalty(starts[i]) * _label.FontSize;
                if (i == start + 1 || i == starts.Length - 1)
                    score += 3 * _label.FontSize;
                if (score < cost)
                {
                    cost = score;
                    end = i;
                }
            }
            return end;
        }
    }

    private double BreakPenalty(int index)
    {
        var left = _name[index - 1];
        var right = _name[index];
        if ("（(「".Contains(left) || "）)」、，。".Contains(right))
            return 5;
        if (char.IsAsciiLetterOrDigit(left) && char.IsAsciiLetterOrDigit(right))
            return 3;
        if (_name.AsSpan(0, index).EndsWith("自治州"))
            return -5;
        if (_name.AsSpan(0, index).EndsWith("地区") || "（(".Contains(right))
            return -2.5;
        if ("省市县区州盟県都道府郡".Contains(left) || char.IsWhiteSpace(left))
            return -1.25;
        if ("县県郡".Contains(right))
            return 2;
        return 0;
    }
}

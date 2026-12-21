using Avalonia.Media;

namespace QuakeO.Views;

internal static class IntensityGlyph
{
    // Give the superscript less visual weight than a full-height digit.
    // Use the same spacing for both signs so upgrades do not shift the number.
    internal static Avalonia.Thickness Margin(double height, bool modifier, bool twoDigits)
    {
        var inset = twoDigits ? height * 0.06 : 0;
        return new Avalonia.Thickness(modifier ? height * 0.10 : inset, 0, inset, 0);
    }

    internal static TranslateTransform? CenterStem(Geometry glyph, double width)
    {
        // The flag of “1” extends to the left. Center the stem at mid-height
        // so fonts with a wider foot or a different flag need no fixed offset.
        var bounds = glyph.Bounds;
        var samples = (int)Math.Ceiling(width);
        for (var i = 0; i < samples; i++)
        {
            if (!Inside(i))
                continue;
            var end = i + 1;
            while (end < samples && Inside(end))
                end++;
            return new TranslateTransform((samples - i - end) * width / (2 * samples), 0);
        }
        return null;

        bool Inside(int x) => glyph.FillContains(new Avalonia.Point(
            bounds.Left + (x + 0.5) * bounds.Width / samples, bounds.Center.Y));
    }
}

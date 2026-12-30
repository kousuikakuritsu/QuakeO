using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace QuakeO.Models;

internal static partial class TsunamiHeight
{
    [GeneratedRegex(@"[0-9]+(?:\.[0-9]+)?\s*(?:cm|センチメートル|m|メートル)")]
    private static partial Regex HeightPattern();

    internal static (decimal? Centimeters, string Qualifier) Read(string text, decimal? meters = null)
    {
        const decimal maxMeters = decimal.MaxValue / 100;
        var cm = meters is >= 0 and <= maxMeters ? meters * 100 : null;
        if (text.Length == 0)
            return (cm, text);

        // The feed normally supplies an ASCII number and a metric unit.
        // Keep the original FormKC search for full-width or prefixed descriptions.
        var token = text.AsSpan();
        var digits = token.IndexOfAnyExceptInRange('0', '9');
        if (digits > 0)
        {
            if (token[digits] == '.')
            {
                var fraction = token[(digits + 1)..].IndexOfAnyExceptInRange('0', '9');
                if (fraction > 0)
                    digits += fraction + 1;
            }
            var unit = token[digits..].TrimStart();
            if (unit.StartsWith("cm", StringComparison.Ordinal) || unit.StartsWith("m", StringComparison.Ordinal))
            {
                var centimeters = unit[0] == 'c';
                cm ??= Parse(token[..digits], centimeters);
                if ((cm ?? Parse(token[..digits], centimeters)) is { } height &&
                    Qualifier(unit[(centimeters ? 2 : 1)..].Trim()) is { } qualifier)
                    return (height, qualifier);
            }
        }

        var value = Ascii.IsValid(text) ? text : text.Normalize(NormalizationForm.FormKC);
        var matches = HeightPattern().EnumerateMatches(value);
        if (!matches.MoveNext())
            return (cm, value);

        var match = matches.Current;
        token = value.AsSpan(match.Index, match.Length);
        var size = token.IndexOfAnyExcept("0123456789.");
        cm ??= Parse(token[..size], token[size..].TrimStart()[0] is 'c' or 'セ');
        return (cm, cm.HasValue ? value.AsSpan(match.Index + match.Length).Trim().ToString() : value);

        static decimal? Parse(ReadOnlySpan<char> number, bool centimeters)
        {
            if (!decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var height)
                || height > maxMeters)
                return null;
            return centimeters ? height : height * 100;
        }

        static string? Qualifier(ReadOnlySpan<char> suffix) => suffix switch
        {
            "" => "",
            "以上" => "以上",
            "未満" => "未満",
            "超" => "超",
            "上昇中" => "上昇中",
            _ => null
        };
    }
}

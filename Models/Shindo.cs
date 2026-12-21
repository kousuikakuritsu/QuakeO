namespace QuakeO.Models;

internal static class Shindo
{
    // Feed values encode upper 5 and upper 6 as 5.5 and 6.5 respectively.
    internal static double? Parse(string? value) => value?.Trim() switch
    {
        "0" => 0,
        "1" => 1,
        "2" => 2,
        "3" => 3,
        "4" => 4,
        "5-" or "5弱" => 5,
        "5+" or "5強" or "5强" => 5.5,
        "6-" or "6弱" => 6,
        "6+" or "6強" or "6强" => 6.5,
        "7" => 7,
        _ => null
    };

    internal static int? GetBand(double? value) => value switch
    {
        0 or 1 or 2 or 3 or 4 or 5 => (int)value.Value,
        5.5 => 6,
        6 => 7,
        6.5 => 8,
        7 => 9,
        _ => null
    };
}

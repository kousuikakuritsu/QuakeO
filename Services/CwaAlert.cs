namespace QuakeO.Services;

internal static class CwaAlert
{
    // Wolfx omits isWarn. Share the UI severity threshold with the simulated warning gate.
    // https://scweb.cwa.gov.tw/zh-TW/Guidance/FAQdetail/100
    internal static bool IsWarning(double magnitude, int? peak) =>
        magnitude >= 5 && peak >= 4 || magnitude >= 6.5 && peak >= 3;
}

namespace QuakeO.Services;

internal static class CwaAlert
{
    // Wolfx omits isWarn. Use CWA county CBS criteria for UI severity only.
    // https://scweb.cwa.gov.tw/zh-TW/Guidance/FAQdetail/100
    internal static bool IsWarning(double magnitude, int? peak) =>
        magnitude >= 5 && peak >= 4 || magnitude >= 6.5 && peak >= 3;
}

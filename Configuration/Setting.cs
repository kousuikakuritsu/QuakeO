using System.Globalization;
using Avalonia.Media;
using QuakeO.Models;
using Tomlyn.Model;

namespace QuakeO.Configuration;

// The template supplies both the editor type and the fallback for older config files.
internal sealed record Setting(string Id, string Label, string Hint = "", double Min = 0,
    double Max = double.MaxValue, bool Restart = false)
{
    private static readonly TomlTable Defaults = AppSettings.ReadTable(AppSettings.DefaultToml);
    internal string Section { get; } = Id.Split('.')[0];
    internal string Key { get; } = Id.Split('.')[1];
    internal object? Default => Read(Defaults);
    internal bool IsColor => Section == "colors" && Default is string;
    internal bool IsPalette => Section == "colors" && !Restart && Key is not ("p_wave" or "s_wave" or "s_wave_warning");
    internal bool IsCoordinate => Section == "location" && Key is "latitude" or "longitude";
    internal bool IsShindo => Section == "location" && Key.EndsWith("_shindo", StringComparison.Ordinal);
    internal static readonly string[] ShindoChoices = ["0", "1", "2", "3", "4", "5-", "5+", "6-", "6+", "7"];

    internal object? Read(TomlTable root)
    {
        if (root.TryGetValue(Section, out var group) && group is TomlTable table &&
            table.TryGetValue(Key, out var value))
            return value;
        if (Id == "location.enabled")
            return true; // Legacy files only required coordinates.
        return ReferenceEquals(root, Defaults) ? null : Default;
    }

    internal string Display(object? value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        if (IsColor && Color.TryParse(text, out var color))
            return Hex(color);
        if (IsShindo)
        {
            var number = value is string ? Shindo.Parse(text.Replace('−', '-')) : Convert.ToDouble(value);
            return ShindoChoices[Shindo.GetBand(number) ?? (Key == "felt_shindo" ? 1 : 4)];
        }
        return text;
    }

    internal object? Parse(string input)
    {
        var text = input.Trim();
        if (IsCoordinate && text.Length == 0)
            return null;
        if (IsShindo)
            return text.Length == 1 ? long.Parse(text, CultureInfo.InvariantCulture) : text;
        if (Default is bool)
            return bool.Parse(text);
        if (Default is string)
        {
            if (IsColor)
                return TryColor(text, out var color) ? Hex(color) :
                    throw new FormatException("请输入六位或八位十六进制颜色，如 #FFCC00 或 #80FFCC00");
            if (Key == "websocket_url" && (!Uri.TryCreate(text, UriKind.Absolute, out var url) ||
                url.Scheme is not ("ws" or "wss") || url.Host.Length == 0 || url.Fragment.Length > 0))
                throw new FormatException("请输入完整的 ws:// 或 wss:// 地址");
            if (text.Length == 0 && Key != "tile_cache_directory")
                throw new FormatException("此项不能为空");
            return Key == "title" ? input : text;
        }
        var integer = Default is long or int;
        var limit = integer ? Math.Min(Max, int.MaxValue) : Max;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
            !double.IsFinite(number) || number < Min || number > limit || (integer && number != Math.Truncate(number)))
        {
            var range = limit >= int.MaxValue ? $"≥ {Min}" : $"{Min} 至 {limit}";
            throw new FormatException($"请输入{range}的{(integer ? "整数" : "数值")}");
        }
        if (integer)
            return (long)number;
        return number;
    }

    internal static bool TryColor(string input, out Color color)
    {
        var text = input.Trim();
        if (text.StartsWith('#'))
            text = text[1..];
        color = default;
        return text.Length is 6 or 8 && text.All(char.IsAsciiHexDigit) && Color.TryParse("#" + text, out color);
    }

    internal static string Hex(Color color) => color.A == 255
        ? $"#{color.R:X2}{color.G:X2}{color.B:X2}"
        : $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";

    internal static readonly (string Title, Setting[] Items)[] Groups =
    [
        ("界面与显示", [
            new("app.fullscreen", "全屏显示"),
            new("display.show_fps", "显示帧率", "在右上角显示 FPS"),
            new("display.show_jma_source", "显示 JMA 来源标签"),
            new("display.show_cenc_source", "显示 CENC 来源标签"),
            new("display.history_slide_in_ms", "信息栏滑入时长", "毫秒，0 表示立即显示"),
            new("display.history_slide_out_ms", "信息栏滑出时长", "毫秒，0 表示立即隐藏")
        ]),
        ("预警与聚焦", [
            new("alerts.popup_on_earthquake_warning", "地震警报时弹出窗口"),
            new("alerts.popup_on_tsunami_warning", "海啸警报或升级时弹出窗口"),
            new("alerts.popup_on_local_felt", "本地有感时弹出窗口"),
            new("alerts.popup_on_local_strong", "本地强有感时弹出窗口"),
            new("alerts.focus_seconds", "每条预警聚焦时长", "秒", 1, 300),
            new("alerts.focus_transition_seconds", "镜头切换时长", "秒，0 表示立即切换", 0, 10),
            new("alerts.information_display_seconds", "地震信息显示时长", "无活跃预警时，秒", 1, 300),
            new("alerts.information_display_seconds_with_active_alerts", "预警期间信息显示时长", "秒", 1, 300)
        ]),
        ("所在地", [
            new("location.enabled", "启用所在地", "需要完整坐标。关闭后保留坐标，停止标记和本地提醒。"),
            new("location.latitude", "所在地纬度", "北纬为正，南纬为负", -90, 90),
            new("location.longitude", "所在地经度", "东经为正，西经为负", -180, 180),
            new("location.felt_intensity", "有感烈度", "中国大陆及区划外", 0, 12),
            new("location.strong_intensity", "强有感烈度", "实际阈值不低于有感烈度", 0, 12),
            new("location.felt_shindo", "有感震度", "日本、台湾地区"),
            new("location.strong_shindo", "强有感震度", "实际阈值不低于有感震度"),
            new("location.fit_strong_alert", "强有感时调整镜头", "同时显示所在地和震央，避开信息框")
        ]),
        ("地图与地震波", [
            new("map.center_latitude", "默认中心纬度", "度", -90, 90),
            new("map.center_longitude", "默认中心经度", "度", -180, 180),
            new("map.zoom", "默认缩放", "0.1 – 10", 0.1, 10),
            new("map.earthquake_zoom", "地震聚焦缩放", "0.1 – 60", 0.1, 60),
            new("wave.zoom_out_distance_km", "波圈缩放参考距离", "千米", 1),
            new("colors.p_wave", "纵波颜色"),
            new("colors.s_wave", "横波颜色 · 预报"),
            new("colors.s_wave_warning", "横波颜色 · 警报"),
            new("colors.ocean", "海洋颜色", Restart: true),
            new("colors.land", "陆地颜色", Restart: true),
            new("colors.boundary", "地图边界颜色", Restart: true)
        ]),
        ("烈度与震度", [
            new("colors.intensity_overlay_opacity", "图层不透明度", "0 为透明，1 为不透明", 0, 1),
            new("colors.china_intensity_1", "烈度 1"),
            new("colors.shindo_1", "烈度 2 · 震度 1"),
            new("colors.china_intensity_3", "烈度 3"),
            new("colors.shindo_2", "烈度 4 · 震度 2"),
            new("colors.shindo_3", "烈度 5 · 震度 3"),
            new("colors.shindo_4", "烈度 6 · 震度 4"),
            new("colors.shindo_5_weak", "烈度 7 · 震度 5 弱"),
            new("colors.shindo_5_strong", "烈度 8 · 震度 5 强"),
            new("colors.shindo_6_weak", "烈度 9 · 震度 6 弱"),
            new("colors.shindo_6_strong", "震度 6 强"),
            new("colors.shindo_7", "烈度 ≥ 10 · 震度 7")
        ]),
        ("海啸", [
            new("wolfx.jma_tsunami_enabled", "接收 JMA 海啸信息", "通过 Wolfx 推送", Restart: true),
            new("wolfx.show_tsunami_forecast", "显示海啸预报", "同时显示预报级别的沿岸与详情"),
            new("display.tsunami_max_rows", "每页最多行数", "包括分组标题，至少 2 行", 2),
            new("display.tsunami_page_seconds", "换页间隔", "秒", 1, 300),
            new("tsunami_flash.fade_in_ms", "渐亮时长", "毫秒，四项全为 0 时常亮"),
            new("tsunami_flash.on_ms", "亮起时长", "毫秒"),
            new("tsunami_flash.fade_out_ms", "渐灭时长", "毫秒"),
            new("tsunami_flash.off_ms", "熄灭时长", "毫秒")
        ]),
        ("数据来源", [
            new("wolfx.enabled", "连接 Wolfx", "关闭后无法接收该来源的预警和地震信息", Restart: true),
            new("jma_flash.enabled", "直连 JMA 震度速報", Restart: true),
            new("kyoshin_monitor.enabled", "显示日本强震测站", Restart: true),
            new("kyoshin_monitor.style", "测站显示风格")
        ]),
        ("模拟", [
            new("simulation.enabled", "启用模拟", "F9 模拟地震，F11 模拟海啸"),
            new("simulation.title", "默认震源地名称"),
            new("simulation.is_warning", "默认为警报"),
            new("simulation.is_final", "默认为最终报"),
            new("simulation.serial", "预警报数", "从 1 开始", 1),
            new("simulation.magnitude", "震级", "M 0 – 10", 0, 10),
            new("simulation.depth_km", "震源深度", "千米", 0, 700),
            new("simulation.latitude", "震央纬度", "度", -90, 90),
            new("simulation.longitude", "震央经度", "度", -180, 180),
            new("simulation.elapsed_seconds", "发震后已过时间", "秒", 0, 31_536_000)
        ]),
        ("声音", [
            new("sounds.eew_new", "新预警", "eew_new.wav"),
            new("sounds.eew_alert", "地震警报", "eew_alert.wav"),
            new("sounds.eew_update", "预警更新", "eew_update.wav"),
            new("sounds.eew_final", "预警最终报", "eew_final.wav"),
            new("sounds.eew_cancelled", "预警取消", "eew_cancelled.wav"),
            new("sounds.eqinfo", "地震信息", "eqinfo.wav"),
            new("sounds.shake_alert", "本地有感", "shake_alert.wav"),
            new("sounds.strong_shake_alert", "本地强有感", "strong_shake_alert.wav"),
            new("sounds.countdown", "横波到达倒计时", "countdown.wav"),
            new("sounds.arrived", "横波抵达", "arrived.wav"),
            new("sounds.arrived_strong", "强有感横波抵达", "arrived_strong.wav"),
            new("sounds.tsunami_update", "海啸注意报及更新", "tsunami_update.wav"),
            new("sounds.tsunami_alert", "海啸警报及升级", "tsunami_alert.wav"),
            new("sounds.tsunami_clear", "海啸解除", "tsunami_clear.wav")
        ]),
        ("高级设置", [
            new("display.debug", "调试面板", "在左下角显示连接、地图和运行信息"),
            new("wolfx.websocket_url", "WebSocket 地址", "仅使用可信服务器。地址错误会中断预警接收。", Restart: true),
            new("wolfx.reply_to_heartbeat", "回复心跳包", "根据服务器要求设置"),
            new("wolfx.replay", "回放模式", "回放时使用推送时间，强制关闭时间校验、测站和 JMA 直连。", Restart: true),
            new("wolfx.validate_alert_time", "校验预警推送时间", "关闭后可能显示过期预警。回放时始终关闭。"),
            new("wolfx.max_alert_age_seconds", "推送最大有效时长", "秒。过短可能过滤有效预警，过长可能接收旧报。", 1, 86400),
            new("alerts.jma_final_report_timeout_seconds", "JMA 最终报等待时长", "秒。从下一报起使用，过短可能提前结束预警。", 1, 300),
            new("alerts.event_destruction_countdown_seconds", "预警销毁倒计时", "秒。影响横波覆盖后预警的保留时间。", 0, 3600),
            new("intensity.site_amplification", "场地放大系数", "影响日本和中国县级估算，0.1 – 10", 0.1, 10),
            new("intensity.finite_source_distance_factor", "有限震源距离系数", "Mw 8.2 以上使用，0 – 1", 0, 1),
            new("intensity.china_intensity_bias", "中国烈度修正值", "影响本地提醒和县级估算，−4 至 4", -4, 4),
            new("intensity.china_minimum_intensity", "最低显示烈度", "中国县级图层，1 – 12。提高后将隐藏较弱区域。", 1, 12),
            new("map.geojson_directory", "地图数据目录", "相对于程序目录或使用绝对路径", Restart: true),
            new("map.tile_cache_directory", "瓦片缓存目录", "留空使用系统默认目录", Restart: true),
            new("map.intensity_regions_geojson", "日本震度区划", "GeoJSON 文件", Restart: true),
            new("map.china_counties_topojson", "中国县级区划", "TopoJSON 文件", Restart: true),
            new("map.taiwan_regions_geojson", "台湾地区区划", "GeoJSON 文件", Restart: true),
            new("map.china_county_offset_latitude", "县界纬度偏移", "度，−5 至 5", -5, 5, true),
            new("map.china_county_offset_longitude", "县界经度偏移", "度，−5 至 5", -5, 5, true)
        ])
    ];

    internal static readonly Setting[] All = Groups.SelectMany(group => group.Items).ToArray();
    internal bool IsAdvanced => Groups[^1].Items.Contains(this);
}

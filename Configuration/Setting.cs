using System.Globalization;
using Avalonia.Media;
using QuakeO.Models;
using QuakeO.Services;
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
    internal int? VoiceLine { get; init; }
    internal bool IsColor => Id is "map.terminator_color" or "map.date_line_color" || Section == "colors" && Default is string;
    internal bool IsPalette => Section == "colors" && !Restart && Key is not ("p_wave" or "s_wave" or "s_wave_warning");
    internal bool IsCoordinate => Section == "location" && Key is "latitude" or "longitude";
    internal bool IsDefaultView => Id is "map.center_latitude" or "map.center_longitude" or "map.zoom";
    internal bool IsMinimumShindo => Id is "nhk_ticker.minimum_shindo" or "voice.jma_minimum_shindo";
    internal bool IsShindo => IsMinimumShindo || Section == "location" && Key.EndsWith("_shindo", StringComparison.Ordinal);
    internal static string[] ShindoChoices => Shindo.Labels;

    internal object? Read(TomlTable root)
    {
        if (Id == "app.mode")
            return AppSettings.ReadMode(root).ToString().ToLowerInvariant();
        if (root.TryGetValue(Section, out var group) && group is TomlTable table &&
            table.TryGetValue(Key, out var value))
            return value;
        if (group is TomlTable legacy)
        {
            if (Id is "nhk_ticker.jma_enabled" or "nhk_ticker.cenc_enabled" && legacy.TryGetValue("enabled", out var ticker))
                return ticker;
            if (Id is "voice.announce_jma_areas" or "voice.announce_cenc_areas" && legacy.TryGetValue("announce_areas", out var speech))
                return speech;
        }
        if (Id == "location.enabled")
            return true; // Legacy files only required coordinates.
        return ReferenceEquals(root, Defaults) ? null : Default;
    }

    internal string Display(object? value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        if (IsColor && Color.TryParse(text, out var color))
            return Hex(color);
        if (IsMinimumShindo)
            return ShindoChoices[NhkTickerSettings.ReadMinimumBand(value)];
        if (IsShindo)
            return ShindoChoices[Shindo.ConfiguredBand(value) ?? (Key == "felt_shindo" ? 1 : 4)];
        return text;
    }

    internal object? Parse(string input, RunMode mode = RunMode.Normal)
    {
        var text = input.Trim();
        if (IsCoordinate && text.Length == 0)
            return null;
        if (IsMinimumShindo && Shindo.ConfiguredBand(text) is not > 0)
            throw new FormatException(Hint);
        if (IsShindo)
            return text.Length == 1 ? long.Parse(text, CultureInfo.InvariantCulture) : text;
        if (Default is bool)
            return bool.Parse(text);
        if (Default is string)
        {
            if (IsColor)
                return TryColor(text, out var color) ? Hex(color) :
                    throw new FormatException(Strings.InvalidColor);
            if (Id == "cache.directory" || Id == "voice.custom_program")
            {
                if (text.Length > 0 && !Path.IsPathFullyQualified(text))
                    throw new FormatException(Id == "cache.directory" ? Strings.CacheInvalid : Strings.TtsInvalidProgram);
                return text;
            }
            if (Id == "voice.custom_url" && !CustomSpeech.ValidUrl(text))
                throw new FormatException(Strings.TtsInvalidUrl);
            if (Id == "voice.custom_args")
                CustomSpeech.Arguments(text);
            if (Id == "voice.custom_body")
                CustomSpeech.ValidateBody(text);
            if (Key == "websocket_url" && (!Uri.TryCreate(text, UriKind.Absolute, out var url) ||
                url.Scheme is not ("ws" or "wss") || url.Host.Length == 0 || url.Fragment.Length > 0))
                throw new FormatException(Strings.InvalidWebSocket);
            if (text.Length == 0)
                throw new FormatException(Strings.RequiredField);
            return Key == "title" ? input : text;
        }
        var valid = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
                    double.IsFinite(number);
        if (mode == RunMode.Fictional && Id is "simulation.magnitude" or "simulation.depth_km")
        {
            if (!valid)
                throw new FormatException(string.Format(Strings.InvalidFiniteNumber, Label));
            return number;
        }
        var integer = Default is long or int;
        var limit = integer ? Math.Min(Max, int.MaxValue) : Max;
        if (!valid || number < Min || number > limit || (integer && number != Math.Truncate(number)))
        {
            var range = limit >= int.MaxValue ? $"≥ {Min}" : string.Format(Strings.NumberRange, Min, limit);
            throw new FormatException(string.Format(Strings.EnterNumber, range, integer ? Strings.Integer : Strings.Number));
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
        (Strings.Group_Display, [
            new("app.fullscreen", Strings.Setting_app_fullscreen),
            new("app.auto_start", Strings.Setting_app_auto_start, Strings.Setting_app_auto_startHint),
            new("app.minimize_on_auto_start", Strings.Setting_app_minimize_on_auto_start, Strings.Setting_app_minimize_on_auto_startHint),
            new("app.auto_download_updates", Strings.AutoDownloadUpdates, Strings.AutoDownloadUpdatesHint),
            new("app.install_updates_on_exit", Strings.InstallUpdatesOnExit, Strings.InstallUpdatesOnExitHint),
            new("display.show_fps", Strings.Setting_display_show_fps, Strings.Setting_display_show_fpsHint),
            new("display.roman_intensity", Strings.RomanIntensity, Strings.RomanIntensityHint),
            new("nhk_ticker.jma_enabled", Strings.Setting_nhk_ticker_enabled),
            new("nhk_ticker.cenc_enabled", Strings.CencTickerEnabled),
            new("nhk_ticker.play_count", Strings.Setting_nhk_ticker_play_count, Strings.Setting_nhk_ticker_play_countHint, 1),
            new("nhk_ticker.page_seconds", Strings.Setting_nhk_ticker_page_seconds, Strings.Setting_nhk_ticker_page_secondsHint, 1, 300),
            new("nhk_ticker.minimum_shindo", Strings.Setting_nhk_ticker_minimum_shindo, Strings.Setting_nhk_ticker_minimum_shindoHint),
            new("nhk_ticker.minimum_intensity", Strings.CencThreshold, Strings.CencThresholdHint, 1, 12),
            new("display.history_latest_scale", Strings.Setting_display_history_latest_scale, Strings.Setting_display_history_latest_scaleHint, 0.5, 3),
            new("display.history_show_source", Strings.HistoryShowSource, Strings.HistoryShowSourceHint),
            new("display.history_center_source", Strings.HistoryCenterSource, Strings.HistoryCenterSourceHint),
            new("display.show_jma_source", Strings.Setting_display_show_jma_source),
            new("display.show_cenc_source", Strings.Setting_display_show_cenc_source),
            new("display.show_cwa_source", Strings.Setting_display_show_cwa_source),
            new("display.history_slide_in_ms", Strings.Setting_display_history_slide_in_ms, Strings.Setting_display_history_slide_in_msHint),
            new("display.history_slide_out_ms", Strings.Setting_display_history_slide_out_ms, Strings.Setting_display_history_slide_out_msHint)
        ]),
        (Strings.Group_Alerts, [
            new("alerts.popup_on_earthquake_warning", Strings.Setting_alerts_popup_on_earthquake_warning),
            new("alerts.popup_on_tsunami_warning", Strings.Setting_alerts_popup_on_tsunami_warning),
            new("alerts.popup_on_local_felt", Strings.Setting_alerts_popup_on_local_felt),
            new("alerts.popup_on_local_strong", Strings.Setting_alerts_popup_on_local_strong),
            new("alerts.focus_seconds", Strings.Setting_alerts_focus_seconds, Strings.Setting_alerts_focus_secondsHint, 1, 300),
            new("alerts.focus_transition_seconds", Strings.Setting_alerts_focus_transition_seconds, Strings.Setting_alerts_focus_transition_secondsHint, 0, 10),
            new("alerts.information_display_seconds", Strings.Setting_alerts_information_display_seconds, Strings.Setting_alerts_information_display_secondsHint, 1, 300),
            new("alerts.information_display_seconds_with_active_alerts", Strings.Setting_alerts_information_display_seconds_with_active_alerts, Strings.Setting_alerts_information_display_seconds_with_active_alertsHint, 1, 300)
        ]),
        (Strings.Group_Location, [
            new("location.enabled", Strings.Setting_location_enabled, Strings.Setting_location_enabledHint),
            new("location.latitude", Strings.Setting_location_latitude, Strings.Setting_location_latitudeHint, -90, 90),
            new("location.longitude", Strings.Setting_location_longitude, Strings.Setting_location_longitudeHint, -180, 180),
            new("location.felt_intensity", Strings.Setting_location_felt_intensity, Strings.Setting_location_felt_intensityHint, 0, 12),
            new("location.strong_intensity", Strings.Setting_location_strong_intensity, Strings.Setting_location_strong_intensityHint, 0, 12),
            new("location.felt_shindo", Strings.Setting_location_felt_shindo, Strings.Setting_location_felt_shindoHint),
            new("location.strong_shindo", Strings.Setting_location_strong_shindo, Strings.Setting_location_strong_shindoHint),
            new("location.fit_strong_alert", Strings.Setting_location_fit_strong_alert, Strings.Setting_location_fit_strong_alertHint)
        ]),
        (Strings.Group_Map, [
            new("map.center_latitude", Strings.Setting_map_center_latitude, Strings.Setting_map_center_latitudeHint, -90, 90),
            new("map.center_longitude", Strings.Setting_map_center_longitude, Strings.Setting_map_center_longitudeHint, -180, 180),
            new("map.zoom", Strings.Setting_map_zoom, Strings.Setting_map_zoomHint, 0.1, 10),
            new("map.earthquake_zoom", Strings.Setting_map_earthquake_zoom, Strings.Setting_map_earthquake_zoomHint, 0.1, 60),
            new("map.prefer_affected_land", Strings.Setting_map_prefer_affected_land, Strings.Setting_map_prefer_affected_landHint),
            new("map.show_date_line", Strings.ShowDateLine, Strings.ShowDateLineHint),
            new("map.date_line_color", Strings.DateLineColor),
            new("map.date_line_width", Strings.DateLineWidth, Strings.DateLineWidthHint, 0, 20),
            new("map.date_line_dashed", Strings.DateLineDashed),
            new("map.show_terminator", Strings.Setting_map_show_terminator, Strings.Setting_map_show_terminatorHint),
            new("map.terminator_color", Strings.Setting_map_terminator_color),
            new("map.terminator_width", Strings.Setting_map_terminator_width, Strings.Setting_map_terminator_widthHint, 0, 20),
            new("map.night_overlay_opacity", Strings.Setting_map_night_overlay_opacity, Strings.Setting_colors_intensity_overlay_opacityHint, 0, 1),
            new("wave.zoom_out_distance_km", Strings.Setting_wave_zoom_out_distance_km, Strings.Setting_wave_zoom_out_distance_kmHint, 1),
            new("colors.p_wave", Strings.Setting_colors_p_wave),
            new("colors.s_wave", Strings.Setting_colors_s_wave),
            new("colors.s_wave_warning", Strings.Setting_colors_s_wave_warning),
            new("colors.ocean", Strings.Setting_colors_ocean, Restart: true),
            new("colors.land", Strings.Setting_colors_land, Restart: true),
            new("colors.boundary", Strings.Setting_colors_boundary, Restart: true)
        ]),
        (Strings.Group_Intensity, [
            new("colors.intensity_overlay_opacity", Strings.Setting_colors_intensity_overlay_opacity, Strings.Setting_colors_intensity_overlay_opacityHint, 0, 1),
            new("colors.china_intensity_1", Strings.Setting_colors_china_intensity_1),
            new("colors.shindo_1", Strings.Setting_colors_shindo_1),
            new("colors.china_intensity_3", Strings.Setting_colors_china_intensity_3),
            new("colors.shindo_2", Strings.Setting_colors_shindo_2),
            new("colors.shindo_3", Strings.Setting_colors_shindo_3),
            new("colors.shindo_4", Strings.Setting_colors_shindo_4),
            new("colors.shindo_5_weak", Strings.Setting_colors_shindo_5_weak),
            new("colors.shindo_5_strong", Strings.Setting_colors_shindo_5_strong),
            new("colors.shindo_6_weak", Strings.Setting_colors_shindo_6_weak),
            new("colors.shindo_6_strong", Strings.Setting_colors_shindo_6_strong),
            new("colors.shindo_7", Strings.Setting_colors_shindo_7)
        ]),
        (Strings.Group_Tsunami, [
            new("wolfx.jma_tsunami_enabled", Strings.Setting_wolfx_jma_tsunami_enabled, Strings.Setting_wolfx_jma_tsunami_enabledHint, Restart: true),
            new("wolfx.show_tsunami_forecast", Strings.Setting_wolfx_show_tsunami_forecast, Strings.Setting_wolfx_show_tsunami_forecastHint),
            new("display.tsunami_max_rows", Strings.Setting_display_tsunami_max_rows, Strings.Setting_display_tsunami_max_rowsHint, 2),
            new("display.tsunami_page_seconds", Strings.Setting_display_tsunami_page_seconds, Strings.Setting_display_tsunami_page_secondsHint, 1, 300),
            new("tsunami_flash.fade_in_ms", Strings.Setting_tsunami_flash_fade_in_ms, Strings.Setting_tsunami_flash_fade_in_msHint),
            new("tsunami_flash.on_ms", Strings.Setting_tsunami_flash_on_ms, Strings.Setting_tsunami_flash_on_msHint),
            new("tsunami_flash.fade_out_ms", Strings.Setting_tsunami_flash_fade_out_ms, Strings.Setting_tsunami_flash_fade_out_msHint),
            new("tsunami_flash.off_ms", Strings.Setting_tsunami_flash_off_ms, Strings.Setting_tsunami_flash_off_msHint)
        ]),
        (Strings.Group_Sources, [
            new("wolfx.enabled", Strings.Setting_wolfx_enabled, Strings.Setting_wolfx_enabledHint, Restart: true),
            new("wolfx.cenc_eew_enabled", Strings.Setting_wolfx_cenc_eew_enabled, Strings.Setting_wolfx_cenc_eew_enabledHint),
            new("wolfx.jma_eew_enabled", Strings.Setting_wolfx_jma_eew_enabled, Strings.Setting_wolfx_jma_eew_enabledHint),
            new("wolfx.cwa_eew_enabled", Strings.Setting_wolfx_cwa_eew_enabled),
            new("wolfx.sc_eew_enabled", Strings.Setting_wolfx_sc_eew_enabled),
            new("wolfx.cq_eew_enabled", Strings.Setting_wolfx_cq_eew_enabled),
            new("wolfx.fj_eew_enabled", Strings.Setting_wolfx_fj_eew_enabled),
            new("jma_flash.enabled", Strings.Setting_jma_flash_enabled, Restart: true),
            new("kyoshin_monitor.enabled", Strings.Setting_kyoshin_monitor_enabled, Restart: true),
            new("kyoshin_monitor.style", Strings.Setting_kyoshin_monitor_style,
                Strings.Setting_kyoshin_monitor_styleHint),
            new("kyoshin_monitor.show_shindo", Strings.Setting_kyoshin_monitor_show_shindo,
                Strings.Setting_kyoshin_monitor_show_shindoHint)
        ]),
        (Strings.Group_Simulation, [
            new("simulation.enabled", Strings.Setting_simulation_enabled, Strings.Setting_simulation_enabledHint),
            new("simulation.show_mainland_stations", Strings.Setting_simulation_show_mainland_stations,
                Strings.Setting_simulation_show_mainland_stationsHint),
            new("simulation.title", Strings.Setting_simulation_title),
            new("simulation.is_warning", Strings.Setting_simulation_is_warning),
            new("simulation.is_final", Strings.Setting_simulation_is_final),
            new("simulation.serial", Strings.Setting_simulation_serial, Strings.Setting_simulation_serialHint, 1),
            new("simulation.magnitude", Strings.Setting_simulation_magnitude, Strings.Setting_simulation_magnitudeHint, 0, 10),
            new("simulation.depth_km", Strings.Setting_simulation_depth_km, Strings.Setting_simulation_depth_kmHint, 0, 700),
            new("simulation.latitude", Strings.Setting_simulation_latitude, Strings.Setting_simulation_latitudeHint, -90, 90),
            new("simulation.longitude", Strings.Setting_simulation_longitude, Strings.Setting_simulation_longitudeHint, -180, 180),
            new("simulation.elapsed_seconds", Strings.Setting_simulation_elapsed_seconds, Strings.Setting_simulation_elapsed_secondsHint, 0, 31_536_000)
        ]),
        (Strings.Group_Sounds, [
            new("sounds.eew_new", Strings.Setting_sounds_eew_new),
            new("sounds.eew_alert", Strings.Setting_sounds_eew_alert),
            new("sounds.eew_update", Strings.Setting_sounds_eew_update),
            new("sounds.eew_final", Strings.Setting_sounds_eew_final),
            new("sounds.eew_cancelled", Strings.Setting_sounds_eew_cancelled),
            new("sounds.eqinfo", Strings.Setting_sounds_eqinfo),
            new("sounds.shake_alert", Strings.Setting_sounds_shake_alert),
            new("sounds.strong_shake_alert", Strings.Setting_sounds_strong_shake_alert),
            new("sounds.countdown", Strings.Setting_sounds_countdown),
            new("sounds.arrived", Strings.Setting_sounds_arrived),
            new("sounds.arrived_strong", Strings.Setting_sounds_arrived_strong),
            new("sounds.tsunami_update", Strings.Setting_sounds_tsunami_update),
            new("sounds.tsunami_alert", Strings.Setting_sounds_tsunami_alert),
            new("sounds.tsunami_clear", Strings.Setting_sounds_tsunami_clear)
        ]),
        (Strings.Group_Voice, [
            new("voice.mode", Strings.VoiceMode, Strings.VoiceModeHint + " " + Strings.EdgeNote),
            new("voice.tone", Strings.VoiceTone),
            new("voice.edge_language", Strings.EdgeLanguage),
            new("voice.custom_transport", Strings.TtsTransport, Strings.TtsCustomHint),
            new("voice.custom_url", Strings.TtsUrl, Strings.TtsUrlHint),
            new("voice.custom_body", Strings.TtsBody, Strings.TtsBodyHint),
            new("voice.custom_program", Strings.TtsProgram, Strings.TtsProgramHint),
            new("voice.custom_args", Strings.TtsArgs, Strings.TtsArgsHint),
            new("voice.custom_voice", Strings.TtsVoice),
            new("voice.edge_ja", Strings.EdgeTone + " · " + Strings.EdgeJapanese),
            new("voice.edge_zh", Strings.EdgeTone + " · " + Strings.EdgeChinese),
            new("voice.edge_en", Strings.EdgeTone + " · " + Strings.EdgeEnglish),
            new("voice.edge_rate", Strings.EdgeRate, Strings.EdgeRateHint, -50, 100),
            new("voice.tts_parallelism", Strings.TtsParallelism, Strings.TtsParallelismHint, 1, EdgeVoice.MaxParallelism),
            new("voice.announce_source", Strings.EdgeSource, Strings.EdgeSourceHint),
            new("voice.announce_jma_areas", Strings.EdgeAreas),
            new("voice.jma_minimum_shindo", Strings.JmaSpeechMinimum, Strings.JmaSpeechMinimumHint),
            new("voice.announce_cenc_areas", Strings.CencSpeech, Strings.CencSpeechHint),
            new("voice.announce_tsunami_warnings", Strings.SpeakTsunamiWarnings, Strings.SpeakTsunamiWarningsHint),
            new("voice.disaster_reminder", Strings.DisasterReminder, Strings.DisasterReminderHint),
            new("voice.announce_tsunami_observations", Strings.SpeakTsunamiObservations, Strings.SpeakTsunamiObservationsHint),
            .. VoiceSettings.Lines()
        ]),
        (Strings.Group_Cache, []),
        (Strings.Group_Advanced, [
            new("app.mode", Strings.RunModeLabel, Strings.RunModeHint, Restart: true),
            new("cache.mode", Strings.CacheMode, Strings.CacheHint, Restart: true),
            new("cache.directory", Strings.CacheFolder, Strings.CacheFolderHint, Restart: true),
            new("display.debug", Strings.Setting_display_debug, Strings.Setting_display_debugHint),
            new("wolfx.websocket_url", Strings.Setting_wolfx_websocket_url, Strings.Setting_wolfx_websocket_urlHint, Restart: true),
            new("wolfx.reply_to_heartbeat", Strings.Setting_wolfx_reply_to_heartbeat, Strings.Setting_wolfx_reply_to_heartbeatHint),
            new("wolfx.validate_alert_time", Strings.Setting_wolfx_validate_alert_time, Strings.Setting_wolfx_validate_alert_timeHint),
            new("wolfx.max_alert_age_seconds", Strings.Setting_wolfx_max_alert_age_seconds, Strings.Setting_wolfx_max_alert_age_secondsHint, 1, 86400),
            new("alerts.jma_final_report_timeout_seconds", Strings.Setting_alerts_jma_final_report_timeout_seconds, Strings.Setting_alerts_jma_final_report_timeout_secondsHint, 1, 300),
            new("alerts.event_destruction_countdown_seconds", Strings.Setting_alerts_event_destruction_countdown_seconds, Strings.Setting_alerts_event_destruction_countdown_secondsHint, 0, 3600),
            new("voice.japanese_kana", Strings.JapaneseKana, Strings.JapaneseKanaHint),
            new("intensity.site_amplification", Strings.Setting_intensity_site_amplification, Strings.Setting_intensity_site_amplificationHint, 0.1, 10),
            new("intensity.finite_source_distance_factor", Strings.Setting_intensity_finite_source_distance_factor, Strings.Setting_intensity_finite_source_distance_factorHint, 0, 1),
            new("intensity.china_intensity_bias", Strings.Setting_intensity_china_intensity_bias, Strings.Setting_intensity_china_intensity_biasHint, -4, 4),
            new("intensity.china_minimum_intensity", Strings.Setting_intensity_china_minimum_intensity, Strings.Setting_intensity_china_minimum_intensityHint, 1, 12),
            new("map.china_county_offset_latitude", Strings.Setting_map_china_county_offset_latitude, Strings.Setting_map_china_county_offset_latitudeHint, -5, 5, true),
            new("map.china_county_offset_longitude", Strings.Setting_map_china_county_offset_longitude, Strings.Setting_map_china_county_offset_longitudeHint, -5, 5, true)
        ])
    ];

    internal static readonly Setting[] All = Groups.SelectMany(group => group.Items).ToArray();
    internal bool IsAdvanced => Groups[^1].Items.Contains(this);
}

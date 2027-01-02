using Avalonia.Media;
using System.Globalization;
using Tomlyn;
using Tomlyn.Model;
using QuakeO.Models;
using QuakeO.Services;

namespace QuakeO.Configuration;

internal enum StationStyle { Mix, Nied, Srev }
internal enum RunMode { Normal, Replay, Fictional }
internal sealed record EewSourceSettings(
    bool Cenc = true, bool Jma = true, bool Cwa = true,
    bool Sichuan = true, bool Chongqing = true, bool Fujian = true)
{
    internal bool Accepts(EarthquakeSource source) => source switch
    {
        EarthquakeSource.Cenc => Cenc,
        EarthquakeSource.Jma => Jma,
        EarthquakeSource.Cwa => Cwa,
        EarthquakeSource.Sichuan => Sichuan,
        EarthquakeSource.Chongqing => Chongqing,
        EarthquakeSource.Fujian => Fujian,
        _ => true
    };
}

internal sealed record NhkTickerSettings(bool JmaEnabled = true, double PageSeconds = 4, int MinimumBand = 3,
    int PlayCount = 1, int MinimumIntensity = 5, bool CencEnabled = true)
{
    internal bool Shows(EarthquakeInformation info) =>
        info.Source == EarthquakeSource.Cenc ? CencEnabled : JmaEnabled && info.IsJmaIntensityReport;

    internal static int ReadMinimumBand(object? value) => Shindo.ConfiguredBand(value) is int band && band > 0 ? band : 3;
}

public sealed class AppSettings
{
    internal string BaseDirectory { get; private init; } = AppContext.BaseDirectory;
    internal string ConfigPath { get; private init; } = Path.Combine(AppContext.BaseDirectory, "config.toml");
    internal TomlTable? Source { get; private init; }
    public bool Fullscreen { get; private init; } = true;
    public bool AutoStart { get; private init; }
    public bool MinimizeOnAutoStart { get; private init; }
    public bool AutoDownloadUpdates { get; private init; } = true;
    public bool InstallUpdatesOnExit { get; private init; } = true;
    internal IReadOnlySet<EarthquakeSound> MutedSounds { get; private init; } = new HashSet<EarthquakeSound>();
    internal VoiceSettings Voice { get; private init; } = new();
    internal LocationSettings? Location { get; private init; }
    public string GeoJsonDirectory { get; private init; } = "Data";
    public string TileCacheDirectory { get; private init; } = string.Empty;
    public string IntensityRegionsGeoJsonPath { get; private init; } = string.Empty;
    public string ChinaCountiesTopoJsonPath { get; private init; } = string.Empty;
    public string TaiwanRegionsGeoJsonPath { get; private init; } = string.Empty;
    public double ChinaCountyOffsetLatitude { get; private init; }
    public double ChinaCountyOffsetLongitude { get; private init; }
    public double CenterLatitude { get; private init; } = 31.77122;
    public double CenterLongitude { get; private init; } = 113.74282;
    public double Zoom { get; private init; } = 3;
    public double EarthquakeZoom { get; private init; } = 30;
    public bool PreferAffectedLand { get; private init; } = true;
    public bool ShowDateLine { get; private init; }
    public Color DateLineColor { get; private init; } = Color.Parse("#BDFFFFFF");
    public double DateLineWidth { get; private init; } = 1.5;
    public bool DateLineDashed { get; private init; } = true;
    public bool ShowTerminator { get; private init; }
    public Color TerminatorColor { get; private init; } = Color.Parse("#80000000");
    public double TerminatorWidth { get; private init; } = 2;
    public double NightOverlayOpacity { get; private init; } = 0.25;
    public bool SimulationEnabled { get; private init; } = true;
    public bool SimulationShowMainlandStations { get; private init; }
    public string SimulationTitle { get; private init; } = Strings.SimulationDefaultTitle;
    public bool SimulationIsWarning { get; private init; } = true;
    public bool SimulationIsFinal { get; private init; }
    public int? SimulationSerial { get; private init; } = 1;
    public double SimulationMagnitude { get; private init; } = 5.8;
    public double SimulationDepthKm { get; private init; } = 10;
    public double SimulationLatitude { get; private init; } = 34.6937;
    public double SimulationLongitude { get; private init; } = 135.5023;
    public double SimulationElapsedSeconds { get; private init; }
    public bool Debug { get; private init; }
    public bool ShowFps { get; private init; }
    public bool RomanIntensity { get; private init; }
    public int TsunamiMaxRows { get; private init; } = 12;
    public double TsunamiPageSeconds { get; private init; } = 5;
    internal NhkTickerSettings NhkTicker { get; private init; } = new();
    internal const double DefaultHistoryLatestScale = 1.2;
    public double HistoryLatestScale { get; private init; } = DefaultHistoryLatestScale;
    public bool HistoryShowSource { get; private init; }
    public bool HistoryCenterSource { get; private init; }
    public int HistorySlideInMs { get; private init; } = 200;
    public int HistorySlideOutMs { get; private init; } = 200;
    public bool ShowJmaSource { get; private init; } = true;
    public bool ShowCencSource { get; private init; } = true;
    public bool ShowCwaSource { get; private init; } = true;
    public bool PopupOnEarthquakeWarning { get; private init; } = true;
    public bool PopupOnLocalFelt { get; private init; }
    public bool PopupOnLocalStrong { get; private init; }
    public bool PopupOnTsunamiWarning { get; private init; } = true;
    public double EarthquakeFocusSeconds { get; private init; } = 5;
    public double InformationDisplaySeconds { get; private init; } = 10;
    public double InformationDisplaySecondsWithActiveAlerts { get; private init; } = 5;
    public double EarthquakeFocusTransitionSeconds { get; private init; } = 1;
    public double EventDestructionCountdownSeconds { get; private init; } = 30;
    public double JmaFinalReportTimeoutSeconds { get; private init; } = 120;
    public Color Ocean { get; private init; } = Color.Parse("#071521");
    public Color Land { get; private init; } = Color.Parse("#263A42");
    public Color Boundary { get; private init; } = Color.Parse("#78909C");
    public Color PWave { get; private init; } = Color.Parse("#A0A0A0");
    public Color SWave { get; private init; } = Color.Parse("#FFFF00");
    public Color SWaveWarning { get; private init; } = Color.Parse("#FF0000");
    public double IntensityOverlayOpacity { get; private init; } = 0.72;
    public Color Shindo1 { get; private init; } = Color.Parse("#CFCFCF");
    public Color Shindo2 { get; private init; } = Color.Parse("#3FAFFF");
    public Color Shindo3 { get; private init; } = Color.Parse("#5FDF8F");
    public Color Shindo4 { get; private init; } = Color.Parse("#F7E757");
    public Color Shindo5Weak { get; private init; } = Color.Parse("#FF8F00");
    public Color Shindo5Strong { get; private init; } = Color.Parse("#FF4F00");
    public Color Shindo6Weak { get; private init; } = Color.Parse("#DF0F0F");
    public Color Shindo6Strong { get; private init; } = Color.Parse("#AF0000");
    public Color Shindo7 { get; private init; } = Color.Parse("#7F007F");
    public double WaveZoomOutDistanceKm { get; private init; } = 400;
    public double IntensitySiteAmplification { get; private init; } = 1.5;
    public double IntensityFiniteSourceDistanceFactor { get; private init; } = 0.25;
    public double ChinaIntensityBias { get; private init; } = -0.5;
    public int ChinaMinimumIntensity { get; private init; } = 2;
    private Color Intensity1 { get; init; } = Color.Parse("#9F9F9F");
    private Color Intensity3 { get; init; } = Color.Parse("#5FCFFF");
    internal EewSourceSettings EewSources { get; private init; } = new();
    public bool WolfxEnabled { get; private init; } = true;
    public bool JmaTsunamiEnabled { get; private init; } = true;
    public bool ShowTsunamiForecast { get; private init; }
    internal TsunamiFlash TsunamiFlash { get; private init; } = new();
    public string WolfxWebSocketUrl { get; private init; } = "wss://ws-api.wolfx.jp/all_eew";
    public bool WolfxReplyToHeartbeat { get; private init; }
    internal RunMode Mode { get; private init; }
    public bool WolfxReplay => Mode == RunMode.Replay;
    public bool Fictional => Mode == RunMode.Fictional;
    public bool JmaFlashEnabled { get; private init; } = true;
    internal StationStyle KyoshinStyle { get; private init; }
    public bool KyoshinShowShindo { get; private init; } = true;
    public bool KyoshinMonitorEnabled { get; private init; } = true;
    public bool WolfxValidateAlertTime { get; private init; } = true;
    public double WolfxMaxAlertAgeSeconds { get; private init; } = 300;

    internal string CacheRoot { get; private init; } = CacheDirectory;

    internal static string CacheDirectory
    {
        get
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (OperatingSystem.IsLinux())
            {
                root = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
                if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
                    root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
            }
            return Path.Combine(root, "QuakeO");
        }
    }

    public static AppSettings Load(string baseDirectory)
    {
        var path = Path.Combine(baseDirectory, "config.toml");
#if QUAKEO_BUNDLE
        // System installations have a read-only executable directory. Keep portable builds self-contained.
        if (baseDirectory == AppContext.BaseDirectory && Environment.ProcessPath is { } executable)
        {
            var template = path;
            var directory = Path.GetDirectoryName(executable)!;
            if (OperatingSystem.IsLinux() && (executable.StartsWith("/usr/", StringComparison.Ordinal) ||
                executable.StartsWith("/opt/", StringComparison.Ordinal)))
            {
                var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
                if (string.IsNullOrEmpty(config) || !Path.IsPathFullyQualified(config))
                    config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
                directory = Directory.CreateDirectory(Path.Combine(config, "QuakeO")).FullName;
            }
            path = Path.Combine(directory, "config.toml");
            if (!File.Exists(path) && File.Exists(template))
                File.Copy(template, path);
        }
#endif
#if DEBUG
        var marker = Path.Combine(baseDirectory, "QuakeO.dev");
        if (File.Exists(marker))
        {
            var project = File.ReadAllText(marker).Trim();
            if (Path.IsPathFullyQualified(project) && File.Exists(Path.Combine(project, "QuakeO.csproj")))
            {
                path = Path.Combine(project, "config.local.toml");
                var template = Path.Combine(project, "config.toml");
                if (!File.Exists(path) && File.Exists(template))
                    File.Copy(template, path);
            }
        }
#endif
        if (!File.Exists(path))
        {
            File.WriteAllText(path, DefaultToml);
        }

        return FromTable(baseDirectory, ReadTable(File.ReadAllText(path)), path);
    }

    internal static TomlTable ReadTable(string text) => TomlSerializer.Deserialize<TomlTable>(text)
        ?? throw new InvalidDataException(Strings.ConfigInvalid);

    internal static AppSettings FromTable(string baseDirectory, TomlTable root, string configPath)
    {
        var app = Section(root, "app");
        var sounds = Section(root, "sounds");
        var map = Section(root, "map");
        var colors = Section(root, "colors");
        var wave = Section(root, "wave");
        var display = Section(root, "display");
        var ticker = Section(root, "nhk_ticker");
        ticker.TryGetValue("minimum_shindo", out var minimumShindo);
        var intensity = Section(root, "intensity");
        var simulation = Section(root, "simulation");
        var alerts = Section(root, "alerts");
        var wolfx = Section(root, "wolfx");
        var flash = Section(root, "tsunami_flash");
        var stations = Section(root, "kyoshin_monitor");
        var mode = ReadMode(root);

        double SourceParameter(string key, double fallback, double maximum = double.MaxValue)
        {
            var value = GetDouble(simulation, key, fallback);
            if (!double.IsFinite(value))
                return fallback;
            return mode == RunMode.Fictional ? value : Math.Clamp(value, 0, maximum);
        }

        var geoJsonDirectory = GetString(
            map,
            "geojson_directory",
            GetString(map, "geojson_path", "Data"));
        if (Path.HasExtension(geoJsonDirectory))
        {
            geoJsonDirectory = Path.GetDirectoryName(geoJsonDirectory) ?? "Data";
        }

        if (!Path.IsPathRooted(geoJsonDirectory))
        {
            geoJsonDirectory = Path.GetFullPath(Path.Combine(baseDirectory, geoJsonDirectory));
        }

        var intensityRegionsGeoJson = GetString(
            map,
            "intensity_regions_geojson",
            "jp_eqinfo_0.01_simplified.geojson");
        if (string.IsNullOrWhiteSpace(intensityRegionsGeoJson))
        {
            intensityRegionsGeoJson = "jp_eqinfo_0.01_simplified.geojson";
        }

        var intensityRegionsGeoJsonPath = Path.IsPathRooted(intensityRegionsGeoJson)
            ? Path.GetFullPath(intensityRegionsGeoJson)
            : Path.GetFullPath(Path.Combine(geoJsonDirectory, intensityRegionsGeoJson));
        var chinaCountiesTopoJson = GetString(map, "china_counties_topojson", "xian_quanguo.aligned.json");
        var chinaCountiesTopoJsonPath = Path.IsPathRooted(chinaCountiesTopoJson)
            ? Path.GetFullPath(chinaCountiesTopoJson)
            : Path.GetFullPath(Path.Combine(geoJsonDirectory, chinaCountiesTopoJson));
        var taiwanRegionsGeoJson = GetString(map, "taiwan_regions_geojson", "taiwan.json");

        var cache = Section(root, "cache");
        var cacheRoot = CacheDirectory;
        var location = GetString(cache, "mode", "system");
        var custom = GetString(cache, "directory", "").Trim();
        if (location == "program")
        {
            var program = baseDirectory;
#if QUAKEO_BUNDLE
            program = Path.GetDirectoryName(Environment.ProcessPath) ?? baseDirectory;
#endif
            cacheRoot = Path.Combine(program, "Cache");
        }
        else if (location == "custom" && Path.IsPathFullyQualified(custom))
            cacheRoot = Path.GetFullPath(custom);

        // Preserve the legacy per-map override until a global location is selected.
        var legacy = GetString(map, "tile_cache_directory", "");
        var tileCacheDirectory = !cache.ContainsKey("mode") && !string.IsNullOrWhiteSpace(legacy)
            ? Path.GetFullPath(legacy, baseDirectory)
            : Path.Combine(cacheRoot, "MapTiles");

        return new AppSettings
        {
            BaseDirectory = baseDirectory,
            ConfigPath = configPath,
            Source = root,
            Fullscreen = GetBool(app, "fullscreen", true),
            AutoStart = GetBool(app, "auto_start", false),
            MinimizeOnAutoStart = GetBool(app, "minimize_on_auto_start", false),
            AutoDownloadUpdates = GetBool(app, "auto_download_updates", true),
            InstallUpdatesOnExit = GetBool(app, "install_updates_on_exit", true),
            MutedSounds = Enum.GetValues<EarthquakeSound>().Where(sound =>
                !GetBool(sounds, Path.GetFileNameWithoutExtension(EarthquakeAudioService.GetFileName(sound)), true)).ToHashSet(),
            CacheRoot = cacheRoot,
            Voice = VoiceSettings.Read(Section(root, "voice"), cacheRoot),
            Location = LocationSettings.Parse(Section(root, "location")),
            GeoJsonDirectory = geoJsonDirectory,
            TileCacheDirectory = tileCacheDirectory,
            IntensityRegionsGeoJsonPath = intensityRegionsGeoJsonPath,
            ChinaCountiesTopoJsonPath = chinaCountiesTopoJsonPath,
            TaiwanRegionsGeoJsonPath = Path.GetFullPath(taiwanRegionsGeoJson, geoJsonDirectory),
            ChinaCountyOffsetLatitude = Math.Clamp(GetDouble(map, "china_county_offset_latitude", 0), -5, 5),
            ChinaCountyOffsetLongitude = Math.Clamp(GetDouble(map, "china_county_offset_longitude", 0), -5, 5),
            CenterLatitude = GetDouble(map, "center_latitude", 31.77122),
            CenterLongitude = GetDouble(map, "center_longitude", 113.74282),
            Zoom = Math.Clamp(GetDouble(map, "zoom", 3), 0.1, 10),
            EarthquakeZoom = Math.Clamp(GetDouble(map, "earthquake_zoom", 30), 0.1, 60),
            PreferAffectedLand = GetBool(map, "prefer_affected_land", true),
            ShowDateLine = GetBool(map, "show_date_line", false),
            DateLineColor = GetColor(map, "date_line_color", "#BDFFFFFF"),
            DateLineWidth = GetMapStyleValue(map, "date_line_width", 1.5, 20),
            DateLineDashed = GetBool(map, "date_line_dashed", true),
            ShowTerminator = GetBool(map, "show_terminator", false),
            TerminatorColor = GetColor(map, "terminator_color", "#80000000"),
            TerminatorWidth = GetMapStyleValue(map, "terminator_width", 2, 20),
            NightOverlayOpacity = GetMapStyleValue(map, "night_overlay_opacity", 0.25, 1),
            SimulationEnabled = GetBool(simulation, "enabled", true),
            SimulationShowMainlandStations = GetBool(simulation, "show_mainland_stations", false),
            SimulationTitle = GetString(simulation, "title", Strings.SimulationDefaultTitle),
            SimulationIsWarning = GetBool(simulation, "is_warning", true),
            SimulationIsFinal = GetBool(simulation, "is_final", false),
            SimulationSerial = GetInteger(simulation, "serial", 1),
            SimulationMagnitude = SourceParameter("magnitude", 5.8, 10),
            SimulationDepthKm = SourceParameter("depth_km", 10),
            SimulationLatitude = Math.Clamp(GetDouble(simulation, "latitude", 34.6937), -90, 90),
            SimulationLongitude = Math.Clamp(GetDouble(simulation, "longitude", 135.5023), -180, 180),
            SimulationElapsedSeconds = Math.Max(0, GetDouble(simulation, "elapsed_seconds", 0)),
            Debug = GetBool(display, "debug", false),
            ShowFps = GetBool(display, "show_fps", false),
            RomanIntensity = GetBool(display, "roman_intensity", false),
            TsunamiMaxRows = Math.Max(2, GetInteger(display, "tsunami_max_rows", 12) ?? 12),
            TsunamiPageSeconds = GetDuration(display, "tsunami_page_seconds", 5),
            NhkTicker = new NhkTickerSettings(GetBool(ticker, "jma_enabled", GetBool(ticker, "enabled", true)),
                GetDuration(ticker, "page_seconds", 4),
                NhkTickerSettings.ReadMinimumBand(minimumShindo), GetInteger(ticker, "play_count", 1) ?? 1,
                Math.Clamp(GetInteger(ticker, "minimum_intensity", 5) ?? 5, 1, 12),
                GetBool(ticker, "cenc_enabled", GetBool(ticker, "enabled", true))),
            HistoryLatestScale = GetHistoryLatestScale(display),
            HistoryShowSource = GetBool(display, "history_show_source", false),
            HistoryCenterSource = GetBool(display, "history_center_source", false),
            HistorySlideInMs = GetMilliseconds(display, "history_slide_in_ms", 200),
            HistorySlideOutMs = GetMilliseconds(display, "history_slide_out_ms", 200),
            ShowJmaSource = GetBool(display, "show_jma_source", true),
            ShowCencSource = GetBool(display, "show_cenc_source", true),
            ShowCwaSource = GetBool(display, "show_cwa_source", true),
            PopupOnEarthquakeWarning = GetBool(alerts, "popup_on_earthquake_warning", true),
            PopupOnLocalFelt = GetBool(alerts, "popup_on_local_felt", false),
            PopupOnLocalStrong = GetBool(alerts, "popup_on_local_strong", false),
            PopupOnTsunamiWarning = GetBool(alerts, "popup_on_tsunami_warning", true),
            EarthquakeFocusSeconds = Math.Clamp(GetDouble(alerts, "focus_seconds", 5), 1, 300),
            InformationDisplaySeconds = GetDuration(alerts, "information_display_seconds", 10),
            InformationDisplaySecondsWithActiveAlerts = GetDuration(
                alerts, "information_display_seconds_with_active_alerts", 5),
            EarthquakeFocusTransitionSeconds = Math.Clamp(
                GetDouble(alerts, "focus_transition_seconds", 1),
                0,
                10),
            JmaFinalReportTimeoutSeconds = GetDuration(alerts, "jma_final_report_timeout_seconds", 120),
            EventDestructionCountdownSeconds = Math.Clamp(
                GetDouble(alerts, "event_destruction_countdown_seconds", 30),
                0,
                3600),
            Ocean = GetColor(colors, "ocean", "#071521"),
            Land = GetColor(colors, "land", "#263A42"),
            Boundary = GetColor(colors, "boundary", "#78909C"),
            PWave = GetColor(colors, "p_wave", "#A0A0A0"),
            SWave = GetColor(colors, "s_wave", "#FFFF00"),
            SWaveWarning = GetColor(colors, "s_wave_warning", "#FF0000"),
            IntensityOverlayOpacity = Math.Clamp(GetDouble(colors, "intensity_overlay_opacity", 0.72), 0, 1),
            Shindo1 = GetColor(colors, "shindo_1", "#CFCFCF"),
            Shindo2 = GetColor(colors, "shindo_2", "#3FAFFF"),
            Shindo3 = GetColor(colors, "shindo_3", "#5FDF8F"),
            Shindo4 = GetColor(colors, "shindo_4", "#F7E757"),
            Shindo5Weak = GetColor(colors, "shindo_5_weak", "#FF8F00"),
            Shindo5Strong = GetColor(colors, "shindo_5_strong", "#FF4F00"),
            Shindo6Weak = GetColor(colors, "shindo_6_weak", "#DF0F0F"),
            Shindo6Strong = GetColor(colors, "shindo_6_strong", "#AF0000"),
            Shindo7 = GetColor(colors, "shindo_7", "#7F007F"),
            WaveZoomOutDistanceKm = Math.Max(1, GetDouble(wave, "zoom_out_distance_km", 400)),
            IntensitySiteAmplification = Math.Clamp(GetDouble(intensity, "site_amplification", 1.5), 0.1, 10),
            IntensityFiniteSourceDistanceFactor = Math.Clamp(
                GetDouble(intensity, "finite_source_distance_factor", 0.25),
                0,
                1),
            ChinaIntensityBias = Math.Clamp(
                GetDouble(intensity, "china_intensity_bias", -0.5),
                -4,
                4),
            ChinaMinimumIntensity = Math.Clamp(
                GetInteger(intensity, "china_minimum_intensity", 2) ?? 2,
                1,
                12),
            Intensity1 = GetColor(colors, "china_intensity_1", "#9F9F9F"),
            Intensity3 = GetColor(colors, "china_intensity_3", "#5FCFFF"),
            WolfxEnabled = mode != RunMode.Fictional && GetBool(wolfx, "enabled", true),
            EewSources = new EewSourceSettings(
                GetBool(wolfx, "cenc_eew_enabled", true),
                GetBool(wolfx, "jma_eew_enabled", true),
                GetBool(wolfx, "cwa_eew_enabled", true),
                GetBool(wolfx, "sc_eew_enabled", true),
                GetBool(wolfx, "cq_eew_enabled", true),
                GetBool(wolfx, "fj_eew_enabled", true)),
            JmaTsunamiEnabled = mode != RunMode.Fictional && GetBool(wolfx, "jma_tsunami_enabled", true),
            ShowTsunamiForecast = GetBool(wolfx, "show_tsunami_forecast", false),
            TsunamiFlash = new TsunamiFlash(
                GetMilliseconds(flash, "fade_in_ms", 100),
                GetMilliseconds(flash, "on_ms", 3000),
                GetMilliseconds(flash, "fade_out_ms", 500),
                GetMilliseconds(flash, "off_ms", 400)),
            WolfxWebSocketUrl = GetString(
                wolfx,
                "websocket_url",
                "wss://ws-api.wolfx.jp/all_eew").Trim(),
            WolfxReplyToHeartbeat = GetBool(wolfx, "reply_to_heartbeat", false),
            Mode = mode,
            JmaFlashEnabled = mode == RunMode.Normal && GetBool(Section(root, "jma_flash"), "enabled", true),
            KyoshinMonitorEnabled = mode == RunMode.Normal && GetBool(stations, "enabled", true),
            KyoshinShowShindo = GetBool(stations, "show_shindo", true),
            KyoshinStyle = GetString(stations, "style", "mix").Trim().ToLowerInvariant() switch
            {
                "nied" => StationStyle.Nied,
                "srev" => StationStyle.Srev,
                _ => StationStyle.Mix
            },
            WolfxValidateAlertTime = mode == RunMode.Normal && GetBool(wolfx, "validate_alert_time", true),
            WolfxMaxAlertAgeSeconds = Math.Clamp(
                GetDouble(wolfx, "max_alert_age_seconds", 300),
                1,
                86400)
        };
    }

    public Earthquake CreateSimulatedEarthquake(DateTimeOffset now)
        => new(
            SimulationTitle,
            SimulationMagnitude,
            SimulationDepthKm,
            SimulationLatitude,
            SimulationLongitude,
            now.AddSeconds(-SimulationElapsedSeconds),
            SimulationIsFinal ? Strings.SimulationFinal : SimulationIsWarning ? Strings.SimulationAlert : Strings.SimulationForecast,
            IsWarning: SimulationIsWarning,
            IsFinal: SimulationIsFinal,
            Serial: SimulationSerial,
            Source: EarthquakeSource.Simulation);

    public Color GetIntensityColor(int band)
        => band switch
        {
            1 => Shindo1,
            2 => Shindo2,
            3 => Shindo3,
            4 => Shindo4,
            5 => Shindo5Weak,
            6 => Shindo5Strong,
            7 => Shindo6Weak,
            8 => Shindo6Strong,
            9 => Shindo7,
            _ => throw new ArgumentOutOfRangeException(nameof(band))
        };

    // The shared map key has two intensity-only steps and one shindo-only step (6+).
    public Color GetChinaIntensityColor(int intensity) => intensity switch
    {
        1 => Intensity1,
        2 => Shindo1,
        3 => Intensity3,
        4 => Shindo2,
        5 => Shindo3,
        6 => Shindo4,
        7 => Shindo5Weak,
        8 => Shindo5Strong,
        9 => Shindo6Weak,
        10 or 11 or 12 => Shindo7,
        _ => throw new ArgumentOutOfRangeException(nameof(intensity))
    };

    public Color GetIntensityOverlayColor(int band) => WithOverlayOpacity(GetIntensityColor(band));

    public Color GetChinaIntensityOverlayColor(int intensity) => WithOverlayOpacity(GetChinaIntensityColor(intensity));

    private Color WithOverlayOpacity(Color color) => Color.FromArgb(
        (byte)Math.Round(color.A * IntensityOverlayOpacity), color.R, color.G, color.B);

    internal static RunMode ReadMode(TomlTable root) =>
        GetString(Section(root, "app"), "mode", "").Trim().ToLowerInvariant() switch
        {
            "fictional" => RunMode.Fictional,
            "replay" => RunMode.Replay,
            "" when GetBool(Section(root, "wolfx"), "replay", false) => RunMode.Replay,
            _ => RunMode.Normal
        };

    private static TomlTable Section(TomlTable root, string name)
        => root.TryGetValue(name, out var value) && value is TomlTable section
            ? section
            : new TomlTable();

    private static string GetString(TomlTable table, string key, string fallback)
        => table.TryGetValue(key, out var value) && value is string text ? text : fallback;

    private static bool GetBool(TomlTable table, string key, bool fallback)
        => table.TryGetValue(key, out var value) && value is bool flag ? flag : fallback;

    private static double GetDuration(TomlTable table, string key, double fallback)
    {
        var seconds = GetDouble(table, key, fallback);
        return double.IsFinite(seconds) ? Math.Clamp(seconds, 1, 300) : fallback;
    }

    private static double GetHistoryLatestScale(TomlTable display)
    {
        if (!display.TryGetValue("history_latest_scale", out var value) || value is not (double or long))
            return DefaultHistoryLatestScale;
        var scale = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
        return double.IsFinite(scale) ? Math.Clamp(scale, 0.5, 3) : DefaultHistoryLatestScale;
    }

    private static int GetMilliseconds(TomlTable table, string key, int fallback)
        => table.TryGetValue(key, out var value) && value is long ms and >= 0 and <= int.MaxValue
            ? (int)ms : fallback;

    private static double GetMapStyleValue(TomlTable map, string key, double fallback, double maximum)
    {
        var value = GetDouble(map, key, fallback);
        return double.IsFinite(value) ? Math.Clamp(value, 0, maximum) : fallback;
    }

    private static double GetDouble(TomlTable table, string key, double fallback)
        => table.TryGetValue(key, out var value) && value is IConvertible convertible
            ? convertible.ToDouble(System.Globalization.CultureInfo.InvariantCulture)
            : fallback;

    private static int? GetInteger(TomlTable table, string key, int? fallback)
    {
        if (!table.TryGetValue(key, out var value) || value is not IConvertible convertible)
        {
            return fallback;
        }

        var number = convertible.ToDouble(System.Globalization.CultureInfo.InvariantCulture);
        return double.IsFinite(number) &&
               number >= 1 &&
               number <= int.MaxValue &&
               number == Math.Truncate(number)
            ? (int)number
            : fallback;
    }

    private static Color GetColor(TomlTable table, string key, string fallback)
        => Color.Parse(GetString(table, key, fallback));

    internal static (int? Band, string? Label) ParseChinaIntensity(string? value)
    {
        value = value?.Trim();
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
            number is >= 0 and <= 12)
            return ((int)Math.Round(number, MidpointRounding.AwayFromZero), number.ToString("0.#", CultureInfo.InvariantCulture));

        for (var i = 1; i <= 12; i++)
            if (value == GetRomanIntensityLabel(i))
                return (i, value);
        return (null, null);
    }

    internal string FormatChinaIntensity(int intensity, string? reading = null)
    {
        // Do not round away fractional readings supplied by an agency.
        if (reading?.Contains('.') == true)
            return reading;
        return RomanIntensity && intensity is >= 1 and <= 12
            ? GetRomanIntensityLabel(intensity)
            : intensity.ToString(CultureInfo.InvariantCulture);
    }

    public static string GetRomanIntensityLabel(int intensity)
        => intensity switch
        {
            1 => "I",
            2 => "II",
            3 => "III",
            4 => "IV",
            5 => "V",
            6 => "VI",
            7 => "VII",
            8 => "VIII",
            9 => "IX",
            10 => "X",
            11 => "XI",
            12 => "XII",
            _ => "?"
        };

    internal const string DefaultToml = """
        [app]
        # normal, replay (Wolfx clock), fictional (offline simulated stations). Restart to apply.
        mode = "normal"
        fullscreen = true
        # Start QuakeO at user login. Manual launches always open the window normally.
        auto_start = false
        minimize_on_auto_start = false
        # Check at startup and every six hours. Fictional mode skips GitHub.
        auto_download_updates = true
        # Windows single-file builds only. Closing to the tray does not install.
        install_updates_on_exit = true

        [sounds]
        eew_new = true
        eew_alert = true
        eew_update = true
        eew_final = true
        eew_cancelled = true
        eqinfo = true
        shake_alert = true
        strong_shake_alert = true
        countdown = true
        arrived = true
        arrived_strong = true
        tsunami_update = true
        tsunami_alert = true
        tsunami_clear = true

        [cache]
        # system, program (Cache next to the app) or custom (absolute directory). Restart to apply.
        mode = "system"
        directory = ""

        [voice]
        # off, fixed, edge or custom. Each line number matches Voices/QuakeO.txt, starting at 00.
        mode = "off"
        tone = "teto"
        edge_language = "ja"
        japanese_kana = false
        edge_ja = "Nanami"
        edge_zh = "Xiaoxiao"
        edge_en = "Jenny"
        edge_rate = 0
        # Maximum simultaneous syntheses for Edge or custom TTS (1-16).
        tts_parallelism = 3
        # Custom TTS uses the same language and rate. Return WAV or MP3.
        custom_transport = "http"
        custom_voice = "default"
        custom_url = "http://127.0.0.1:5000/tts"
        # GET if the URL contains {text}, otherwise POST JSON.
        custom_body = '{"text":"{text}","language":"{language}","voice":"{voice}","rate":{rate}}'
        # Absolute executable path and JSON array of arguments. Defaults to UTF-8 stdin and audio on stdout.
        custom_program = ""
        custom_args = "[]"
        announce_source = true
        announce_jma_areas = true
        # Independent of the ticker. Accepts 1-4, "5-", "5+", "6-", "6+", 7.
        jma_minimum_shindo = 3
        announce_cenc_areas = true
        disaster_reminder = true
        announce_tsunami_warnings = true
        announce_tsunami_observations = true
        line_00 = true
        line_01 = true
        line_02 = true
        line_03 = true
        line_04 = true
        line_05 = true
        line_06 = true
        line_07 = true
        line_08 = true
        line_09 = true
        line_10 = true
        line_11 = true
        line_12 = true
        line_13 = true
        line_14 = true
        line_15 = true
        line_16 = true
        line_17 = true
        line_18 = true
        line_19 = true
        line_20 = true
        line_21 = true
        line_22 = true
        line_23 = true
        line_24 = true
        line_25 = true
        line_26 = true
        line_27 = true
        line_28 = true
        line_29 = true
        line_30 = true
        line_31 = true
        line_32 = true
        line_33 = true
        line_34 = true
        line_35 = true
        line_36 = true
        line_37 = true
        line_38 = true
        line_39 = true
        line_40 = true
        line_41 = true
        line_42 = true
        line_43 = true
        line_44 = true
        line_45 = true
        line_46 = true
        line_47 = true
        line_48 = true
        line_49 = true
        line_50 = true

        [display]
        debug = false
        show_fps = false
        roman_intensity = false
        # Maximum table rows per page including group headers (minimum 2, also limited by window height).
        tsunami_max_rows = 12
        # Seconds per page when the tsunami table spans multiple pages (1-300).
        tsunami_page_seconds = 5.0
        # Scale of the newest earthquake relative to other history rows (0.5-3).
        history_latest_scale = 1.2
        history_show_source = false
        history_center_source = false
        # Earthquake history slide durations in milliseconds. Set either to 0 for an instant change.
        history_slide_in_ms = 200
        history_slide_out_ms = 200
        show_jma_source = true
        show_cenc_source = true
        show_cwa_source = true

        [nhk_ticker]
        jma_enabled = true
        cenc_enabled = true
        # Total automatic passes per bulletin, including the first (minimum 1).
        play_count = 1
        # Seconds per page, including the headline and hypocenter (1-300).
        page_seconds = 4.0
        # Inclusive observed shindo threshold: 1-4, "5-", "5+", "6-", "6+", 7.
        minimum_shindo = 3
        # Inclusive CENC county threshold for both the ticker and speech, independent of map colors.
        minimum_intensity = 5

        [location]
        # Enable the marker and local S-wave alerts after setting both coordinates.
        enabled = false
        # Use map coordinates in decimal degrees. Scale follows the location, not the epicenter.
        # Set latitude and longitude here or pick a point in settings.
        # Both thresholds are inclusive. China intensity (also outside mapped regions) 1-12.
        # Japan/Taiwan shindo 1-4, "5-", "5+", "6-", "6+", 7. Zero predictions are not shown.
        felt_intensity = 2
        strong_intensity = 5
        felt_shindo = 1
        strong_shindo = 4
        # Keep the epicenter and location clear of panels when local shaking reaches the strong threshold.
        fit_strong_alert = false

        [map]
        geojson_directory = "Data"
        intensity_regions_geojson = "jp_eqinfo_0.01_simplified.geojson"
        # Pre-aligned to china_provinces.geojson by Calibration/align_counties.py.
        china_counties_topojson = "xian_quanguo.aligned.json"
        # Native GeoJSON coordinates, independent of county offsets.
        taiwan_regions_geojson = "taiwan.json"
        # Additional manual offsets in degrees. Keep both at zero for the aligned file.
        china_county_offset_latitude = 0.0
        china_county_offset_longitude = 0.0
        center_latitude = 31.77122
        center_longitude = 113.74282
        zoom = 3.0
        earthquake_zoom = 30.0
        # Bias alert cameras toward land with estimated shaking, keeping the epicenter visible.
        prefer_affected_land = true
        show_date_line = false
        date_line_color = "#BDFFFFFF"
        date_line_width = 1.5
        date_line_dashed = true
        show_terminator = false
        # Line color (#RRGGBB or #AARRGGBB), width (0-20) and night opacity (0-1).
        terminator_color = "#80000000"
        terminator_width = 2.0
        night_overlay_opacity = 0.25

        [colors]
        ocean = "#071521"
        land = "#263A42"
        boundary = "#78909C"
        # P wave for all events, S wave for forecasts and S wave for warnings.
        p_wave = "#A0A0A0"
        s_wave = "#FFFF00"
        s_wave_warning = "#FF0000"
        intensity_overlay_opacity = 0.72
        # Shared map colors. Intensities 2, 4-9 and 10+ use shindo 1, 2-6 weak and 7 respectively.
        shindo_1 = "#CFCFCF"
        shindo_2 = "#3FAFFF"
        shindo_3 = "#5FDF8F"
        shindo_4 = "#F7E757"
        shindo_5_weak = "#FF8F00"
        shindo_5_strong = "#FF4F00"
        shindo_6_weak = "#DF0F0F"
        shindo_6_strong = "#AF0000"
        shindo_7 = "#7F007F"
        china_intensity_1 = "#9F9F9F"
        china_intensity_3 = "#5FCFFF"

        [wave]
        # P/S travel times use embedded JMA2001 and IASP91 tables.
        zoom_out_distance_km = 400.0

        [intensity]
        # PGV amplification for Japan and the county intensity model. Taiwan uses its own PGA/PGV model.
        site_amplification = 1.5
        # Fraction of source radius growth above Mw 8.2; set to 0 to disable.
        finite_source_distance_factor = 0.25
        # Conservative correction for the approximate China attenuation model.
        china_intensity_bias = -0.5
        # Suppress the unreliable far-field intensity-I contour by default; set to 1 to show it.
        china_minimum_intensity = 2
        # Chinese county shading is a visualization approximation, not an official intensity forecast.

        [tsunami_flash]
        # Coastline animation in milliseconds. Set all four to 0 for steady display.
        fade_in_ms = 100
        on_ms = 3000
        fade_out_ms = 500
        off_ms = 400

        [kyoshin_monitor]
        # Yahoo! JAPAN / NIED live station dots. Uses the system proxy. Always off during Wolfx replay.
        enabled = true
        # Live and fictional station dot styles: mix, nied, srev
        style = "mix"
        # Show station numbers (shindo or mainland intensity) from level 1 at map zoom 4 and above.
        show_shindo = true

        [jma_flash]
        # Check JMA directly for VXSE51 every 15 seconds. Always off during replay.
        enabled = true

        [wolfx]
        enabled = true
        # Earthquake early warnings only. Earthquake information and tsunami reports are independent.
        cenc_eew_enabled = true
        jma_eew_enabled = true
        cwa_eew_enabled = true
        # Accept each regional EEW feed independently of national CENC warnings.
        sc_eew_enabled = true
        cq_eew_enabled = true
        fj_eew_enabled = true
        # Receive JMA tsunami snapshots over this same Wolfx connection.
        jma_tsunami_enabled = true
        # Show forecast-only coasts and details alongside advisories and warnings.
        show_tsunami_forecast = false
        websocket_url = "wss://ws-api.wolfx.jp/all_eew"
        reply_to_heartbeat = false
        # Applies to all WebSocket EEW reports outside replay mode.
        validate_alert_time = true
        # Outside replay, limit validated EEW reports and initial earthquake information by age.
        max_alert_age_seconds = 300.0

        [simulation]
        enabled = true
        # Show mainland stations only during their own fictional CENC warning.
        show_mainland_stations = false
        title = "F9 模拟地震预警"
        is_warning = true
        is_final = false
        serial = 1
        # Fictional mode accepts any finite magnitude and depth for the hidden source.
        magnitude = 5.8
        depth_km = 10.0
        latitude = 34.6937
        longitude = 135.5023
        elapsed_seconds = 0.0

        [alerts]
        # Bring the main window forward on new warnings and upgrades. Sounds are independent.
        popup_on_earthquake_warning = true
        # Independent local tiers from [location]. Felt excludes strong. Pop up on entry or upgrade.
        popup_on_local_felt = false
        popup_on_local_strong = false
        popup_on_tsunami_warning = true
        focus_seconds = 5.0
        focus_transition_seconds = 1.0
        # Earthquake information display time in seconds (1-300), excluding camera transition.
        # The second duration applies while any EEW forecast or warning is active.
        information_display_seconds = 10.0
        information_display_seconds_with_active_alerts = 5.0
        # Wait for the JMA final report after each new bulletin (1-300 seconds).
        jma_final_report_timeout_seconds = 120.0
        # Start this delay after S-wave coverage and, for JMA, final report or timeout.
        event_destruction_countdown_seconds = 30.0
        """;
}

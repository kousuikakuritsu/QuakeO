using QuakeO.Configuration;
using QuakeO.Maps;
using QuakeO.Models;

if (args is ["settings"])
{
    SettingsChecks.Run();
    return;
}

if (args is ["history"])
{
    HistoryChecks.Run();
    return;
}

if (args is ["history-live"])
{
    await HistoryChecks.RunLiveAsync();
    return;
}

if (args is ["tray"])
{
    LocalAlertChecks.CheckTray();
    return;
}

if (args is ["jma-areas"] or ["jma-areas", _] or ["jma-flash", _])
{
    await JmaAreaChecks.RunAsync(args.ElementAtOrDefault(1), args[0] == "jma-flash");
    return;
}

if (args is ["kyoshin"] or ["kyoshin-live"])
{
    await KyoshinChecks.RunAsync(args[0] == "kyoshin-live");
    return;
}

if (args is ["local"])
{
    LocalAlertChecks.Run();
    return;
}

if (args is ["multi"])
{
    MultiAlertChecks.Run();
    return;
}

if (args is ["waves"])
{
    WaveChecks.Run();
    return;
}

if (args is ["wave-render"])
{
    WaveRenderChecks.Run();
    return;
}

if (args is ["ws-send"])
{
    WebSocketSendChecks.RunAsync().GetAwaiter().GetResult();
    return;
}

if (args is ["clock"])
{
    ReplayClockChecks.Run();
    return;
}

if (args is ["tsunami"] or ["tsunami", _])
{
    TsunamiChecks.Run(args.Length == 2 ? args[1] : null);
    return;
}

if (args is ["taiwan"])
{
    TaiwanChecks.Run();
    return;
}

// Use the application's actual region geometry and thresholds. No window or audio.
var regions = GeoJsonLoader.LoadSeismicRegions("Data/jp_eqinfo_0.01_simplified.geojson");
var layer = new IntensityRegionLayer(regions, new AppSettings());
var template = new Earthquake("", 0, 0, 0, 0, DateTimeOffset.UnixEpoch, "");
const string directory = "Calibration/raw/";
if (args is ["distances"])
{
    using var input = new BinaryReader(File.OpenRead(directory + "locations.bin"));
    using var output = new BinaryWriter(File.Create(directory + "distances.bin"));
    output.Write(regions.Count);
    while (input.BaseStream.Position < input.BaseStream.Length)
    {
        var quake = template with { Latitude = input.ReadDouble(), Longitude = input.ReadDouble() };
        foreach (var distance in layer.GetEpicenterDistances(quake))
        {
            output.Write(distance);
        }
    }
}
else if (args is ["check"])
{
    var china = new IntensityRegionLayer([], new AppSettings(), IntensityRegionScale.ChinaMacroseismic);
    if (layer.GetMaximumAffectedRegionDistanceKm(template) != 0)
    {
        throw new InvalidDataException("M0 must not produce a forecast.");
    }
    using var cases = new BinaryReader(File.OpenRead(directory + "cases.bin"));
    var count = 0;
    while (cases.BaseStream.Position < cases.BaseStream.Length)
    {
        var quake = template with { Magnitude = cases.ReadDouble(), DepthKm = cases.ReadDouble() };
        var distance = cases.ReadDouble();
        var regionIndex = (int)cases.ReadDouble();
        var expected = cases.ReadDouble();
        quake = quake with { Latitude = cases.ReadDouble(), Longitude = cases.ReadDouble() };
        var target = regionIndex < 0 ? china : layer;
        var actual = target.EstimateIntensityBand(target.PrepareAttenuation(quake), distance, regionIndex);
        if (actual != expected)
        {
            throw new InvalidDataException($"Case {count}: M{quake.Magnitude}, H{quake.DepthKm}, R{distance}, expected {expected}, got {actual}");
        }
        count++;
    }
    Console.WriteLine($"Verified {count} forecasts.");
}
else
{
    throw new ArgumentException("Expected distances, check or taiwan");
}

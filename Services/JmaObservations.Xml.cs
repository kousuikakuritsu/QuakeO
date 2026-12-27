using System.Globalization;
using System.Net;
using System.Xml;
using System.Xml.Linq;
using QuakeO.Models;

namespace QuakeO.Services;

internal static partial class JmaObservations
{
    private const string XmlRoot = "https://www.data.jma.go.jp/developer/xml/";
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Head = "http://xml.kishou.go.jp/jmaxml1/informationBasis1/";
    private static readonly XNamespace Body = "http://xml.kishou.go.jp/jmaxml1/body/seismology1/";

    private static async Task<AreaBands?> LoadXmlAsync(HttpClient client, string id,
        EarthquakeInformation info, CancellationToken token)
    {
        // The high-frequency Atom feed refreshes once per minute. It contains
        // issue times, not EventIDs, so verify the actual report before use.
        var seen = new HashSet<string>();
        foreach (var delay in new[] { 500, 60000 })
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
            try
            {
                var feed = await GetXmlAsync(client, "feed/eqvol.xml", token).ConfigureAwait(false);
                var candidates = feed.Elements(Atom + "entry")
                    .Where(entry => MatchesTitle((string?)entry.Element(Atom + "title"), EarthquakeInformation.DetailTitle))
                    .Where(entry => DateTimeOffset.TryParse((string?)entry.Element(Atom + "updated"),
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var issued) &&
                        (issued - info.OriginTimeUtc).TotalMinutes is >= 0 and <= 30)
                    .Take(3);
                foreach (var entry in candidates)
                {
                    var url = (string?)entry.Element(Atom + "link")?.Attribute("href");
                    if (url is null || !url.StartsWith(XmlRoot + "data/", StringComparison.Ordinal) || seen.Contains(url))
                        continue;
                    var file = url[(XmlRoot.Length + 5)..];
                    if (!file.Contains("_VXSE53_", StringComparison.Ordinal) ||
                        !file.EndsWith(".xml", StringComparison.Ordinal) ||
                        !file.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.'))
                        continue;
                    var root = await GetXmlAsync(client, "data/" + file, token).ConfigureAwait(false);
                    var head = root.Element(Head + "Head");
                    if (head?.Element(Head + "EventID")?.Value != id)
                    {
                        seen.Add(url);
                        continue;
                    }
                    if (root.Element(root.Name.Namespace + "Control")?.Element(root.Name.Namespace + "Status")?.Value != "通常" ||
                        !MatchesTitle((string?)head.Element(Head + "Title"), EarthquakeInformation.DetailTitle) ||
                        (string?)head.Element(Head + "InfoType") is not ("発表" or "訂正"))
                        return null;

                    var body = root.Element(Body + "Body");
                    var observation = body?.Element(Body + "Intensity")?.Element(Body + "Observation");
                    if (observation is null)
                        break;
                    var forecast = body?.Element(Body + "Comments")?.Element(Body + "ForecastComment");
                    var bands = new AreaBands
                    {
                        ForecastComment = forecast?.Element(Body + "Text")?.Value,
                        ForecastCodes = forecast?.Element(Body + "Code")?.Value
                    };
                    foreach (var area in observation.Elements(Body + "Pref").Elements(Body + "Area"))
                        AddBand(bands, (string?)area.Element(Body + "Code"), (string?)area.Element(Body + "Name"),
                            (string?)area.Element(Body + "MaxInt"), false);
                    if (bands.Count > 0 && (Shindo.GetBand(Shindo.Parse(info.MaximumIntensity)) is not int peak ||
                                            peak == bands.Values.Max()))
                        return bands;
                    break;
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return null;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or XmlException or
                OperationCanceledException or NotSupportedException)
            {
                token.ThrowIfCancellationRequested();
            }
        }
        return null;
    }

    private static async Task<XElement> GetXmlAsync(HttpClient client, string path, CancellationToken token)
    {
        var bytes = await client.GetByteArrayAsync(XmlRoot + path, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var stream = new MemoryStream(bytes);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });
        return XElement.Load(reader);
    }
}

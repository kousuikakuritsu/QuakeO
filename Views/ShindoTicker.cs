using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using QuakeO.Configuration;
using QuakeO.Models;
using QuakeO.Services;

namespace QuakeO.Views;

// Area pages hold two stationary rows. Start each page with its own shindo badge.
public sealed class ShindoTicker : Canvas
{
    private NhkTickerSettings _settings = new();
    private const double LineHeight = 44;
    private bool IsCenc => _bulletin?.Info.Source == EarthquakeSource.Cenc;
    private static double BadgeWidth(bool cenc) => cenc ? 188 : 148;
    private double LabelWidth => BadgeWidth(IsCenc);
    private double AreaLeft => LabelWidth + 12;
    private AppSettings _palette = new();
    private readonly List<(byte Band, string Text)> _lines = [];
    private sealed record Bulletin(EarthquakeInformation Info, IReadOnlyDictionary<string, byte> Bands,
        IReadOnlyDictionary<string, string> Names, string Title, string? Notice, bool Detailed);
    private Bulletin? _bulletin;
    private int _page;
    private int _pass;
    private int FirstAreaPage => _bulletin?.Detailed == true ? 2 : 1;
    private int PageCount => FirstAreaPage + (_lines.Count + 1) / 2;
    private string? _shownNotice;
    internal Func<EarthquakeInformation, string?>? CurrentTsunamiNotice { get; set; }
    private long _start;
    private string? _virtualEventId;

    public ShindoTicker()
    {
        Width = 760;
        Height = LineHeight * 2;
        Background = Brushes.Transparent;
    }

    internal bool Active => Children.Count > 0;

    internal void ApplySettings(NhkTickerSettings settings, AppSettings? palette = null)
    {
        var filterChanged = IsCenc ? settings.MinimumIntensity != _settings.MinimumIntensity
            : settings.MinimumBand != _settings.MinimumBand;
        if (palette is not null)
            _palette = palette;
        _settings = settings;
        if (!(IsCenc ? settings.CencEnabled : settings.JmaEnabled))
        {
            Clear();
            return;
        }
        if (filterChanged && _bulletin is { } bulletin)
        {
            // Refilter the complete snapshot without replaying the introduction.
            var page = Math.Min(_page, FirstAreaPage);
            LoadBulletin(bulletin.Info, bulletin.Bands, bulletin.Names, page);
        }
        else if (IsCenc && palette is not null)
        {
            var started = _start;
            ShowPage(_page);
            _start = started;
        }
    }

    internal void Clear()
    {
        _virtualEventId = null;
        Finish();
    }

    private void Finish()
    {
        Children.Clear();
        _lines.Clear();
        _bulletin = null;
        _page = 0;
        _pass = 0;
        _shownNotice = null;
    }

    private string Label(int band, bool cenc = false)
    {
        if (cenc)
            return string.Format(Strings.TickerIntensity, _palette.FormatChinaIntensity(band));
        var value = Shindo.Labels[band];
        if (value.Length == 2)
            value = string.Format(value[1] == '+' ? Strings.TickerStrong : Strings.TickerWeak, value[0]);
        return string.Format(Strings.TickerShindo, value);
    }

    internal void Start(EarthquakeInformation info, IReadOnlyDictionary<string, byte> bands,
        IReadOnlyDictionary<string, string> mapNames)
    {
        if (!_settings.Shows(info))
            return;
        Clear();
        _virtualEventId = info.IsVirtual && info.IsJmaIntensityReport ? info.EventId : null;
        LoadBulletin(info, bands, mapNames, 0);
    }

    private void LoadBulletin(EarthquakeInformation info, IReadOnlyDictionary<string, byte> bands,
        IReadOnlyDictionary<string, string> mapNames, int page)
    {
        _lines.Clear();
        var cenc = info.Source == EarthquakeSource.Cenc;
        var available = Width - BadgeWidth(cenc) - 12;
        var areas = bands.Where(p => cenc ? p.Value >= _settings.MinimumIntensity && p.Value <= 12 : MeetsThreshold(p.Value))
            .Select(p => (Band: p.Value, Code: p.Key, Name: (cenc ? null : JmaObservations.AreaName(bands, p.Key)) ?? mapNames.GetValueOrDefault(p.Key)))
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .DistinctBy(p => (p.Band, p.Name))
            .OrderByDescending(p => p.Band);
        string? place = null;
        var detailed = info.JmaObservationTitle == EarthquakeInformation.DetailTitle;
        foreach (var area in areas)
        {
            var name = area.Name!;
            place ??= detailed ? District(area.Code) ?? name : name;
            if (_lines.Count > 0 && _lines[^1].Band == area.Band)
            {
                var candidate = _lines[^1].Text + "　" + name;
                if (InkText.Fits(candidate, available, cenc))
                {
                    _lines[^1] = (area.Band, candidate);
                    continue;
                }
            }
            _lines.Add((area.Band, name));
        }
        if (place is null)
        {
            Finish();
            return;
        }

        if (cenc)
        {
            var quake = info.CreateIntensityEstimate();
            var headline = string.Format(CultureInfo.InvariantCulture, Strings.CencHeadline,
                info.OriginTimeUtc.ToLocalTime(), info.Location, quake?.Magnitude);
            _bulletin = new Bulletin(info, bands, mapNames,
                info.IsVirtual ? string.Format(Strings.CencSimulation, headline) : headline, null, false);
            ShowPage(Math.Min(page, PageCount - 1));
            return;
        }

        var time = info.OriginTimeUtc.ToJapanTime();
        var title = string.Format(CultureInfo.InvariantCulture, detailed ? Strings.TickerDetailHeadline : Strings.TickerHeadline,
            time.Hour < 12 ? Strings.TickerMorning : Strings.TickerAfternoon, (time.Hour + 11) % 12 + 1,
            time.Minute, place, Label(_lines[0].Band));
        if (info.IsVirtual)
            title = string.Format(Strings.VirtualTicker, title);
        var note = detailed ? TickerTsunami.FromBulletin(info, bands) : JmaObservations.ForecastComment(bands)?.Trim();
        if (!detailed && string.IsNullOrEmpty(note))
            note = info.AdditionalInformation?.Trim();
        _bulletin = new Bulletin(info, bands, mapNames, title, note, detailed);
        ShowPage(Math.Min(page, PageCount - 1));
    }

    // Group the strongest observation area, not the often offshore hypocenter.
    private static string? District(string code) => int.TryParse(code, out var area) ? area switch
    {
        >= 100 and <= 167 => Strings.TickerHokkaido,
        >= 200 and <= 252 => Strings.TickerTohoku,
        >= 354 and <= 358 => Strings.TickerIzu,
        359 => Strings.TickerOgasawara,
        >= 300 and <= 361 => Strings.TickerKanto,
        >= 370 and <= 401 => Strings.TickerHokuriku,
        >= 411 and <= 422 => Strings.TickerKoshin,
        >= 430 and <= 462 => Strings.TickerTokai,
        >= 500 and <= 551 => Strings.TickerKinki,
        >= 560 and <= 592 or >= 700 and <= 704 => Strings.TickerChugoku,
        >= 600 and <= 632 => Strings.TickerShikoku,
        >= 710 and <= 779 => Strings.TickerKyushu,
        >= 800 and <= 807 => Strings.TickerOkinawa,
        _ => null
    } : null;

    private void RefreshHeadline(Bulletin detail)
    {
        var notice = IsCenc
            ? string.Format(CultureInfo.InvariantCulture, Strings.CencParameters,
                detail.Info.CreateIntensityEstimate()?.DepthKm, _palette.FormatChinaIntensity(_lines[0].Band))
            : detail.Detailed ? CurrentTsunamiNotice?.Invoke(detail.Info) ?? detail.Notice : detail.Notice;
        if (Active && notice == _shownNotice)
            return;
        _shownNotice = notice;
        Children.Clear();
        AddLine(detail.Title, 0);
        if (!string.IsNullOrWhiteSpace(notice) && !TickerTsunami.IsUnconfirmed(notice))
            AddLine(notice.ReplaceLineEndings(" "), 1);
        CenterPage();
    }

    private void ShowHypocenter(EarthquakeInformation info)
    {
        var location = info.Location.Trim();
        var title = location.Length == 0 || location == Strings.JapanUnknownEpicenter || location == Strings.UnknownValue
            ? Strings.JapanInvestigating : string.Format(Strings.TickerHypocenter, location);
        AddLine(info.IsVirtual ? string.Format(Strings.VirtualTicker, title) : title, 0);

        var depth = info.Depth.Trim().Normalize(System.Text.NormalizationForm.FormKC);
        if (depth.EndsWith("km", StringComparison.OrdinalIgnoreCase))
            depth = depth[..^2].TrimEnd();
        if (double.TryParse(depth, NumberStyles.Float, CultureInfo.InvariantCulture, out var km))
            depth = !double.IsFinite(km) || km < 0 ? Strings.UnknownValue :
                km == 0 ? Strings.TickerShallow : string.Format(Strings.TickerKilometers, km.ToString("0.###", CultureInfo.InvariantCulture));
        else if (depth.Length == 0 || depth == Strings.PendingValue || depth is "-" or "—")
            depth = Strings.UnknownValue;
        var magnitude = info.Magnitude.Trim().Normalize(System.Text.NormalizationForm.FormKC).TrimStart('M');
        magnitude = double.TryParse(magnitude, NumberStyles.Float, CultureInfo.InvariantCulture, out var m) &&
                    double.IsFinite(m) && m > 0 ? m.ToString("0.0##", CultureInfo.InvariantCulture) : Strings.UnknownValue;
        AddLine(string.Format(Strings.TickerParameters, depth, magnitude), 1);
        CenterPage();
    }

    internal void AppendVirtualAreas(EarthquakeInformation previous, EarthquakeInformation info,
        IReadOnlyDictionary<string, string> mapNames)
    {
        if (!_settings.JmaEnabled || info.EventId != _virtualEventId || info.Observations is not { } bands ||
            previous.Observations is not { } old)
            return;
        if (Active)
        {
            if (bands.Any(p => MeetsThreshold(p.Value) && p.Value > old.GetValueOrDefault(p.Key)))
            {
                // A burst of late observations must not hold the current page indefinitely.
                var started = _start;
                LoadBulletin(info, bands, mapNames, _page);
                _start = started;
            }
            else if (_bulletin is not null)
                _bulletin = _bulletin with { Bands = bands };
        }
        else if (!old.Values.Any(MeetsThreshold) && bands.Values.Any(MeetsThreshold))
            Start(info, bands, mapNames);
    }

    private bool MeetsThreshold(byte band) => band >= _settings.MinimumBand && band <= 9;

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!Active || e.Delta.Y == 0)
            return;
        e.Handled = true;
        ShowPage((_page + PageCount - Math.Sign(e.Delta.Y)) % PageCount);
    }

    private void CenterPage()
    {
        // Align the two rows to a common left edge, then center the whole block.
        var used = Children.Max(child => GetLeft(child) + child.Width);
        var offset = Math.Floor((Width - used) / 2);
        foreach (var child in Children)
            SetLeft(child, GetLeft(child) + offset);
    }

    private void AddLine(string text, int row, double left = 0)
    {
        var content = new InkText(text, Width - left, IsCenc);
        SetLeft(content, left);
        SetTop(content, row * LineHeight);
        Children.Add(content);
    }

    internal void Advance()
    {
        if (!Active)
            return;
        if (Stopwatch.GetElapsedTime(_start).TotalSeconds < _settings.PageSeconds)
        {
            if (_page == 0 && _bulletin is { Detailed: true } headline)
                RefreshHeadline(headline);
            return;
        }
        if (_page + 1 < PageCount)
            ShowPage(_page + 1);
        else if (++_pass < _settings.PlayCount)
            ShowPage(0);
        else
            Finish();
    }

    private void ShowPage(int page)
    {
        if (_bulletin is not { } bulletin)
            return;
        _page = page;
        _start = Stopwatch.GetTimestamp();
        Children.Clear();
        if (page == 0)
        {
            RefreshHeadline(bulletin);
            return;
        }
        if (page < FirstAreaPage)
        {
            ShowHypocenter(bulletin.Info);
            return;
        }

        var start = (page - FirstAreaPage) * 2;
        byte previousBand = 0;
        for (var row = 0; row < 2 && start + row < _lines.Count; row++)
        {
            var area = _lines[start + row];
            if (area.Band != previousBand)
            {
                var badge = new Border
                {
                    Width = LabelWidth,
                    Height = LineHeight,
                    Background = IsCenc ? new SolidColorBrush(_palette.GetChinaIntensityColor(area.Band)) : Brushes.Green,
                    BorderBrush = Brushes.Black,
                    BorderThickness = new Thickness(1),
                    Child = new InkText(Label(area.Band, IsCenc), LabelWidth - 2, IsCenc)
                    {
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
                    }
                };
                SetLeft(badge, 0);
                SetTop(badge, row * LineHeight);
                Children.Add(badge);
            }
            previousBand = area.Band;
            AddLine(area.Text, row, AreaLeft);
        }
        CenterPage();
    }

    // Outline the ink itself, so text stays readable on both land and water.
    private sealed class InkText : Control
    {
        private static readonly Typeface Japanese = new(new FontFamily("avares://QuakeO/Fonts#Noto Sans JP"),
            weight: FontWeight.Bold);
        private static readonly Typeface Chinese = new(new FontFamily("avares://QuakeO/Fonts#Noto Sans SC"),
            weight: FontWeight.Bold);
        private static readonly Pen Outline = new(Brushes.Black, 8, lineJoin: PenLineJoin.Round);
        private readonly Geometry _ink;

        private const double Padding = 12;
        private static FormattedText Format(string text, bool chinese) =>
            new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, chinese ? Chinese : Japanese, 32, Brushes.White);

        internal static bool Fits(string text, double width, bool chinese) => Format(text, chinese).Width + Padding <= width;

        internal InkText(string text, double maxWidth, bool chinese)
        {
            AutomationProperties.SetName(this, text);
            _ink = Format(text, chinese).BuildGeometry(default) ?? new RectangleGeometry();
            Width = Math.Min(maxWidth, Math.Ceiling(_ink.Bounds.Width) + Padding);
            Height = LineHeight;
        }

        public override void Render(DrawingContext context)
        {
            var ink = _ink.Bounds;
            // An unusually long single name or headline still fits without splitting or clipping.
            var scale = Math.Min(1, Bounds.Width / (ink.Width + Padding));
            using var offset = context.PushTransform(Matrix.CreateScale(scale, 1) * Matrix.CreateTranslation(
                Bounds.Width / 2 - ink.Center.X * scale, Bounds.Height / 2 - ink.Center.Y));
            context.DrawGeometry(null, Outline, _ink);
            context.DrawGeometry(Brushes.White, null, _ink);
        }
    }
}

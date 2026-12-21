using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using QuakeO.Configuration;
using QuakeO.Maps;
using QuakeO.Models;

namespace QuakeO.Views;

public partial class EarthquakeCard : UserControl
{
    private static readonly FontFamily Japanese = new("Noto Sans JP, Noto Sans CJK JP, Yu Gothic, Meiryo");
    private static readonly FontFamily Chinese = new("Noto Sans SC, Noto Sans CJK SC, Microsoft YaHei, WenQuanYi Micro Hei");
    private static readonly IBrush Ink = new SolidColorBrush(Color.Parse("#333333"));
    private static readonly IBrush InformationBlue = new SolidColorBrush(Color.Parse("#12528A"));
    private static readonly Color Unknown = Color.Parse("#526579");

    public EarthquakeCard() => InitializeComponent();

    // History rows use the same peak glyphs, palette and location fitting at half scale.
    internal static EarthquakeCard CreateHistoryCard()
    {
        var card = new EarthquakeCard { Width = 792, Height = 210 };
        card.Frame.Padding = new Thickness(4);
        card.Frame.CornerRadius = new CornerRadius(20);
        card.ContentFrame.CornerRadius = new CornerRadius(16);
        card.Header.IsVisible = false;
        card.CardLayout.RowDefinitions = new RowDefinitions("0,0,*");
        card.DetailLayout.RowDefinitions = new RowDefinitions("*,48,0");
        card.DetailLayout.ColumnDefinitions = new ColumnDefinitions("*,172");
        card.DetailLayout.ColumnSpacing = 6;
        card.DetailLayout.RowSpacing = 0;
        card.Location.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
        card.Origin.FontSize = 40;
        Grid.SetRow(card.SourceDetails, 0);
        Grid.SetColumn(card.SourceDetails, 1);
        card.SourceDetails.ColumnDefinitions = new ColumnDefinitions("*");
        card.SourceDetails.RowDefinitions = new RowDefinitions("*,46");
        Grid.SetColumn(card.DepthBox, 0);
        Grid.SetRow(card.DepthBox, 1);
        card.MagnitudeBox.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        card.MagnitudeBox.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom;
        card.Magnitude.FontSize = 76;
        card.Depth.FontSize = 40;
        return card;
    }

    internal void ShowHistory(AppSettings settings, EarthquakeInformation info)
    {
        ShowInformation(settings, info);
        Note.IsVisible = false;
        FlashNote.IsVisible = false;
        if (info.IsJmaFlash)
        {
            Location.SetLocation("震度速報", FontFamily);
            SourceDetails.IsVisible = true;
            Magnitude.Text = "";
            Depth.Text = "調査中";
        }
    }

    internal void ShowAlert(AppSettings settings, Earthquake quake, (IntensityRegionScale Scale, int Band)? simulation)
    {
        var jp = quake.Source == EarthquakeSource.Jma;
        var headline = jp
            ? quake.IsWarning ? "緊急地震速報（警報）" : "緊急地震速報（予報）"
            : quake.IsWarning ? "地震预警（警报）" : "地震预警（预报）";
        var report = quake.IsFinal
            ? jp ? "最終報" : "最终报"
            : quake.Serial is int serial ? $"第 {serial} {(jp ? "報" : "报")}" : "";
        SetHeader(settings, quake.Source, headline, report, quake.IsWarning ? Brushes.Red : Brushes.Yellow,
            quake.IsWarning ? Brushes.White : Ink);

        if (quake.Source == EarthquakeSource.Simulation)
        {
            var china = simulation?.Scale == IntensityRegionScale.ChinaMacroseismic;
            // A zero China band means below the configured display threshold.
            var band = china && simulation?.Band == 0 ? null : simulation?.Band;
            SetPeak(settings, !china, band, null, china ? "本地预估最大烈度" : "本地预估最大震度");
        }
        else if (jp || quake.IntensityScale == IntensityScale.Shindo)
        {
            SetPeak(settings, true, Shindo.GetBand(quake.EstimatedMaximumIntensity), null,
                jp ? "予想最大震度" : "预计最大震度");
        }
        else
        {
            SetChinaPeak(settings, quake.EstimatedMaximumIntensity?.ToString("0.#", CultureInfo.InvariantCulture),
                "预计最大烈度");
        }

        var depth = quake.DepthKnown ? FormattableString.Invariant($"{quake.DepthKm:0.###}km") : jp ? "不明" : "待定";
        SetDetails(jp, quake.Title, quake.OriginTimeUtc, FormattableString.Invariant($"M{quake.Magnitude:F1}"),
            depth, null, quake.Latitude, quake.Longitude);
    }

    internal void ShowInformation(AppSettings settings, EarthquakeInformation info,
        string? flashAreas = null, int? flashPeak = null)
    {
        var jp = info.Source == EarthquakeSource.Jma;
        SetHeader(settings, info.Source, jp ? info.Title : "地震信息",
            jp ? "" : info.AdditionalInformation ?? "", InformationBlue, Brushes.White);
        if (jp)
            SetPeak(settings, true, flashPeak ?? Shindo.GetBand(Shindo.Parse(info.MaximumIntensity)), null, "最大震度");
        else
            SetChinaPeak(settings, info.MaximumIntensity, "最大烈度");

        if (info.IsJmaFlash)
        {
            FlashNote.IsVisible = true;
            SourceDetails.IsVisible = false;
            Location.SetLocation(flashAreas ?? "震度３以上を観測", FontFamily);
            Note.Text = "最大震度を観測した地域";
            Note.IsVisible = flashAreas is not null;
            Origin.Text = "検知 " + info.OriginTimeUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture);
            ToolTip.SetTip(this, flashAreas);
            return;
        }

        var depth = info.Depth.Replace(" km", "km", StringComparison.OrdinalIgnoreCase);
        SetDetails(jp, info.Location, info.OriginTimeUtc, info.Magnitude == "不明" ? "M—" : $"M{info.Magnitude}",
            jp && depth == "待定" ? "不明" : depth, jp ? info.AdditionalInformation : null,
            info.Latitude, info.Longitude);
    }

    private void SetHeader(AppSettings settings, EarthquakeSource source, string heading, string report,
        IBrush background, IBrush foreground)
    {
        FontFamily = source == EarthquakeSource.Jma ? Japanese : Chinese;
        Header.Background = background;
        Headline.Foreground = ReportNumber.Foreground = SourceName.Foreground = SourceBadge.BorderBrush = foreground;
        Headline.Text = heading;
        ReportNumber.Text = report;
        SourceName.Text = source switch
        {
            EarthquakeSource.Jma => settings.ShowJmaSource ? "JMA" : "",
            EarthquakeSource.Cenc => settings.ShowCencSource ? "CENC" : "",
            EarthquakeSource.Simulation => "模拟",
            _ => "Unknown"
        };
        SourceBadge.IsVisible = !string.IsNullOrEmpty(SourceName.Text);
    }

    private void SetChinaPeak(AppSettings settings, string? value, string label)
    {
        var (band, display) = AppSettings.ParseChinaIntensity(value);
        SetPeak(settings, false, band, display, label);
    }

    private void SetPeak(AppSettings settings, bool shindo, int? band, string? raw, string label)
    {
        var color = band is > 0
            ? shindo ? settings.GetIntensityColor(band.Value) : settings.GetChinaIntensityColor(band.Value)
            : Unknown;
        PeakPanel.Background = new SolidColorBrush(color);
        // The reference panel uses 30% of the intensity color over white.
        static byte Tint(byte channel) => (byte)((channel * 3 + 255 * 7) / 10);
        DetailsPanel.Background = new SolidColorBrush(Color.FromRgb(Tint(color.R), Tint(color.G), Tint(color.B)));
        var ink = color.R * 299 + color.G * 587 + color.B * 114 > 198000 ? Ink : Brushes.White;
        PeakNumber.Fill = PeakLabel.Foreground = MinusStroke.Background = PlusStroke.Background = ink;
        PeakLabel.Text = label;
        Modifier.IsVisible = shindo && band is 5 or 6 or 7 or 8;
        PlusStroke.IsVisible = band is 6 or 8;
        var number = band switch
        {
            null => "—",
            5 or 6 when shindo => "5",
            7 or 8 when shindo => "6",
            9 when shindo => "7",
            _ => raw ?? band.Value.ToString(CultureInfo.InvariantCulture)
        };

        // Fit ink bounds rather than line height, which varies between CJK font families.
        var glyphs = new FormattedText(number, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily), 200, ink).BuildGeometry(default) ?? new RectangleGeometry(new Rect(0, 0, 120, 12));
        var fit = Math.Min(1, 154 / glyphs.Bounds.Height);
        PeakNumber.Width = glyphs.Bounds.Width * fit;
        PeakNumber.Height = glyphs.Bounds.Height * fit;
        PeakNumber.Data = glyphs;
        PeakNumber.Margin = IntensityGlyph.Margin(PeakNumber.Height, Modifier.IsVisible, number.Length == 2);
        PeakNumber.RenderTransform = number == "1"
            ? IntensityGlyph.CenterStem(glyphs, PeakNumber.Width)
            : null;
        var suffix = Modifier.IsVisible ? PlusStroke.IsVisible ? "+" : "−" : "";
        AutomationProperties.SetName(PeakPanel, $"{label} {number}{suffix}");
    }

    private void SetDetails(bool jp, string location, DateTimeOffset origin, string magnitude, string depth,
        string? note, double latitude, double longitude)
    {
        Location.SetLocation(location, FontFamily);
        FlashNote.IsVisible = false;
        SourceDetails.IsVisible = true;
        Note.Text = note;
        Note.IsVisible = !string.IsNullOrWhiteSpace(note);
        Origin.Text = origin.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
        Magnitude.Text = magnitude;
        Depth.Text = $"{(jp ? "深さ" : "深度")} {depth}";
        var details = $"{location}   {latitude:F3}°, {longitude:F3}°";
        ToolTip.SetTip(this, Note.IsVisible ? $"{details}\n{note}" : details);
    }
}

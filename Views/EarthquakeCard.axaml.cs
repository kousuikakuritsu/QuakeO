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
    private static readonly FontFamily Japanese = new("avares://QuakeO/Fonts#Noto Sans JP");
    private static readonly FontFamily Chinese = new("avares://QuakeO/Fonts#Noto Sans SC");
    private static readonly IBrush Ink = new SolidColorBrush(Color.Parse("#333333"));
    private static readonly IBrush InformationBlue = new SolidColorBrush(Color.Parse("#12528A"));
    private static readonly Color Unknown = Color.Parse("#526579");
    private Viewbox? _historyBadge;

    public EarthquakeCard() => InitializeComponent();

    // The history view scales this shared layout for both regular and enlarged rows.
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
        // Keep the depth block right-aligned and center both rows on its actual width.
        var depthBlock = new Grid
        {
            RowDefinitions = new RowDefinitions("46,48"),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right
        };
        card.SourceDetails.Children.Remove(card.DepthBox);
        Grid.SetColumn(card.DepthBox, 0);
        card.DepthBox.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        depthBlock.Children.Add(card.DepthBox);
        card.HeaderLayout.Children.Remove(card.SourceBadge);
        card._historyBadge = new Viewbox
        {
            Child = card.SourceBadge,
            Margin = new Thickness(0, 2, 0, 4)
        };
        Grid.SetRow(card._historyBadge, 1);
        depthBlock.Children.Add(card._historyBadge);
        Grid.SetRow(depthBlock, 1);
        card.SourceDetails.Children.Add(depthBlock);
        Grid.SetRow(card.SourceDetails, 0);
        Grid.SetColumn(card.SourceDetails, 1);
        Grid.SetRowSpan(card.SourceDetails, 2);
        card.SourceDetails.ColumnDefinitions = new ColumnDefinitions("*");
        card.SourceDetails.RowDefinitions = new RowDefinitions("*,Auto");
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
            Location.SetLocation(Strings.JapanFlash, FontFamily);
            SourceDetails.IsVisible = true;
            Magnitude.Text = "";
            Depth.Text = Strings.JapanPending;
        }
    }

    internal void ShowAlert(AppSettings settings, Earthquake quake, (IntensityRegionScale Scale, int Band)? simulation)
    {
        var jp = quake.Source == EarthquakeSource.Jma;
        var headline = quake.Source switch
        {
            EarthquakeSource.Cwa => Strings.CwaAlertTitle,
            EarthquakeSource.Jma => quake.IsWarning ? Strings.JapanWarning : Strings.JapanAdvisory,
            EarthquakeSource.Cenc or EarthquakeSource.Sichuan or EarthquakeSource.Chongqing or
                EarthquakeSource.Fujian => Strings.CencAlertTitle,
            _ => quake.IsWarning ? Strings.Warning : Strings.Advisory
        };
        var report = quake.IsFinal
            ? jp ? Strings.JapanFinal : Strings.FinalReport
            : quake.Serial is int serial ? string.Format(jp ? Strings.JapanSerial : Strings.SerialReport, serial) : "";
        SetHeader(settings, quake.Source, headline, report, quake.IsWarning ? Brushes.Red : Brushes.Yellow,
            quake.IsWarning ? Brushes.White : Ink);

        if (quake.Source == EarthquakeSource.Simulation)
        {
            var china = simulation?.Scale == IntensityRegionScale.ChinaMacroseismic;
            // A zero China band means below the configured display threshold.
            var band = china && simulation?.Band == 0 ? null : simulation?.Band;
            SetPeak(settings, !china, band, null, china ? Strings.LocalPeakIntensity : Strings.LocalPeakShindo);
        }
        else if (jp || quake.IntensityScale == IntensityScale.Shindo)
        {
            SetPeak(settings, true, Shindo.GetBand(quake.EstimatedMaximumIntensity), null,
                jp ? Strings.JapanExpectedShindo : Strings.ExpectedShindo);
        }
        else
        {
            SetChinaPeak(settings, quake.EstimatedMaximumIntensity?.ToString("0.#", CultureInfo.InvariantCulture),
                Strings.ExpectedIntensity);
        }

        var depth = quake.DepthKnown ? FormattableString.Invariant($"{quake.DepthKm:0.###}km") : jp ? Strings.UnknownValue : Strings.PendingValue;
        SetDetails(jp, quake.Title, quake.OriginTimeUtc, string.Format(CultureInfo.InvariantCulture, Strings.MagnitudeFormat, quake.Magnitude.ToString("F1", CultureInfo.InvariantCulture)),
            depth, null, quake.Latitude, quake.Longitude);
    }

    internal void ShowInformation(AppSettings settings, EarthquakeInformation info,
        string? flashAreas = null, int? flashPeak = null)
    {
        var jp = info.Source == EarthquakeSource.Jma;
        SetHeader(settings, info.Source, info.UsesShindo ? info.Title : Strings.EventInfo,
            jp ? "" : info.AdditionalInformation ?? "", InformationBlue, Brushes.White);
        if (info.UsesShindo)
            SetPeak(settings, true, flashPeak ?? Shindo.GetBand(Shindo.Parse(info.MaximumIntensity)), null,
                jp ? Strings.JapanPeakShindo : Strings.MaxShindo);
        else
            SetChinaPeak(settings, info.MaximumIntensity, Strings.MaxIntensity);

        if (info.IsJmaFlash)
        {
            FlashNote.IsVisible = true;
            SourceDetails.IsVisible = false;
            Location.SetLocation(flashAreas ?? Strings.JapanFlashObserved, FontFamily);
            Note.Text = Strings.JapanFlashRegions;
            Note.IsVisible = flashAreas is not null;
            Origin.Text = string.Format(CultureInfo.InvariantCulture, Strings.JapanDetected, info.OriginTimeUtc.ToLocalTime());
            ToolTip.SetTip(this, flashAreas);
            return;
        }

        var depth = info.Depth.Replace(" km", "km", StringComparison.OrdinalIgnoreCase);
        SetDetails(jp, info.Location, info.OriginTimeUtc, string.Format(Strings.MagnitudeFormat, info.Magnitude == Strings.UnknownValue ? "—" : info.Magnitude),
            jp && depth == Strings.PendingValue ? Strings.UnknownValue : depth, jp ? info.AdditionalInformation : null,
            info.Latitude, info.Longitude);
    }

    private void SetHeader(AppSettings settings, EarthquakeSource source, string heading, string report,
        IBrush background, IBrush foreground)
    {
        FontFamily = source == EarthquakeSource.Jma ? Japanese : Chinese;
        Header.Background = background;
        Headline.Foreground = ReportNumber.Foreground = foreground;
        SourceName.Foreground = SourceBadge.BorderBrush = _historyBadge is null ? foreground : Ink;
        Headline.Text = heading;
        ReportNumber.Text = report;
        SourceName.Text = source switch
        {
            EarthquakeSource.Jma when settings.Fictional => Strings.FictionalJma,
            EarthquakeSource.Cenc when settings.Fictional => Strings.FictionalCenc,
            EarthquakeSource.Cwa when settings.Fictional => Strings.FictionalCwa,
            EarthquakeSource.Jma when !settings.ShowJmaSource => "",
            EarthquakeSource.Cwa when !settings.ShowCwaSource => "",
            EarthquakeSource.Cenc or EarthquakeSource.Sichuan or EarthquakeSource.Chongqing or
                EarthquakeSource.Fujian when !settings.ShowCencSource => "",
            _ => source.Label()
        };
        SourceBadge.IsVisible = !string.IsNullOrEmpty(SourceName.Text) && (_historyBadge is null || settings.HistoryShowSource);
        if (_historyBadge is { } badge)
            badge.HorizontalAlignment = settings.HistoryCenterSource
                ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Right;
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
            _ when !shindo => settings.FormatChinaIntensity(band.Value, raw),
            5 or 6 when shindo => "5",
            7 or 8 when shindo => "6",
            9 when shindo => "7",
            _ => band.Value.ToString(CultureInfo.InvariantCulture)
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
        Origin.Text = origin.ToLocalTime().ToString(Strings.OriginTimeFormat, CultureInfo.InvariantCulture);
        Magnitude.Text = magnitude;
        Depth.Text = string.Format(jp ? Strings.JapanDepth : Strings.DepthLabel, depth);
        var details = $"{location}   {latitude:F3}°, {longitude:F3}°";
        ToolTip.SetTip(this, Note.IsVisible ? $"{details}\n{note}" : details);
    }
}

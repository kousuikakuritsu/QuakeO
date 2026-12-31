using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using QuakeO.Configuration;
using QuakeO.Maps;

namespace QuakeO.Views;

public partial class LocalAlertCard : UserControl
{
    private readonly Border _fill;
    private readonly TextBlock _countdown;
    private readonly Border _badge;
    private readonly Avalonia.Controls.Shapes.Path _number;
    private readonly Grid _modifier;
    private readonly Border _minus;
    private readonly Border _plus;
    private readonly TextBlock _caption;
    private readonly ScaleTransform _remaining = new();
    private LocalForecast? _shown;
    private int _seconds = -1;

    public LocalAlertCard()
    {
        AvaloniaXamlLoader.Load(this);
        _fill = this.GetControl<Border>("Remaining");
        _countdown = this.GetControl<TextBlock>("Countdown");
        _badge = this.GetControl<Border>("Badge");
        _number = this.GetControl<Avalonia.Controls.Shapes.Path>("Number");
        _modifier = this.GetControl<Grid>("Modifier");
        _minus = this.GetControl<Border>("Minus");
        _plus = this.GetControl<Border>("Plus");
        _caption = this.GetControl<TextBlock>("Caption");
        _fill.RenderTransform = _remaining;
    }

    internal void RefreshColors(AppSettings settings)
    {
        if (_shown is not { } local)
            return;
        SetBadge(settings, local);
        _fill.Background = new SolidColorBrush(local.Strong ? settings.SWaveWarning : settings.SWave);
    }

    internal void Update(AppSettings settings, LocalForecast? forecast, DateTimeOffset now)
    {
        if (forecast is not { } local)
        {
            if (!_shown.HasValue)
                return;
            IsVisible = false;
            _shown = null;
            return;
        }

        if (_shown != local)
        {
            _shown = local;
            RefreshColors(settings);
            IsVisible = true;
        }

        var seconds = local.SecondsLeft(now);
        if (_seconds != seconds)
        {
            _countdown.Text = seconds > 0 ? string.Format(Strings.Seconds, seconds) : Strings.Arrived;
            _seconds = seconds;
        }
        _remaining.ScaleX = local.TravelSeconds > 0
            ? Math.Clamp((local.Arrival - now).TotalSeconds / local.TravelSeconds, 0, 1) : 0;
    }

    private void SetBadge(AppSettings settings, LocalForecast local)
    {
        var band = local.Band;
        var shindo = local.Scale != IntensityRegionScale.ChinaMacroseismic;
        var color = shindo ? settings.GetIntensityColor(band) : settings.GetChinaIntensityColor(band);
        _badge.Background = new SolidColorBrush(color);
        var ink = color.R * 299 + color.G * 587 + color.B * 114 > 185000 ? Brushes.Black : Brushes.White;
        _number.Fill = _minus.Background = _plus.Background = _caption.Foreground = ink;
        _caption.Text = (local.Simulation ? Strings.SimulationPrefix : "") + (shindo ? Strings.LocalShindo : Strings.LocalIntensity);
        _modifier.IsVisible = shindo && band is >= 5 and <= 8;
        _plus.IsVisible = band is 6 or 8;
        var digit = shindo ? band switch { 5 or 6 => 5, 7 or 8 => 6, 9 => 7, _ => band } : band;
        var text = shindo ? digit.ToString(CultureInfo.InvariantCulture) : settings.FormatChinaIntensity(band);
        var glyph = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily), 160, ink).BuildGeometry(default);
        _number.Data = glyph;
        _number.Width = glyph is null ? 80 : 104 * glyph.Bounds.Width / glyph.Bounds.Height;
        _number.Margin = IntensityGlyph.Margin(_number.Height, _modifier.IsVisible, text.Length == 2);
        _number.RenderTransform = text == "1" && glyph is not null ? IntensityGlyph.CenterStem(glyph, _number.Width) : null;
        var suffix = _modifier.IsVisible ? _plus.IsVisible ? "+" : "−" : "";
        AutomationProperties.SetName(_badge, $"{_caption.Text} {text}{suffix}");
    }
}

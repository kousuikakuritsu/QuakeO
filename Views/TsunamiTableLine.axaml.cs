using Avalonia.Controls;
using Avalonia.Media;
using QuakeO.Models;

namespace QuakeO.Views;

public partial class TsunamiTableLine : UserControl
{
    internal const int RowHeight = 34;
    private static readonly IBrush Dark = Brush.Parse("#191C23");
    private static readonly IBrush Pale = Brush.Parse("#E8EBF2");
    private static readonly IBrush Yellow = Brush.Parse("#F2EE7B");
    private static readonly IBrush Major = Brush.Parse("#B200CA");
    private static readonly IBrush Warning = Brush.Parse("#D3051B");
    private static readonly IBrush Advisory = Brush.Parse("#DDC00C");
    private static readonly IBrush Forecast = Brush.Parse("#1557AA");

    public TsunamiTableLine()
    {
        InitializeComponent();
        Height = RowHeight;
    }

    internal void SetArrival(string text)
    {
        // Keep the source values stable for sorting and arrival-time updates.
        text = text switch
        {
            TsunamiArea.Imminent => Strings.FirstImminent,
            TsunamiArea.Possible => Strings.FirstPossible,
            TsunamiArea.Confirmed => Strings.FirstConfirmed,
            _ => text
        };
        if (Arrival.Text != text)
            Arrival.Text = text;
    }

    internal void SetRow(TsunamiRow row, DateTimeOffset now)
    {
        Line.IsVisible = row.Level.HasValue;
        ObservationHeader.IsVisible = !row.Level.HasValue && row.IsHeader;
        ObservationBody.IsVisible = row.Observation is not null;
        if (row.Observation is not null)
        {
            Station.Text = row.Name;
            DayPeriod.Text = row.DayPeriod;
            FirstTime.Text = row.First;
            var unit = row.Maximum.IndexOf("cm", StringComparison.Ordinal);
            WaveValue.Text = unit > 0 ? row.Maximum[..unit] : row.Maximum;
            WaveUnit.Text = unit > 0 ? Strings.Centimeters + row.Maximum[(unit + 2)..] : "";
            return;
        }
        if (!row.Level.HasValue)
        {
            ObservationTitle.Text = row.Name;
            return;
        }
        var accent = row.Level switch
        {
            TsunamiLevel.MajorWarning => Major,
            TsunamiLevel.Warning => Warning,
            TsunamiLevel.Advisory => Advisory,
            _ => Forecast
        };
        var ink = row.IsHeader && row.Level == TsunamiLevel.Advisory ? Brushes.Black : Brushes.White;
        Line.Background = row.IsHeader ? accent : Dark;
        Area.Text = row.Name;
        Area.Foreground = ink;
        SetArrival(row.FirstAt(now));
        Arrival.Foreground = row.IsHeader ? ink : Yellow;
        HeightCell.Background = row.IsHeader ? null : Pale;
        Maximum.Text = row.Maximum;
        Maximum.Foreground = row.IsHeader ? ink : row.Level >= TsunamiLevel.Warning ? accent : Brushes.Black;
        Divider.Background = row.IsHeader ? ink : Brushes.DarkGray;
        HeaderDivider.Background = row.IsHeader ? ink : null;
        Rule.IsVisible = !row.IsHeader;
    }
}

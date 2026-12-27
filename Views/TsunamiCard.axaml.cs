using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using QuakeO.Configuration;
using QuakeO.Models;

namespace QuakeO.Views;

public partial class TsunamiCard : UserControl
{
    internal Control VisibleTable => Table;
    internal event Action? ReservationChanged;
    private int _largestPage;
    internal double ReservedHeight
    {
        get
        {
            if (!Table.IsVisible)
                return 0;
            var height = (JapanClock.IsVisible ? JapanClock.Height : 0) +
                         _largestPage * TsunamiTableLine.RowHeight + (Footer.IsVisible ? Footer.Height : 0);
            // Match Table's uniform DownOnly Viewbox, even on a short last page.
            return Math.Min(Bounds.Height, height * Math.Min(1, Bounds.Width / TableBody.Width));
        }
    }
    private readonly DispatcherTimer _timer = new();
    private TsunamiReport? _report;
    private bool _simulated;
    private TsunamiArea[] _areas = [];
    private List<List<TsunamiRow>> _pages = [];
    private int _maxRows;
    private int _capacity;
    private int _page;
    private DateTimeOffset _now;
    private long _clockSecond = long.MinValue;

    public TsunamiCard()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => ShowPage((_page + 1) % _pages.Count);
        Table.PointerWheelChanged += (_, e) =>
        {
            if (_pages.Count < 2 || e.Delta.Y == 0)
                return;

            e.Handled = true;
            _timer.Stop();
            ShowPage((_page + _pages.Count - Math.Sign(e.Delta.Y)) % _pages.Count);
            _timer.Start();
        };
        SizeChanged += (_, _) =>
        {
            if (_report is not null && _capacity != Capacity())
                Repaginate();
            ReservationChanged?.Invoke();
        };
    }

    internal void Clear()
    {
        _timer.Stop();
        _report = null;
        _areas = [];
        _pages.Clear();
        _largestPage = 0;
        Lines.Children.Clear();
        PageNumber.Text = "";
        PageNumber.IsVisible = false;
        Footer.IsVisible = false;
        JapanClock.IsVisible = false;
        Table.IsVisible = false;
        ReservationChanged?.Invoke();
    }

    private void UpdateClock(DateTimeOffset now)
    {
        // Use the same live or replay instant as the arrival countdowns, including rewinds.
        var second = now.ToUnixTimeSeconds();
        if (second == _clockSecond)
            return;
        _clockSecond = second;
        JapanTimeText.Text = now.ToJapanTime().ToString(Strings.JapanClockFormat, CultureInfo.InvariantCulture);
    }

    internal void Advance(DateTimeOffset now)
    {
        _now = now;
        if (_pages.Count == 0)
            return;

        UpdateClock(now);
        // Keep the current page and rotation interval, including on replay clock jumps.
        var rows = _pages[_page];
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].ExpectedAt.HasValue)
                ((TsunamiTableLine)Lines.Children[i]).SetArrival(rows[i].FirstAt(now));
    }

    internal void Update(AppSettings settings, TsunamiReport report, TsunamiStatus status,
        TsunamiArea[] areas, int missing, bool simulated, DateTimeOffset now)
    {
        if (areas.Length == 0)
        {
            Clear();
            var message = status switch
            {
                TsunamiStatus.Cancelled => Strings.TsunamiCancelled,
                TsunamiStatus.Cleared => Strings.TsunamiCleared,
                TsunamiStatus.Expired when settings.Debug => Strings.TsunamiExpired,
                TsunamiStatus.Unknown => Strings.TsunamiUnknown,
                _ => null
            };
            if (message is null)
                return;
            Status.Text = (report.IsReplay ? Strings.ReplayBadge : "") + string.Format(Strings.TsunamiPrefix, message);
            Status.Foreground = Brushes.White;
            Footer.IsVisible = true;
            Table.IsVisible = true;
            ReservationChanged?.Invoke();
            return;
        }

        JapanClock.IsVisible = true;
        UpdateClock(now);
        SourceLabel.Text = report.IsVirtual ? Strings.FictionalJma :
            simulated ? Strings.SimulationTag : report.IsReplay ? Strings.ReplayBadge : "";
        Footer.IsVisible = missing > 0;
        Status.Text = missing > 0 ? string.Format(Strings.MissingSegments, missing) : "";
        Status.Foreground = Brushes.Gold;
        var priority = _report is not null && ((!simulated && !_simulated) || (report.IsVirtual && _report.IsVirtual))
            ? TsunamiTable.PriorityObservation(_areas, areas, _report.Observations, report.Observations)
            : null;
        _simulated = simulated;
        _report = report;
        _now = now;
        _areas = areas;
        _maxRows = settings.TsunamiMaxRows;
        _timer.Interval = TimeSpan.FromSeconds(settings.TsunamiPageSeconds);
        Repaginate(priority);
        Table.IsVisible = true;
        ReservationChanged?.Invoke();
    }

    private int Capacity() => Math.Clamp(
        (int)((Bounds.Height - JapanClock.Height - (Footer.IsVisible ? Footer.Height : 0)) / TsunamiTableLine.RowHeight),
        2, _maxRows);

    private void Repaginate(TsunamiObservation? priority = null)
    {
        _timer.Stop();
        _capacity = Capacity();
        _pages = TsunamiTable.Paginate(_report!, _areas, _capacity);
        _largestPage = _pages.Max(page => page.Count);
        var start = priority is null ? 0 :
            _pages.FindIndex(page => page.Any(row => ReferenceEquals(row.Observation, priority)));
        ShowPage(Math.Max(0, start));
        if (_pages.Count > 1)
            _timer.Start();
    }

    private void ShowPage(int index)
    {
        _page = index;
        var page = _pages[index];
        // Reuse the visible row controls. A page turn never changes the map overlay.
        while (Lines.Children.Count < page.Count)
            Lines.Children.Add(new TsunamiTableLine());
        for (var i = 0; i < Lines.Children.Count; i++)
        {
            var line = (TsunamiTableLine)Lines.Children[i];
            line.IsVisible = i < page.Count;
            if (line.IsVisible)
                line.SetRow(page[i], _now);
        }
        PageNumber.Text = _pages.Count > 1 ? string.Format(Strings.PageCount, index + 1, _pages.Count) : "";
        PageNumber.IsVisible = _pages.Count > 1;
    }
}

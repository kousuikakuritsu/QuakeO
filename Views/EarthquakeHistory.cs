using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using QuakeO.Configuration;
using QuakeO.Models;

namespace QuakeO.Views;

public sealed class EarthquakeHistory : Canvas
{
    private const double CardWidth = 396;
    private const double RowHeight = 106;
    private double LatestScale => _settings?.HistoryLatestScale ?? AppSettings.DefaultHistoryLatestScale;
    private double HistoryWidth => CardWidth * Math.Max(1, LatestScale);
    private readonly List<EarthquakeInformation> _entries = [];
    private readonly Dictionary<string, EarthquakeInformation> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<EarthquakeSource, EarthquakeInformation[]> _previews = [];
    private readonly HashSet<EarthquakeSource> _liveSources = [];
    private readonly TranslateTransform _slide = new() { X = CardWidth * AppSettings.DefaultHistoryLatestScale };
    private readonly Cursor _hand = new(StandardCursorType.Hand);
    private readonly DoubleTransition _motion = new()
    {
        Property = TranslateTransform.XProperty,
        Easing = new CubicEaseInOut()
    };
    // Scroll in fractional rows so one wheel notch always crosses one record.
    private double _position;
    private bool _alertActive;
    private bool _shown;
    private AppSettings? _settings;

    internal IReadOnlyList<EarthquakeInformation> Entries => _entries;
    internal EarthquakeInformation? Find(string eventId) => _byId.GetValueOrDefault(eventId);
    internal event Action<EarthquakeInformation>? Selected;
    internal double ScrollOffset => RowTop(_position);
    // Avalonia may round the canvas width up to a device pixel. Keep normal rows at their native size.
    private double Fit => Math.Min(1, Bounds.Width / HistoryWidth);
    private double Step => RowHeight * Fit;

    private double RowTop(double position) =>
        (position < 1 ? position * LatestScale : position + (LatestScale - 1)) * Step;

    private double PositionAt(double y)
    {
        var rows = y / Step;
        return rows < LatestScale ? rows / LatestScale : rows - (LatestScale - 1);
    }

    public EarthquakeHistory()
    {
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        Background = Brushes.Transparent;
        IsHitTestVisible = false;
        ClipToBounds = true;
        RenderTransform = _slide;
        SizeChanged += (_, e) =>
        {
            if (!_shown && Bounds.Width > 0 && e.PreviousSize.Width != e.NewSize.Width)
            {
                _slide.Transitions = null;
                _slide.X = Bounds.Width;
            }
            RefreshRows();
        };
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        base.MeasureOverride(availableSize);
        return new Size(Math.Min(availableSize.Width, HistoryWidth), 0);
    }

    internal void SetAlertActive(bool active, AppSettings settings)
    {
        if (_alertActive == active)
            return;
        _alertActive = active;
        UpdateVisibility(settings);
    }

    private void UpdateVisibility(AppSettings settings)
    {
        // The first batch may arrive before layout or during an active alert.
        var show = !_alertActive && _entries.Count > 0 && Bounds.Width > 0 && Bounds.Height > 0;
        if (_shown == show)
            return;
        _shown = show;
        IsHitTestVisible = show;
        var milliseconds = show ? settings.HistorySlideInMs : settings.HistorySlideOutMs;
        if (milliseconds == 0)
        {
            // Detaching also cancels a transition still running in the opposite direction.
            _slide.Transitions = null;
        }
        else
        {
            _motion.Duration = TimeSpan.FromMilliseconds(milliseconds);
            _slide.Transitions ??= new Transitions { _motion };
        }
        _slide.X = show ? 0 : Bounds.Width;
    }

    private static readonly IComparer<EarthquakeInformation> NewestFirst =
        Comparer<EarthquakeInformation>.Create((left, right) =>
        {
            var order = right.OriginTimeUtc.CompareTo(left.OriginTimeUtc);
            return order != 0 ? order : string.CompareOrdinal(left.EventId, right.EventId);
        });

    internal void RecordSnapshot(AppSettings settings, EarthquakeInformation[] entries, bool preview = false)
    {
        if (entries.Length == 0)
            return;
        var source = entries[0].Source;
        if (preview)
        {
            // A slow disk read must never replace data that has already arrived over the socket.
            if (_liveSources.Contains(source))
                return;
            _previews[source] = entries;
            Record(settings, entries);
            return;
        }

        _liveSources.Add(source);
        _previews.Remove(source, out var previous);
        Record(settings, entries, previous);
    }

    internal void Record(AppSettings settings, IReadOnlyList<EarthquakeInformation> updates,
        EarthquakeInformation[]? previous = null)
    {
        var resized = UpdateSettings(settings);
        // Keep the same event at the top while the user is reading older entries.
        var anchor = _position > 0 ? (int)_position : -1;
        var id = anchor >= 0 && anchor < _entries.Count ? _entries[anchor].EventId : null;
        var changed = false;
        if (previous is not null)
        {
            // Remove only provisional rows missing from the first live snapshot of this source.
            foreach (var info in previous)
            {
                if (!_byId.TryGetValue(info.EventId, out var current) || !ReferenceEquals(current, info) ||
                    updates.Any(update => update.EventId == info.EventId))
                    continue;
                _byId.Remove(info.EventId);
                _entries.RemoveAt(_entries.BinarySearch(info, NewestFirst));
                changed = true;
            }
        }
        foreach (var info in updates)
        {
            if (_byId.TryGetValue(info.EventId, out var old))
            {
                if (old == info || (info.IsJmaFlash && !old.IsJmaFlash))
                    continue;
                _entries.RemoveAt(_entries.BinarySearch(old, NewestFirst));
            }
            _byId[info.EventId] = info;
            _entries.Insert(~_entries.BinarySearch(info, NewestFirst), info);
            changed = true;
        }
        if (!changed && !resized)
            return;
        if (id is not null && _byId.TryGetValue(id, out var anchored))
            _position += _entries.BinarySearch(anchored, NewestFirst) - anchor;
        RefreshRows();
    }

    internal void RememberObservations(EarthquakeInformation information, IReadOnlyDictionary<string, byte> bands)
    {
        if (_settings is not null && _byId.TryGetValue(information.EventId, out var current) &&
            current == information)
            Record(_settings, [information with { Observations = bands }]);
    }

    private bool UpdateSettings(AppSettings settings)
    {
        var resized = LatestScale != settings.HistoryLatestScale;
        _settings = settings;
        if (resized)
            InvalidateMeasure();
        return resized;
    }

    internal void ApplySettings(AppSettings settings, bool refreshContent = true)
    {
        UpdateSettings(settings);
        if (refreshContent)
            foreach (var row in Children)
                row.Tag = null;
        RefreshRows();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (e.Delta.Y != 0 && !_alertActive && _entries.Count > 0)
        {
            _position -= e.Delta.Y;
            RefreshRows();
            e.Handled = true;
        }
        base.OnPointerWheelChanged(e);
    }

    private void RefreshRows()
    {
        if (_settings is null || Step <= 0 || Bounds.Height <= 0)
            return;
        var maxOffset = Math.Max(0, RowTop(_entries.Count) - Bounds.Height);
        _position = Math.Clamp(_position, 0, PositionAt(maxOffset));
        var offset = ScrollOffset;
        var first = (int)_position;
        var last = Math.Min(_entries.Count, (int)Math.Ceiling(PositionAt(offset + Bounds.Height)));
        // A circular pool keeps glyph and text layouts for rows still on screen.
        var capacity = Math.Min(_entries.Count, (int)Math.Ceiling(Bounds.Height / Step) + 1);
        while (Children.Count < capacity)
        {
            var row = new Viewbox { Child = EarthquakeCard.CreateHistoryCard(), Cursor = _hand };
            SetRight(row, 0);
            row.Tapped += (_, e) =>
            {
                // A pooled row can represent a different event after scrolling.
                if (_shown && row.IsVisible && row.Tag is EarthquakeInformation information)
                {
                    e.Handled = true;
                    Selected?.Invoke(information);
                }
            };
            Children.Add(row);
        }
        for (var slot = 0; slot < Children.Count; slot++)
        {
            var box = (Viewbox)Children[slot];
            var index = first + (slot + capacity - first % capacity) % capacity;
            box.IsVisible = slot < capacity && index < last;
            if (!box.IsVisible)
                continue;
            var info = _entries[index];
            if (!ReferenceEquals(box.Tag, info))
            {
                ((EarthquakeCard)box.Child!).ShowHistory(_settings, info);
                box.Tag = info;
            }
            var scale = index == 0 ? LatestScale : 1;
            box.Width = scale == Math.Max(1, LatestScale) ? Bounds.Width : CardWidth * Fit * scale;
            SetTop(box, RowTop(index) - offset);
        }
        UpdateVisibility(_settings);
    }
}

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
    private readonly List<EarthquakeInformation> _entries = [];
    private readonly Dictionary<string, EarthquakeInformation> _byId = new(StringComparer.Ordinal);
    private readonly TranslateTransform _slide = new() { X = CardWidth };
    private readonly Cursor _hand = new(StandardCursorType.Hand);
    private readonly DoubleTransition _motion = new()
    {
        Property = TranslateTransform.XProperty,
        Easing = new CubicEaseInOut()
    };
    private double _offset;
    private bool _alertActive;
    private bool _shown;
    private AppSettings? _settings;

    internal IReadOnlyList<EarthquakeInformation> Entries => _entries;
    internal event Action<EarthquakeInformation>? Selected;
    internal double ScrollOffset => _offset;
    private double Step => RowHeight * Bounds.Width / CardWidth;

    public EarthquakeHistory()
    {
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        Background = Brushes.Transparent;
        IsHitTestVisible = false;
        ClipToBounds = true;
        RenderTransform = _slide;
        SizeChanged += (_, e) =>
        {
            if (e.PreviousSize.Width > 0)
                _offset *= e.NewSize.Width / e.PreviousSize.Width;
            RefreshRows();
        };
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        base.MeasureOverride(availableSize);
        return new Size(Math.Min(availableSize.Width, CardWidth), 0);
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
        _slide.X = show ? 0 : CardWidth;
    }

    private static readonly IComparer<EarthquakeInformation> NewestFirst =
        Comparer<EarthquakeInformation>.Create((left, right) =>
        {
            var order = right.OriginTimeUtc.CompareTo(left.OriginTimeUtc);
            return order != 0 ? order : string.CompareOrdinal(left.EventId, right.EventId);
        });

    internal void Record(AppSettings settings, IReadOnlyList<EarthquakeInformation> updates)
    {
        _settings = settings;
        // Keep the same event at the top while the user is reading older entries.
        var anchor = _offset > 0 && Step > 0 ? (int)(_offset / Step) : -1;
        var id = anchor >= 0 && anchor < _entries.Count ? _entries[anchor].EventId : null;
        var changed = false;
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
        if (!changed)
            return;
        if (id is not null)
            _offset += (_entries.BinarySearch(_byId[id], NewestFirst) - anchor) * Step;
        RefreshRows();
    }

    internal void RememberObservations(EarthquakeInformation information, IReadOnlyDictionary<string, byte> bands)
    {
        if (_settings is not null && _byId.TryGetValue(information.EventId, out var current) &&
            ReferenceEquals(current, information))
            Record(_settings, [information with { Observations = bands }]);
    }

    internal void ApplySettings(AppSettings settings)
    {
        _settings = settings;
        foreach (var row in Children)
            row.Tag = null;
        RefreshRows();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (e.Delta.Y != 0 && !_alertActive && _entries.Count > 0)
        {
            _offset -= e.Delta.Y * Step;
            RefreshRows();
            e.Handled = true;
        }
        base.OnPointerWheelChanged(e);
    }

    private void RefreshRows()
    {
        if (_settings is null || Step <= 0 || Bounds.Height <= 0)
            return;
        _offset = Math.Clamp(_offset, 0, Math.Max(0, _entries.Count * Step - Bounds.Height));
        var first = (int)(_offset / Step);
        var last = Math.Min(_entries.Count, (int)Math.Ceiling((_offset + Bounds.Height) / Step));
        // A circular pool keeps glyph and text layouts for rows still on screen.
        var capacity = Math.Min(_entries.Count, (int)Math.Ceiling(Bounds.Height / Step) + 1);
        while (Children.Count < capacity)
        {
            var row = new Viewbox { Child = EarthquakeCard.CreateHistoryCard(), Cursor = _hand };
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
            box.Width = Bounds.Width;
            SetTop(box, index * Step - _offset);
        }
        UpdateVisibility(_settings);
    }
}

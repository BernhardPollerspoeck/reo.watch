using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using ReoWatch.Nvr;

namespace ReoWatch.Controls;

/// <summary>24-Stunden-Leiste: Mausrad zoomt, Ziehen verschiebt, Klick springt.</summary>
public sealed class Timeline : Control
{
    public static readonly StyledProperty<IReadOnlyList<Recording>> RecordingsProperty =
        AvaloniaProperty.Register<Timeline, IReadOnlyList<Recording>>(nameof(Recordings), []);
    public static readonly StyledProperty<IReadOnlyList<Detection>> DetectionsProperty =
        AvaloniaProperty.Register<Timeline, IReadOnlyList<Detection>>(nameof(Detections), []);
    public static readonly StyledProperty<DetectionType> VisibleTypesProperty =
        AvaloniaProperty.Register<Timeline, DetectionType>(nameof(VisibleTypes));
    public static readonly StyledProperty<TimeSpan?> PositionProperty =
        AvaloniaProperty.Register<Timeline, TimeSpan?>(nameof(Position));

    public static readonly StyledProperty<TimeSpan?> RangeStartProperty =
        AvaloniaProperty.Register<Timeline, TimeSpan?>(nameof(RangeStart), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<TimeSpan?> RangeEndProperty =
        AvaloniaProperty.Register<Timeline, TimeSpan?>(nameof(RangeEnd), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    private const double Day = 86400, MinSpan = 300, LabelWidth = 76, RulerHeight = 22, RecordingHeight = 12;
    private static readonly IBrush Back = Brush.Parse("#14181E"), Lane = Brush.Parse("#1B2129"), Recorded = Brush.Parse("#3B5B7A"),
        Text = Brush.Parse("#A9B4C0"), Grid = Brush.Parse("#262E38"), Off = Brush.Parse("#4A5562");
    private static readonly IPen GridPen = new Pen(Grid), HeadPen = new Pen(Brush.Parse("#FF4D5E"), 2), HoverPen = new Pen(Brush.Parse("#66FFFFFF"));
    private static readonly double[] Steps = [10, 30, 60, 300, 600, 1800, 3600, 7200, 14400];

    private double _from, _span = Day; // sichtbarer Ausschnitt in Sekunden
    private Point? _press;
    private double _pressFrom;
    private bool _dragging;
    private double? _hover;
    private Handle _handle;

    private enum Handle { None, Start, End }
    private static readonly IBrush RangeFill = Brush.Parse("#30FFD84D");
    private static readonly IPen RangePen = new Pen(Brush.Parse("#FFD84D"), 2);
    private static readonly Cursor Resize = new(StandardCursorType.SizeWestEast);

    static Timeline() => AffectsRender<Timeline>(RecordingsProperty, DetectionsProperty, VisibleTypesProperty, PositionProperty, RangeStartProperty, RangeEndProperty);

    public Timeline() => ClipToBounds = true;

    public IReadOnlyList<Recording> Recordings { get => GetValue(RecordingsProperty); set => SetValue(RecordingsProperty, value); }
    public IReadOnlyList<Detection> Detections { get => GetValue(DetectionsProperty); set => SetValue(DetectionsProperty, value); }
    public DetectionType VisibleTypes { get => GetValue(VisibleTypesProperty); set => SetValue(VisibleTypesProperty, value); }
    public TimeSpan? Position { get => GetValue(PositionProperty); set => SetValue(PositionProperty, value); }

    public TimeSpan? RangeStart { get => GetValue(RangeStartProperty); set => SetValue(RangeStartProperty, value); }
    public TimeSpan? RangeEnd { get => GetValue(RangeEndProperty); set => SetValue(RangeEndProperty, value); }

    public event Action<TimeSpan>? SeekRequested;

    private double Plot => Math.Max(1, Bounds.Width - LabelWidth);
    private double X(double sec) => LabelWidth + (sec - _from) / _span * Plot;
    private double Sec(double x) => Math.Clamp(_from + (x - LabelWidth) / Plot * _span, 0, Day - 1);

    private void SetView(double from, double span)
    {
        _span = Math.Clamp(span, MinSpan, Day);
        _from = Math.Clamp(from, 0, Day - _span);
        InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // Abspielposition im Ausschnitt halten, außer der Nutzer schaut gerade woanders hin.
        if (e.Property != PositionProperty || Position is not { } p || _dragging || _span >= Day) return;
        var old = (e.OldValue as TimeSpan?)?.TotalSeconds;
        var now = p.TotalSeconds;
        var wasVisible = old is null || (old >= _from && old <= _from + _span);
        if (now < _from || now > _from + _span)
            if (wasVisible || Math.Abs(now - old!.Value) > 2) SetView(now - _span * 0.1, _span);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        var x = Math.Max(LabelWidth, e.GetPosition(this).X);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y))
            SetView(_from - (e.Delta.X + e.Delta.Y) * _span * 0.1, _span);
        else
        {
            var at = _from + (x - LabelWidth) / Plot * _span;
            var span = Math.Clamp(_span * Math.Pow(0.8, e.Delta.Y), MinSpan, Day);
            SetView(at - (x - LabelWidth) / Plot * span, span);
        }
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(this);
        (_press, _pressFrom, _dragging) = (p, _from, false);
        _handle = HandleAt(p.X);
        if (_handle == Handle.None && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && p.X >= LabelWidth)
        {
            // Umschalt+Ziehen zieht einen neuen Bereich auf.
            RangeStart = RangeEnd = TimeSpan.FromSeconds(Math.Round(Sec(p.X)));
            _handle = Handle.End;
        }
        e.Pointer.Capture(this);
    }

    private Handle HandleAt(double x) =>
        RangeEnd is { } b && Math.Abs(X(b.TotalSeconds) - x) <= 6 ? Handle.End :
        RangeStart is { } a && Math.Abs(X(a.TotalSeconds) - x) <= 6 ? Handle.Start : Handle.None;

    private void MoveHandle(double x)
    {
        var t = TimeSpan.FromSeconds(Math.Round(Sec(x)));
        if (_handle == Handle.Start) RangeStart = t; else RangeEnd = t;
        // Über das andere Ende hinausgezogen: Rollen tauschen.
        if (RangeStart is { } a && RangeEnd is { } b && a > b)
        {
            (RangeStart, RangeEnd) = (b, a);
            _handle = _handle == Handle.Start ? Handle.End : Handle.Start;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var p = e.GetPosition(this);
        Cursor = _handle != Handle.None || (_press is null && HandleAt(p.X) != Handle.None) ? Resize : Cursor.Default;
        if (_press is not null && _handle != Handle.None)
        {
            _hover = p.X;
            _dragging = true;
            MoveHandle(p.X);
            return;
        }
        _hover = p.X >= LabelWidth ? p.X : null;
        if (_press is { } s && (_dragging || Math.Abs(p.X - s.X) > 4))
        {
            _dragging = true;
            SetView(_pressFrom - (p.X - s.X) / Plot * _span, _span);
        }
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_press is not null && !_dragging && e.GetPosition(this).X >= LabelWidth)
            SeekRequested?.Invoke(TimeSpan.FromSeconds(Sec(e.GetPosition(this).X)));
        (_press, _dragging, _handle) = (null, false, Handle.None);
        e.Pointer.Capture(null);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        _hover = null;
        InvalidateVisual();
    }

    private static FormattedText Label(string s, IBrush b, double size = 11) =>
        new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, size, b);

    public override void Render(DrawingContext ctx)
    {
        var (w, h) = (Bounds.Width, Bounds.Height);
        ctx.FillRectangle(Back, new Rect(0, 0, w, h));
        var laneTop = RulerHeight + RecordingHeight + 6;
        var laneH = Math.Max(8, (h - laneTop - 4) / DetectionStyle.All.Length);

        ctx.DrawText(Label("Aufnahme", Text), new Point(8, RulerHeight - 2));
        for (var i = 0; i < DetectionStyle.All.Length; i++)
        {
            var (type, name, brush) = DetectionStyle.All[i];
            var on = VisibleTypes.HasFlag(type);
            var y = laneTop + i * laneH;
            var t = Label(name, on ? brush : Off);
            ctx.DrawText(t, new Point(8, y + (laneH - t.Height) / 2));
            ctx.FillRectangle(Lane, new Rect(LabelWidth, y + 1, Plot, laneH - 2));
        }

        using (ctx.PushClip(new Rect(LabelWidth, 0, Plot, h)))
        {
            var step = Steps.FirstOrDefault(s => s / _span * Plot >= 64, Steps[^1]);
            for (var s = Math.Ceiling(_from / step) * step; s <= _from + _span; s += step)
            {
                var x = X(s);
                ctx.DrawLine(GridPen, new Point(x, RulerHeight - 4), new Point(x, h));
                var t = Label(Format(s, step < 60), Text);
                var tx = Math.Clamp(x - t.Width / 2, LabelWidth, Math.Max(LabelWidth, w - t.Width));
                ctx.DrawText(t, new Point(tx, 3));
            }
            foreach (var r in Recordings) Bar(ctx, Recorded, r.Start, r.End, RulerHeight, RecordingHeight, 1);
            foreach (var d in Detections)
                for (var i = 0; i < DetectionStyle.All.Length; i++)
                    if ((d.Types & VisibleTypes & DetectionStyle.All[i].Type) != 0)
                        Bar(ctx, DetectionStyle.All[i].Brush, d.Start, d.End, laneTop + i * laneH + 2, laneH - 4, 3);

            if (RangeStart is { } ra && RangeEnd is { } rb)
                ctx.FillRectangle(RangeFill, new Rect(X(ra.TotalSeconds), RulerHeight, Math.Max(0, X(rb.TotalSeconds) - X(ra.TotalSeconds)), h));
            foreach (var edge in new[] { RangeStart, RangeEnd })
                if (edge is { } t) ctx.DrawLine(RangePen, new Point(X(t.TotalSeconds), RulerHeight - 4), new Point(X(t.TotalSeconds), h));

            if (_hover is { } hx && (!_dragging || _handle != Handle.None))
            {
                ctx.DrawLine(HoverPen, new Point(hx, RulerHeight), new Point(hx, h));
                var t = Label(Format(Sec(hx), true), Brushes.White, 12);
                var tx = Math.Clamp(hx - t.Width / 2, LabelWidth, Math.Max(LabelWidth, w - t.Width - 4));
                ctx.FillRectangle(Back, new Rect(tx - 4, 0, t.Width + 8, RulerHeight - 2));
                ctx.DrawText(t, new Point(tx, 2));
            }
            if (Position is { } p)
            {
                var x = X(p.TotalSeconds);
                ctx.DrawLine(HeadPen, new Point(x, RulerHeight - 4), new Point(x, h));
            }
        }
    }

    private void Bar(DrawingContext ctx, IBrush b, DateTime s, DateTime e, double y, double h, double minWidth)
    {
        var from = s.TimeOfDay.TotalSeconds;
        double x1 = X(from), x2 = X(from + (e - s).TotalSeconds);
        if (x2 < LabelWidth || x1 > Bounds.Width) return;
        ctx.FillRectangle(b, new Rect(x1, y, Math.Max(minWidth, x2 - x1), h));
    }

    private static string Format(double sec, bool seconds)
    {
        var t = (int)Math.Round(sec);
        return seconds ? $"{t / 3600:00}:{t / 60 % 60:00}:{t % 60:00}" : $"{t / 3600:00}:{t / 60 % 60:00}";
    }
}

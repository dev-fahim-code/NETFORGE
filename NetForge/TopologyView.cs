using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace NETFORGE;

public enum NodeKind { Pc, Adapter, Router, Internet, Dns }
public enum NodeState { Ok, Warn, Bad, Idle }

/// <summary>One circle on the network map.</summary>
public class TopoNode
{
    public string Id { get; set; } = "";
    public NodeKind Kind { get; set; }
    public string Title { get; set; } = "";
    public string Sub { get; set; } = "";
    public string[] Lines { get; set; } = [];     // shown in the hover card
    public NodeState State { get; set; }
    public bool Wireless { get; set; }
}

/// <summary>One line between two circles. Active lines carry moving dots.</summary>
public class TopoEdge
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public NodeState State { get; set; }
    public bool Active { get; set; }
    public string? Label { get; set; }
}

/// <summary>
/// The interactive network map on the Overview page: This PC -> adapters -> router -> Internet / DNS.
/// Hover a circle for details, click to pin the details, drag a circle to move it, double-click empty space
/// (or anywhere) to put everything back. Drawn directly (no child controls) and animated only while visible.
/// </summary>
public class TopologyView : FrameworkElement
{
    private const double R = 26;   // circle radius

    private List<TopoNode> _nodes = [];
    private List<TopoEdge> _edges = [];
    private readonly Dictionary<string, Point> _moved = new();   // dragged positions, as fractions of the size
    private readonly Dictionary<string, Point> _pos = new();     // current circle centres in pixels
    private string? _hover, _pinned, _drag;
    private Point _downPt;
    private Vector _dragOffset;
    private bool _dragMoved;
    private double _phase;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };

    public TopologyView()
    {
        ClipToBounds = true;
        _timer.Tick += (_, _) =>
        {
            _phase = (_phase + 0.02) % 1.0;
            if (Window.GetWindow(this)?.WindowState == WindowState.Minimized) return;
            if (_edges.Any(e => e.Active && e.State != NodeState.Bad)) InvalidateVisual();
        };
        Loaded += (_, _) => { if (IsVisible) _timer.Start(); };
        Unloaded += (_, _) => _timer.Stop();
        IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) _timer.Start(); else _timer.Stop(); };
    }

    public void SetData(List<TopoNode> nodes, List<TopoEdge> edges)
    {
        _nodes = nodes;
        _edges = edges;
        if (_hover != null && nodes.All(n => n.Id != _hover)) _hover = null;
        if (_pinned != null && nodes.All(n => n.Id != _pinned)) _pinned = null;
        InvalidateVisual();
    }

    // ------------------------------------------------------------------ layout

    private static int Column(NodeKind k) => k switch
    {
        NodeKind.Pc => 0,
        NodeKind.Adapter => 1,
        NodeKind.Router => 2,
        _ => 3   // Internet and DNS share the last column
    };

    private void Layout(double w, double h)
    {
        _pos.Clear();
        double left = 76, right = Math.Max(left + 10, w - 76);
        foreach (var g in _nodes.GroupBy(n => Column(n.Kind)))
        {
            var list = g.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                double x = left + (right - left) * g.Key / 3.0;
                double y = (h - 34) * (i + 1) / (list.Count + 1.0);
                if (_moved.TryGetValue(list[i].Id, out var f)) { x = f.X * w; y = f.Y * h; }
                _pos[list[i].Id] = new Point(x, y);
            }
        }
    }

    // ------------------------------------------------------------------ drawing helpers

    private static SolidColorBrush StateBrush(NodeState s) => AppTheme.Brush(s switch
    {
        NodeState.Ok => "Good",
        NodeState.Warn => "Warn",
        NodeState.Bad => "Bad",
        _ => "TextFaint"
    });

    private static string Glyph(TopoNode n) => n.Kind switch
    {
        NodeKind.Pc => "\uE7F4",
        NodeKind.Adapter => n.Wireless ? "\uE701" : "\uE839",
        NodeKind.Router => "\uE968",
        NodeKind.Internet => "\uE774",
        _ => "\uE721"
    };

    private FormattedText Ft(string text, double size, Brush brush, string? font = null,
        FontWeight? weight = null, double maxWidth = 0)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(font == null ? AppFonts.Ui : new FontFamily(font), FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
            size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (maxWidth > 0)
        {
            ft.MaxTextWidth = maxWidth;
            ft.MaxLineCount = 1;
            ft.Trimming = TextTrimming.CharacterEllipsis;
        }
        return ft;
    }

    private static Point Bez(Point a, Point c1, Point c2, Point b, double t)
    {
        double u = 1 - t;
        return new Point(
            u * u * u * a.X + 3 * u * u * t * c1.X + 3 * u * t * t * c2.X + t * t * t * b.X,
            u * u * u * a.Y + 3 * u * u * t * c1.Y + 3 * u * t * t * c2.Y + t * t * t * b.Y);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 80 || h < 80) return;

        // Background with a faint dot grid. (Drawing the filled rectangle also makes the whole area react to the mouse.)
        var bounds = new Rect(0, 0, w, h);
        dc.DrawRoundedRectangle(AppTheme.Brush("Input"), null, bounds, 10, 10);
        var dots = new DrawingGroup();
        dots.Children.Add(new GeometryDrawing(AppTheme.Brush("Border"), null, new EllipseGeometry(new Point(12, 12), 1.1, 1.1)));
        var gridBrush = new DrawingBrush(dots)
        {
            TileMode = TileMode.Tile,
            Viewbox = new Rect(0, 0, 24, 24), ViewboxUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, 24, 24), ViewportUnits = BrushMappingMode.Absolute
        };
        dc.DrawRoundedRectangle(gridBrush, null, bounds, 10, 10);

        if (_nodes.Count == 0)
        {
            var wait = Ft("Reading your network...", 13, AppTheme.Brush("TextMuted"));
            dc.DrawText(wait, new Point((w - wait.Width) / 2, (h - wait.Height) / 2));
            return;
        }

        Layout(w, h);
        string? focus = _drag ?? _hover ?? _pinned;
        var linked = new HashSet<string>();
        if (focus != null)
        {
            linked.Add(focus);
            foreach (var e in _edges)
            {
                if (e.From == focus) linked.Add(e.To);
                else if (e.To == focus) linked.Add(e.From);
            }
        }

        // ---- lines
        foreach (var e in _edges)
        {
            if (!_pos.TryGetValue(e.From, out var a) || !_pos.TryGetValue(e.To, out var b)) continue;
            bool dim = focus != null && e.From != focus && e.To != focus;
            dc.PushOpacity(dim ? 0.25 : 1.0);

            double dx = (b.X - a.X) * 0.5;
            var c1 = new Point(a.X + dx, a.Y);
            var c2 = new Point(b.X - dx, b.Y);
            var geo = new PathGeometry(new[] { new PathFigure(a, new PathSegment[] { new BezierSegment(c1, c2, b, true) }, false) });
            var sb = StateBrush(e.State);
            bool flow = e.Active && e.State != NodeState.Bad;

            if (flow)
            {
                dc.PushOpacity(0.2);
                dc.DrawGeometry(null, new Pen(sb, 9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, geo);
                dc.Pop();
            }
            var pen = new Pen(sb, e.Active ? 2.5 : 1.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (!flow) pen.DashStyle = new DashStyle(new double[] { 3, 4 }, 0);
            dc.PushOpacity(e.Active ? 1.0 : 0.6);
            dc.DrawGeometry(null, pen, geo);
            dc.Pop();

            if (flow)
            {
                for (int k = 0; k < 3; k++)
                {
                    var p = Bez(a, c1, c2, b, (_phase + k / 3.0) % 1.0);
                    dc.DrawEllipse(sb, null, p, 3.4, 3.4);
                }
            }
            if (e.Label != null)
            {
                var m = Bez(a, c1, c2, b, 0.5);
                var ft = Ft(e.Label, 11, AppTheme.Brush("TextMain"), weight: FontWeights.SemiBold);
                var r = new Rect(m.X - ft.Width / 2 - 8, m.Y - ft.Height / 2 - 3, ft.Width + 16, ft.Height + 6);
                dc.DrawRoundedRectangle(AppTheme.Brush("Panel"), new Pen(sb, 1), r, r.Height / 2, r.Height / 2);
                dc.DrawText(ft, new Point(m.X - ft.Width / 2, m.Y - ft.Height / 2));
            }
            dc.Pop();
        }

        // ---- circles
        foreach (var n in _nodes)
        {
            if (!_pos.TryGetValue(n.Id, out var p)) continue;
            bool isFocus = n.Id == _hover || n.Id == _pinned || n.Id == _drag;
            bool dim = focus != null && !linked.Contains(n.Id);
            dc.PushOpacity(dim ? 0.45 : 1.0);

            var col = StateBrush(n.State).Color;
            var glow = new RadialGradientBrush(
                Color.FromArgb((byte)(isFocus ? 120 : 55), col.R, col.G, col.B),
                Color.FromArgb(0, col.R, col.G, col.B));
            dc.DrawEllipse(glow, null, p, R * 2.0, R * 2.0);
            dc.DrawEllipse(AppTheme.Brush("Panel2"), new Pen(new SolidColorBrush(col), isFocus ? 3 : 2), p, R, R);

            var icon = Ft(Glyph(n), 22, new SolidColorBrush(col), "Segoe MDL2 Assets");
            dc.DrawText(icon, new Point(p.X - icon.Width / 2, p.Y - icon.Height / 2));

            var title = Ft(n.Title, 13, AppTheme.Brush("TextMain"), weight: FontWeights.SemiBold, maxWidth: 130);
            dc.DrawText(title, new Point(p.X - title.Width / 2, p.Y + R + 5));
            var sub = Ft(n.Sub, 11, AppTheme.Brush("TextMuted"), maxWidth: 130);
            dc.DrawText(sub, new Point(p.X - sub.Width / 2, p.Y + R + 5 + title.Height));
            dc.Pop();
        }

        // ---- details card
        var cardNode = focus == null ? null : _nodes.FirstOrDefault(n => n.Id == focus);
        if (cardNode != null && _pos.TryGetValue(cardNode.Id, out var cp))
        {
            var lines = new List<FormattedText> { Ft(cardNode.Title, 13, AppTheme.Brush("TextMain"), weight: FontWeights.SemiBold, maxWidth: 300) };
            foreach (string l in cardNode.Lines) lines.Add(Ft(l, 11.5, AppTheme.Brush("TextMuted"), maxWidth: 300));

            double cw = lines.Max(f => f.Width) + 24;
            double ch = lines.Sum(f => f.Height) + 26 + lines.Count;
            double cx = cp.X + R + 16;
            if (cx + cw > w - 6) cx = cp.X - R - 16 - cw;
            cx = Math.Max(6, cx);
            double cy = Math.Max(6, Math.Min(h - ch - 6, cp.Y - ch / 2));

            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(60, 0, 0, 0)), null, new Rect(cx, cy + 3, cw, ch), 10, 10);
            dc.DrawRoundedRectangle(AppTheme.Brush("Panel"), new Pen(AppTheme.Brush("Border"), 1), new Rect(cx, cy, cw, ch), 10, 10);
            double ty = cy + 12;
            for (int i = 0; i < lines.Count; i++)
            {
                dc.DrawText(lines[i], new Point(cx + 12, ty));
                ty += lines[i].Height + (i == 0 ? 5 : 1);
            }
        }
    }

    // ------------------------------------------------------------------ mouse

    private string? Hit(Point pt)
    {
        for (int i = _nodes.Count - 1; i >= 0; i--)
            if (_pos.TryGetValue(_nodes[i].Id, out var p) && (pt - p).Length <= R + 8) return _nodes[i].Id;
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pt = e.GetPosition(this);
        if (_drag != null)
        {
            if (e.LeftButton != MouseButtonState.Pressed) { _drag = null; ReleaseMouseCapture(); InvalidateVisual(); return; }
            if (Math.Abs(pt.X - _downPt.X) > 3 || Math.Abs(pt.Y - _downPt.Y) > 3) _dragMoved = true;
            if (_dragMoved && ActualWidth > 0 && ActualHeight > 0)
            {
                double x = Math.Max(R + 4, Math.Min(ActualWidth - R - 4, pt.X + _dragOffset.X));
                double y = Math.Max(R + 4, Math.Min(ActualHeight - R - 40, pt.Y + _dragOffset.Y));
                _moved[_drag] = new Point(x / ActualWidth, y / ActualHeight);
            }
            InvalidateVisual();
            return;
        }
        string? hit = Hit(pt);
        if (hit != _hover)
        {
            _hover = hit;
            Cursor = hit != null ? Cursors.SizeAll : Cursors.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var pt = e.GetPosition(this);
        if (e.ClickCount == 2)
        {
            _moved.Clear();
            _pinned = null;
            InvalidateVisual();
            return;
        }
        string? hit = Hit(pt);
        if (hit != null && _pos.TryGetValue(hit, out var p))
        {
            _drag = hit;
            _downPt = pt;
            _dragOffset = p - pt;
            _dragMoved = false;
            CaptureMouse();
        }
        else
        {
            _pinned = null;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag == null) return;
        if (!_dragMoved) _pinned = _pinned == _drag ? null : _drag;   // a click (not a drag) pins or unpins the details
        _drag = null;
        ReleaseMouseCapture();
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_drag != null) return;
        _hover = null;
        InvalidateVisual();
    }
}

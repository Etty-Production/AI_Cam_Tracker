using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace RTSP;

public class ZoneCanvas : Control
{
    private record struct Rel(double X, double Y);

    private readonly List<List<Rel>> _zones   = new();
    private readonly List<Rel>       _current = new();
    private Point  _cursor;
    private bool   _cursorVisible;
    private string? _pendingJson;

    private readonly IBrush _zoneFill;
    private readonly Pen    _zonePen;
    private readonly Pen    _currentPen;
    private readonly Pen    _previewPen;
    private readonly IBrush _dotBrush;
    private readonly IBrush _bgBrush;
    private readonly Pen    _gridPen;
    // Alpha=1 (1/255 opacity) — invisible to human eye but still painted,
    // so Avalonia includes this control in hit-testing even when IsOverlay=true
    private readonly IBrush _hitBrush;

    public int ZoneCount         => _zones.Count;
    public int CurrentPointCount => _current.Count;

    /// <summary>
    /// When true: no dark background or grid — use as transparent overlay on top of video.
    /// Call InvalidateVisual() after changing.
    /// </summary>
    public bool IsOverlay { get; set; } = false;

    public ZoneCanvas()
    {
        _zoneFill   = new SolidColorBrush(Color.FromArgb(80, 220, 50, 50));
        _zonePen    = new Pen(Brushes.OrangeRed, 2);
        _currentPen = new Pen(Brushes.Cyan, 1.5);
        _previewPen = new Pen(Brushes.Yellow, 1, DashStyle.Dash);
        _dotBrush   = Brushes.Cyan;
        _bgBrush    = new SolidColorBrush(Color.Parse("#1A1A1A"));
        _gridPen    = new Pen(new SolidColorBrush(Color.FromArgb(25, 255, 255, 255)), 1);
        _hitBrush   = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        Cursor      = new Cursor(StandardCursorType.Cross);
    }

    // ─── Render ──────────────────────────────────────────────────────────────

    public override void Render(DrawingContext ctx)
    {
        if (_pendingJson != null && Bounds.Width > 0)
        {
            ApplyJson(_pendingJson);
            _pendingJson = null;
        }

        var b = new Rect(Bounds.Size);

        if (!IsOverlay)
        {
            ctx.FillRectangle(_bgBrush, b);
            for (int i = 1; i < 4; i++)
            {
                double x = b.Width * i / 4, y = b.Height * i / 4;
                ctx.DrawLine(_gridPen, new Point(x, 0), new Point(x, b.Height));
                ctx.DrawLine(_gridPen, new Point(0, y), new Point(b.Width, y));
            }
        }
        else
        {
            // Minimal fill so Avalonia includes this control in hit-testing.
            // Without any drawn geometry the control is transparent to pointer events.
            ctx.FillRectangle(_hitBrush, b);
        }

        // Completed zones
        foreach (var zone in _zones)
            DrawZone(ctx, zone);

        // Current zone in progress
        if (_current.Count > 0)
        {
            var pts = _current.Select(ToCanvas).ToArray();

            for (int i = 1; i < pts.Length; i++)
                ctx.DrawLine(_currentPen, pts[i - 1], pts[i]);

            const double r = 5;
            foreach (var p in pts)
                ctx.DrawEllipse(_dotBrush, null, new Rect(p.X - r, p.Y - r, 2 * r, 2 * r));

            if (_cursorVisible)
            {
                ctx.DrawLine(_previewPen, pts[^1], _cursor);
                if (pts.Length >= 3)
                    ctx.DrawLine(_previewPen, _cursor, pts[0]);
            }
        }
    }

    private void DrawZone(DrawingContext ctx, List<Rel> zone)
    {
        if (zone.Count < 2) return;
        var pts = zone.Select(ToCanvas).ToList();
        var geo = new StreamGeometry();
        using (var c = geo.Open())
        {
            c.BeginFigure(pts[0], isFilled: true);
            foreach (var p in pts.Skip(1))
                c.LineTo(p);
            c.EndFigure(isClosed: true);
        }
        ctx.DrawGeometry(_zoneFill, _zonePen, geo);
    }

    // ─── Pointer input ───────────────────────────────────────────────────────

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Bounds.Width == 0) return;

        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsLeftButtonPressed)
        {
            _current.Add(ToRel(e.GetPosition(this)));
            InvalidateVisual();
        }
        else if (props.IsRightButtonPressed)
        {
            _current.Clear();
            InvalidateVisual();
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _cursor        = e.GetPosition(this);
        _cursorVisible = true;
        if (_current.Count > 0) InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _cursorVisible = false;
        if (_current.Count > 0) InvalidateVisual();
    }

    // ─── Public API ──────────────────────────────────────────────────────────

    /// <summary>Closes the current polygon. Returns false if fewer than 3 points.</summary>
    public bool FinishCurrentZone()
    {
        if (_current.Count < 3) return false;
        _zones.Add(new List<Rel>(_current));
        _current.Clear();
        InvalidateVisual();
        return true;
    }

    public void CancelCurrentZone()
    {
        _current.Clear();
        InvalidateVisual();
    }

    public void DeleteLastZone()
    {
        if (_zones.Count > 0) { _zones.RemoveAt(_zones.Count - 1); InvalidateVisual(); }
    }

    public void ClearAll()
    {
        _zones.Clear();
        _current.Clear();
        InvalidateVisual();
    }

    // ─── Serialisation ───────────────────────────────────────────────────────

    /// <summary>Serialises zones as relative (0-1) coordinates to JSON.</summary>
    public string ToJson(int cameraId)
    {
        var data = new
        {
            cameraId,
            zones = _zones
                .Select(z => z.Select(p => new[] { p.X, p.Y }).ToArray())
                .ToArray()
        };
        return JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Loads zones from JSON. Deferred until canvas has non-zero bounds.</summary>
    public void LoadJson(string json)
    {
        if (Bounds.Width > 0 && Bounds.Height > 0)
            ApplyJson(json);
        else
            _pendingJson = json;
    }

    private void ApplyJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            _zones.Clear();
            foreach (var zEl in doc.RootElement.GetProperty("zones").EnumerateArray())
            {
                var pts = zEl.EnumerateArray()
                    .Select(p =>
                    {
                        var arr = p.EnumerateArray().Select(v => v.GetDouble()).ToArray();
                        return new Rel(arr[0], arr[1]);
                    })
                    .ToList();
                if (pts.Count >= 3) _zones.Add(pts);
            }
            InvalidateVisual();
        }
        catch { /* corrupt data — ignore */ }
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private Point ToCanvas(Rel r) => new(r.X * Bounds.Width, r.Y * Bounds.Height);
    private Rel   ToRel(Point p)  => new(p.X / Bounds.Width, p.Y / Bounds.Height);
}

using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using OsuTouchpad.Receiver;

namespace OsuTouchpad.Settings.Controls;

/// <summary>
/// Interactive OpenTabletDriver-style Display (Output) Area preview canvas.
/// Renders all detected physical monitors to scale and lets the user click, drag,
/// resize, or double-click any monitor to snap the output target rectangle.
/// </summary>
public sealed class DisplayAreaCanvas : FrameworkElement
{
    private const double PaddingPx = 22.0;
    private const double HandleRadius = 5.0;
    private const double HandleHitRadius = 10.0;
    private const int MinOutputSizePx = 120;
    private const int EdgeSnapThresholdPx = 24;

    private static readonly Brush CanvasBg = Freeze(new SolidColorBrush(Color.FromRgb(11, 14, 20)));
    private static readonly Pen CanvasBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(38, 45, 63)), 1.0));
    private static readonly Brush MonitorFill = Freeze(new SolidColorBrush(Color.FromRgb(24, 30, 44)));
    private static readonly Pen MonitorPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(56, 68, 94)), 1.25));
    private static readonly Pen PrimaryMonitorPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(96, 120, 165)), 1.5));
    private static readonly Brush OutputFill = Freeze(new SolidColorBrush(Color.FromArgb(72, 236, 72, 153)));
    private static readonly Pen OutputBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(236, 72, 153)), 2.0));
    private static readonly Brush HandleFill = Freeze(new SolidColorBrush(Color.FromRgb(248, 250, 252)));
    private static readonly Brush HandleHoverFill = Freeze(new SolidColorBrush(Color.FromRgb(244, 114, 182)));
    private static readonly Pen HandlePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(236, 72, 153)), 1.5));
    private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(148, 163, 184)));
    private static readonly Brush OutputLabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(248, 250, 252)));
    private static readonly Typeface UiTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface SubtleTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private IReadOnlyList<MonitorInfo> _monitors = Array.Empty<MonitorInfo>();
    private ScreenRect _virtualDesktop = new(0, 0, 1920, 1080);
    private ScreenRect _outputRect = new(0, 0, 1920, 1080);

    private DragMode _dragMode = DragMode.None;
    private DragMode _hoverMode = DragMode.None;
    private Point _dragStartWorld;
    private ScreenRect _dragStartRect;

    public DisplayAreaCanvas()
    {
        ClipToBounds = true;
    }

    public event Action<ScreenRect>? OutputRectChanged;

    public ScreenRect OutputRect => _outputRect;

    public void SetDisplayLayout(IReadOnlyList<MonitorInfo> monitors, ScreenRect virtualDesktop)
    {
        _monitors = monitors;
        _virtualDesktop = virtualDesktop.Width > 0 && virtualDesktop.Height > 0
            ? virtualDesktop
            : new ScreenRect(0, 0, 1920, 1080);
        InvalidateVisual();
    }

    public void SetOutputRect(ScreenRect rect)
    {
        _outputRect = rect;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 2 || h <= 2)
        {
            return;
        }

        dc.DrawRoundedRectangle(CanvasBg, CanvasBorderPen, new Rect(0.5, 0.5, w - 1, h - 1), 8, 8);

        GetTransform(out double scale, out double originX, out double originY);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Draw every detected physical monitor.
        foreach (MonitorInfo mon in _monitors)
        {
            Rect r = WorldToCanvasRect(mon.Bounds, scale, originX, originY);
            dc.DrawRectangle(MonitorFill, mon.IsPrimary ? PrimaryMonitorPen : MonitorPen, r);

            string title = mon.IsPrimary
                ? $"[{mon.Index}] Primary"
                : $"[{mon.Index}] Display";
            string res = $"{mon.Bounds.Width} × {mon.Bounds.Height}";

            var ftTitle = MakeText(title, 10.5, LabelBrush, SubtleTypeface, dpi);
            var ftRes = MakeText(res, 10.0, LabelBrush, SubtleTypeface, dpi);

            if (r.Width > ftTitle.Width + 10 && r.Height > 30)
            {
                dc.DrawText(ftTitle, new Point(r.Left + 6, r.Top + 4));
                dc.DrawText(ftRes, new Point(r.Left + 6, r.Top + 18));
            }
        }

        // Draw active output area rectangle.
        Rect outRect = WorldToCanvasRect(_outputRect, scale, originX, originY);
        dc.DrawRectangle(OutputFill, OutputBorderPen, outRect);

        // Center crosshair dot & live pixel readout.
        Point center = new(outRect.Left + outRect.Width * 0.5, outRect.Top + outRect.Height * 0.5);
        dc.DrawEllipse(OutputLabelBrush, null, center, 2.5, 2.5);

        string readout = $"{_outputRect.Width} × {_outputRect.Height} px";
        var ftOut = MakeText(readout, 12.0, OutputLabelBrush, UiTypeface, dpi);
        if (outRect.Width > ftOut.Width + 10 && outRect.Height > ftOut.Height + 16)
        {
            dc.DrawText(ftOut, new Point(center.X - ftOut.Width * 0.5, center.Y - ftOut.Height - 5));
        }

        // Draw 8 resize handles.
        foreach ((DragMode mode, Point pt) in GetHandlePoints(outRect))
        {
            Brush fill = mode == _hoverMode || mode == _dragMode ? HandleHoverFill : HandleFill;
            double r = mode == _hoverMode || mode == _dragMode ? HandleRadius + 1.0 : HandleRadius;
            dc.DrawRectangle(fill, HandlePen, new Rect(pt.X - r, pt.Y - r, r * 2, r * 2));
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        Point pos = e.GetPosition(this);
        GetTransform(out double scale, out double originX, out double originY);

        if (e.ClickCount == 2)
        {
            // Double-click any monitor to snap output area to that monitor.
            Point world = CanvasToWorld(pos, scale, originX, originY);
            foreach (MonitorInfo mon in _monitors)
            {
                if (world.X >= mon.Bounds.X && world.X <= mon.Bounds.X + mon.Bounds.Width &&
                    world.Y >= mon.Bounds.Y && world.Y <= mon.Bounds.Y + mon.Bounds.Height)
                {
                    _outputRect = mon.Bounds;
                    OutputRectChanged?.Invoke(_outputRect);
                    InvalidateVisual();
                    return;
                }
            }
        }

        DragMode hit = HitTest(pos, scale, originX, originY);
        if (hit == DragMode.None)
        {
            return;
        }

        _dragMode = hit;
        _dragStartWorld = CanvasToWorld(pos, scale, originX, originY);
        _dragStartRect = _outputRect;
        CaptureMouse();
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        Point pos = e.GetPosition(this);
        GetTransform(out double scale, out double originX, out double originY);

        if (_dragMode == DragMode.None)
        {
            DragMode hover = HitTest(pos, scale, originX, originY);
            if (hover != _hoverMode)
            {
                _hoverMode = hover;
                Cursor = GetCursorForMode(hover);
                InvalidateVisual();
            }
            return;
        }

        Point world = CanvasToWorld(pos, scale, originX, originY);
        int dx = (int)Math.Round(world.X - _dragStartWorld.X);
        int dy = (int)Math.Round(world.Y - _dragStartWorld.Y);

        ScreenRect vd = _virtualDesktop;
        int left = _dragStartRect.X;
        int top = _dragStartRect.Y;
        int right = _dragStartRect.X + _dragStartRect.Width;
        int bottom = _dragStartRect.Y + _dragStartRect.Height;

        if (_dragMode == DragMode.Move)
        {
            int newX = Math.Clamp(_dragStartRect.X + dx, vd.X, vd.X + vd.Width - _dragStartRect.Width);
            int newY = Math.Clamp(_dragStartRect.Y + dy, vd.Y, vd.Y + vd.Height - _dragStartRect.Height);

            // Soft snap to monitor edges unless Alt is held.
            if (!Keyboard.IsKeyDown(Key.LeftAlt) && !Keyboard.IsKeyDown(Key.RightAlt))
            {
                foreach (MonitorInfo mon in _monitors)
                {
                    if (Math.Abs(newX - mon.Bounds.X) <= EdgeSnapThresholdPx) newX = mon.Bounds.X;
                    else if (Math.Abs((newX + _dragStartRect.Width) - (mon.Bounds.X + mon.Bounds.Width)) <= EdgeSnapThresholdPx)
                        newX = mon.Bounds.X + mon.Bounds.Width - _dragStartRect.Width;

                    if (Math.Abs(newY - mon.Bounds.Y) <= EdgeSnapThresholdPx) newY = mon.Bounds.Y;
                    else if (Math.Abs((newY + _dragStartRect.Height) - (mon.Bounds.Y + mon.Bounds.Height)) <= EdgeSnapThresholdPx)
                        newY = mon.Bounds.Y + mon.Bounds.Height - _dragStartRect.Height;
                }
            }

            _outputRect = new ScreenRect(newX, newY, _dragStartRect.Width, _dragStartRect.Height);
        }
        else
        {
            if (_dragMode is DragMode.ResizeNW or DragMode.ResizeW or DragMode.ResizeSW)
            {
                left = Math.Clamp(_dragStartRect.X + dx, vd.X, right - MinOutputSizePx);
            }
            if (_dragMode is DragMode.ResizeNE or DragMode.ResizeE or DragMode.ResizeSE)
            {
                right = Math.Clamp(right + dx, left + MinOutputSizePx, vd.X + vd.Width);
            }
            if (_dragMode is DragMode.ResizeNW or DragMode.ResizeN or DragMode.ResizeNE)
            {
                top = Math.Clamp(_dragStartRect.Y + dy, vd.Y, bottom - MinOutputSizePx);
            }
            if (_dragMode is DragMode.ResizeSW or DragMode.ResizeS or DragMode.ResizeSE)
            {
                bottom = Math.Clamp(bottom + dy, top + MinOutputSizePx, vd.Y + vd.Height);
            }

            _outputRect = new ScreenRect(left, top, right - left, bottom - top);
        }

        OutputRectChanged?.Invoke(_outputRect);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragMode != DragMode.None)
        {
            _dragMode = DragMode.None;
            ReleaseMouseCapture();
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_dragMode == DragMode.None && _hoverMode != DragMode.None)
        {
            _hoverMode = DragMode.None;
            Cursor = Cursors.Arrow;
            InvalidateVisual();
        }
    }

    private DragMode HitTest(Point canvasPos, double scale, double originX, double originY)
    {
        Rect outRect = WorldToCanvasRect(_outputRect, scale, originX, originY);

        foreach ((DragMode mode, Point handlePt) in GetHandlePoints(outRect))
        {
            if ((canvasPos - handlePt).Length <= HandleHitRadius)
            {
                return mode;
            }
        }

        if (outRect.Contains(canvasPos))
        {
            return DragMode.Move;
        }

        return DragMode.None;
    }

    private static (DragMode Mode, Point Pt)[] GetHandlePoints(Rect r) =>
    [
        (DragMode.ResizeNW, new Point(r.Left, r.Top)),
        (DragMode.ResizeNE, new Point(r.Right, r.Top)),
        (DragMode.ResizeSE, new Point(r.Right, r.Bottom)),
        (DragMode.ResizeSW, new Point(r.Left, r.Bottom)),
        (DragMode.ResizeN, new Point(r.Left + r.Width * 0.5, r.Top)),
        (DragMode.ResizeE, new Point(r.Right, r.Top + r.Height * 0.5)),
        (DragMode.ResizeS, new Point(r.Left + r.Width * 0.5, r.Bottom)),
        (DragMode.ResizeW, new Point(r.Left, r.Top + r.Height * 0.5)),
    ];

    private static Cursor GetCursorForMode(DragMode mode) => mode switch
    {
        DragMode.Move => Cursors.SizeAll,
        DragMode.ResizeNW or DragMode.ResizeSE => Cursors.SizeNWSE,
        DragMode.ResizeNE or DragMode.ResizeSW => Cursors.SizeNESW,
        DragMode.ResizeN or DragMode.ResizeS => Cursors.SizeNS,
        DragMode.ResizeE or DragMode.ResizeW => Cursors.SizeWE,
        _ => Cursors.Arrow,
    };

    private void GetTransform(out double scale, out double originX, out double originY)
    {
        double availW = Math.Max(1.0, ActualWidth - PaddingPx * 2.0);
        double availH = Math.Max(1.0, ActualHeight - PaddingPx * 2.0);
        scale = Math.Min(availW / _virtualDesktop.Width, availH / _virtualDesktop.Height);
        originX = (ActualWidth - _virtualDesktop.Width * scale) * 0.5 - _virtualDesktop.X * scale;
        originY = (ActualHeight - _virtualDesktop.Height * scale) * 0.5 - _virtualDesktop.Y * scale;
    }

    private static Rect WorldToCanvasRect(ScreenRect rect, double scale, double originX, double originY)
    {
        return new Rect(
            originX + rect.X * scale,
            originY + rect.Y * scale,
            Math.Max(1.0, rect.Width * scale),
            Math.Max(1.0, rect.Height * scale));
    }

    private static Point CanvasToWorld(Point canvasPt, double scale, double originX, double originY)
    {
        return new Point((canvasPt.X - originX) / scale, (canvasPt.Y - originY) / scale);
    }

    private static FormattedText MakeText(string text, double size, Brush brush, Typeface typeface, double dpi)
    {
        return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, brush, dpi);
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private enum DragMode
    {
        None,
        Move,
        ResizeNW,
        ResizeN,
        ResizeNE,
        ResizeE,
        ResizeSE,
        ResizeS,
        ResizeSW,
        ResizeW,
    }
}

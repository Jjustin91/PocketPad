using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using OsuTouchpad.Receiver;

namespace OsuTouchpad.Settings.Controls;

/// <summary>
/// Interactive OpenTabletDriver-style Phone/Tablet (Input) Area canvas.
/// Draws the phone surface at its physical mm aspect ratio with a draggable, resizable,
/// and arbitrarily rotatable active area box (0-360 deg), top-edge orientation indicator,
/// aspect-ratio lock enforcement, and live sensitivity readout.
/// </summary>
public sealed class PhoneAreaCanvas : FrameworkElement
{
    private const double PadX = 28.0;
    private const double PadTop = 38.0;
    private const double PadBottom = 26.0;
    private const double HandleRadius = 5.0;
    private const double HandleHitRadius = 11.0;
    private const double RotateStemPx = 24.0;
    private const double MinAreaMm = 8.0;

    private static readonly Brush CanvasBg = Freeze(new SolidColorBrush(Color.FromRgb(11, 14, 20)));
    private static readonly Pen CanvasBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(38, 45, 63)), 1.0));
    private static readonly Brush PhoneFill = Freeze(new SolidColorBrush(Color.FromRgb(20, 25, 37)));
    private static readonly Pen PhoneBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(71, 85, 105)), 1.6));
    private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(40, 148, 163, 184)), 0.75));
    private static readonly Brush AreaFill = Freeze(new SolidColorBrush(Color.FromArgb(72, 59, 130, 246)));
    private static readonly Pen AreaBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(96, 165, 250)), 2.0));
    private static readonly Pen TopEdgePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(236, 72, 153)), 3.2));
    private static readonly Brush TopArrowBrush = Freeze(new SolidColorBrush(Color.FromRgb(236, 72, 153)));
    private static readonly Pen RotateStemPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(236, 72, 153)), 1.5));
    private static readonly Brush HandleFill = Freeze(new SolidColorBrush(Color.FromRgb(248, 250, 252)));
    private static readonly Brush HandleHoverFill = Freeze(new SolidColorBrush(Color.FromRgb(244, 114, 182)));
    private static readonly Pen HandlePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(96, 165, 250)), 1.5));
    private static readonly Pen RotateHandlePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(236, 72, 153)), 1.8));
    private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(148, 163, 184)));
    private static readonly Brush PrimaryTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(248, 250, 252)));
    private static readonly Brush SubTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(203, 213, 225)));
    private static readonly Typeface UiTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface SubtleTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private double _phoneW = 155.0;
    private double _phoneH = 70.0;
    private double _areaW = 155.0;
    private double _areaH = 70.0;
    private double _centerX = 77.5;
    private double _centerY = 35.0;
    private double _rotationDeg;
    private bool _lockAspect;
    private double _targetAspect = 16.0 / 9.0;
    private bool _showPercent;
    private double _targetWidthPx = 1920.0;
    private double _targetHeightPx = 1080.0;

    private DragMode _dragMode = DragMode.None;
    private DragMode _hoverMode = DragMode.None;
    private Point _dragStartMm;
    private double _dragStartCenterX;
    private double _dragStartCenterY;
    private double _dragStartW;
    private double _dragStartH;
    private double _dragStartRot;
    private Point _resizeAnchorMm;

    public PhoneAreaCanvas()
    {
        ClipToBounds = true;
    }

    /// <summary>
    /// Fires whenever the user drags, resizes, or rotates the area:
    /// (widthMm, heightMm, centerXMm, centerYMm, rotationDegrees).
    /// </summary>
    public event Action<double, double, double, double, double>? AreaChanged;

    public void SetState(
        double phoneWidthMm,
        double phoneHeightMm,
        double widthMm,
        double heightMm,
        double centerXMm,
        double centerYMm,
        double rotationDegrees,
        bool lockAspectRatio,
        double targetWidthPx,
        double targetHeightPx,
        bool showPercent)
    {
        _phoneW = Math.Max(10.0, phoneWidthMm);
        _phoneH = Math.Max(10.0, phoneHeightMm);
        _areaW = Math.Max(MinAreaMm, widthMm);
        _areaH = Math.Max(MinAreaMm, heightMm);
        _centerX = centerXMm;
        _centerY = centerYMm;
        _rotationDeg = AreaMapper.NormalizeAngleDegrees(rotationDegrees);
        _lockAspect = lockAspectRatio;
        _targetWidthPx = Math.Max(1.0, targetWidthPx);
        _targetHeightPx = Math.Max(1.0, targetHeightPx);
        _targetAspect = _targetWidthPx / _targetHeightPx;
        _showPercent = showPercent;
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

        GetTransform(out double scale, out double phoneLeft, out double phoneTop);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Draw phone physical surface.
        Rect phoneRect = new(phoneLeft, phoneTop, _phoneW * scale, _phoneH * scale);
        dc.DrawRoundedRectangle(PhoneFill, PhoneBorderPen, phoneRect, 12, 12);

        // Draw subtle 10 mm grid clipped to phone surface.
        dc.PushClip(new RectangleGeometry(phoneRect, 12, 12));
        for (double gx = 10.0; gx < _phoneW; gx += 10.0)
        {
            double x = phoneLeft + gx * scale;
            dc.DrawLine(GridPen, new Point(x, phoneRect.Top), new Point(x, phoneRect.Bottom));
        }
        for (double gy = 10.0; gy < _phoneH; gy += 10.0)
        {
            double y = phoneTop + gy * scale;
            dc.DrawLine(GridPen, new Point(phoneRect.Left, y), new Point(phoneRect.Right, y));
        }
        dc.Pop();

        // Phone surface dimensions label in bottom-left corner of canvas.
        string phoneLabel = string.Create(
            CultureInfo.InvariantCulture,
            $"Phone surface: {_phoneW:F1} × {_phoneH:F1} mm  (drag to move, corners to resize, pink knob to rotate)");
        var ftPhone = MakeText(phoneLabel, 10.5, LabelBrush, SubtleTypeface, dpi);
        dc.DrawText(ftPhone, new Point(10, h - ftPhone.Height - 5));

        // Draw rotated active area rectangle + top orientation indicator + rotation stem.
        Point centerCanvas = MmToCanvas(_centerX, _centerY, scale, phoneLeft, phoneTop);
        double boxWpx = _areaW * scale;
        double boxHpx = _areaH * scale;

        dc.PushTransform(new RotateTransform(_rotationDeg, centerCanvas.X, centerCanvas.Y));

        Rect localBox = new(centerCanvas.X - boxWpx * 0.5, centerCanvas.Y - boxHpx * 0.5, boxWpx, boxHpx);
        dc.DrawRectangle(AreaFill, AreaBorderPen, localBox);

        // Bright pink TOP edge + small upward chevron so orientation is obvious at any angle.
        dc.DrawLine(TopEdgePen, new Point(localBox.Left + 1, localBox.Top), new Point(localBox.Right - 1, localBox.Top));
        Point topMid = new(centerCanvas.X, localBox.Top);
        var arrowGeo = new StreamGeometry();
        using (StreamGeometryContext ctx = arrowGeo.Open())
        {
            ctx.BeginFigure(new Point(topMid.X, topMid.Y + 3), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(topMid.X - 5, topMid.Y + 10), true, false);
            ctx.LineTo(new Point(topMid.X + 5, topMid.Y + 10), true, false);
        }
        arrowGeo.Freeze();
        dc.DrawGeometry(TopArrowBrush, null, arrowGeo);

        // Stem from top edge up to the circular rotation knob.
        Point rotKnobLocal = new(centerCanvas.X, localBox.Top - RotateStemPx);
        dc.DrawLine(RotateStemPen, topMid, rotKnobLocal);

        dc.Pop();

        // Center crosshair dot.
        dc.DrawEllipse(PrimaryTextBrush, null, centerCanvas, 2.5, 2.5);

        // Unrotated crisp readout centered over the active area.
        string primaryReadout = _showPercent
            ? string.Create(CultureInfo.InvariantCulture, $"{(_areaW / _phoneW) * 100.0:F1}% × {(_areaH / _phoneH) * 100.0:F1}%")
            : string.Create(CultureInfo.InvariantCulture, $"{_areaW:F1} × {_areaH:F1} mm");
        double pxPerMm = _targetWidthPx / _areaW;
        string secondaryReadout = _rotationDeg > 0.05
            ? string.Create(CultureInfo.InvariantCulture, $"{_rotationDeg:F1}° · {pxPerMm:F1} px/mm")
            : string.Create(CultureInfo.InvariantCulture, $"{pxPerMm:F1} px/mm");

        var ftMain = MakeText(primaryReadout, 12.0, PrimaryTextBrush, UiTypeface, dpi);
        var ftSub = MakeText(secondaryReadout, 10.5, SubTextBrush, SubtleTypeface, dpi);

        if (boxWpx > 56 && boxHpx > 34)
        {
            dc.DrawText(ftMain, new Point(centerCanvas.X - ftMain.Width * 0.5, centerCanvas.Y - ftMain.Height - 4));
            dc.DrawText(ftSub, new Point(centerCanvas.X - ftSub.Width * 0.5, centerCanvas.Y + 5));
        }

        // Draw 8 rotated resize handles + 1 circular rotation handle in canvas coordinates.
        foreach ((DragMode mode, Point pt) in GetCanvasHandlePoints(scale, phoneLeft, phoneTop))
        {
            bool active = mode == _hoverMode || mode == _dragMode;
            Brush fill = active ? HandleHoverFill : HandleFill;
            double r = active ? HandleRadius + 1.2 : HandleRadius;

            if (mode == DragMode.Rotate)
            {
                dc.DrawEllipse(fill, RotateHandlePen, pt, r + 1.0, r + 1.0);
            }
            else
            {
                dc.DrawRectangle(fill, HandlePen, new Rect(pt.X - r, pt.Y - r, r * 2, r * 2));
            }
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        Point pos = e.GetPosition(this);
        GetTransform(out double scale, out double phoneLeft, out double phoneTop);

        DragMode hit = HitTest(pos, scale, phoneLeft, phoneTop);
        if (hit == DragMode.None)
        {
            return;
        }

        _dragMode = hit;
        _dragStartMm = CanvasToMm(pos, scale, phoneLeft, phoneTop);
        _dragStartCenterX = _centerX;
        _dragStartCenterY = _centerY;
        _dragStartW = _areaW;
        _dragStartH = _areaH;
        _dragStartRot = _rotationDeg;

        // Compute the opposite anchor point in phone mm so resizing keeps the opposite edge/corner pinned.
        (double anchorLocalX, double anchorLocalY) = GetOppositeAnchorLocal(hit, _areaW, _areaH);
        _resizeAnchorMm = LocalToMm(anchorLocalX, anchorLocalY, _centerX, _centerY, _rotationDeg);

        CaptureMouse();
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        Point pos = e.GetPosition(this);
        GetTransform(out double scale, out double phoneLeft, out double phoneTop);

        if (_dragMode == DragMode.None)
        {
            DragMode hover = HitTest(pos, scale, phoneLeft, phoneTop);
            if (hover != _hoverMode)
            {
                _hoverMode = hover;
                Cursor = GetCursorForMode(hover);
                InvalidateVisual();
            }
            return;
        }

        Point curMm = CanvasToMm(pos, scale, phoneLeft, phoneTop);
        bool shiftHeld = Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift);
        bool altHeld = Keyboard.IsKeyDown(Key.LeftAlt) || Keyboard.IsKeyDown(Key.RightAlt);

        if (_dragMode == DragMode.Move)
        {
            double newCx = _dragStartCenterX + (curMm.X - _dragStartMm.X);
            double newCy = _dragStartCenterY + (curMm.Y - _dragStartMm.Y);

            // Keep center within phone surface bounds.
            newCx = Math.Clamp(newCx, 0.0, _phoneW);
            newCy = Math.Clamp(newCy, 0.0, _phoneH);

            // Soft snap to phone center unless Alt is held (stronger snap with Shift).
            double snapTol = shiftHeld ? 6.0 : (altHeld ? 0.0 : 1.5);
            if (Math.Abs(newCx - _phoneW * 0.5) <= snapTol) newCx = _phoneW * 0.5;
            if (Math.Abs(newCy - _phoneH * 0.5) <= snapTol) newCy = _phoneH * 0.5;

            _centerX = newCx;
            _centerY = newCy;
        }
        else if (_dragMode == DragMode.Rotate)
        {
            double dx = curMm.X - _centerX;
            double dy = curMm.Y - _centerY;
            if (dx * dx + dy * dy > 1e-4)
            {
                double rawDeg = Math.Atan2(dy, dx) * (180.0 / Math.PI) + 90.0;
                double norm = AreaMapper.NormalizeAngleDegrees(rawDeg);

                if (shiftHeld)
                {
                    norm = AreaMapper.NormalizeAngleDegrees(Math.Round(norm / 15.0) * 15.0);
                }
                else if (!altHeld)
                {
                    // Gentle snap to cardinal angles (0, 90, 180, 270).
                    foreach (double cardinal in new[] { 0.0, 90.0, 180.0, 270.0, 360.0 })
                    {
                        if (Math.Abs(norm - cardinal) <= 2.0)
                        {
                            norm = AreaMapper.NormalizeAngleDegrees(cardinal);
                            break;
                        }
                    }
                }

                _rotationDeg = Math.Round(norm, 1);
            }
        }
        else
        {
            ApplyRotatedResize(curMm);
        }

        AreaChanged?.Invoke(_areaW, _areaH, _centerX, _centerY, _rotationDeg);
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

    private void ApplyRotatedResize(Point curMm)
    {
        double rad = _dragStartRot * (Math.PI / 180.0);
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);

        // Express mouse vector from the anchored opposite corner/edge in the box's rotated local frame.
        double dx = curMm.X - _resizeAnchorMm.X;
        double dy = curMm.Y - _resizeAnchorMm.Y;
        double dlx = dx * cos + dy * sin;
        double dly = -dx * sin + dy * cos;

        double maxDim = Math.Max(_phoneW, _phoneH) * 1.5;

        double signX = _dragMode switch
        {
            DragMode.ResizeNW or DragMode.ResizeW or DragMode.ResizeSW => -1.0,
            DragMode.ResizeNE or DragMode.ResizeE or DragMode.ResizeSE => 1.0,
            _ => 0.0,
        };

        double signY = _dragMode switch
        {
            DragMode.ResizeNW or DragMode.ResizeN or DragMode.ResizeNE => -1.0,
            DragMode.ResizeSW or DragMode.ResizeS or DragMode.ResizeSE => 1.0,
            _ => 0.0,
        };

        double newW = _dragStartW;
        double newH = _dragStartH;

        if (signX != 0.0)
        {
            newW = Math.Clamp(signX * dlx, MinAreaMm, maxDim);
        }
        if (signY != 0.0)
        {
            newH = Math.Clamp(signY * dly, MinAreaMm, maxDim);
        }

        if (_lockAspect && _targetAspect > 0.0)
        {
            if (signX != 0.0 && signY == 0.0)
            {
                newH = Math.Clamp(newW / _targetAspect, MinAreaMm, maxDim);
                newW = newH * _targetAspect;
            }
            else if (signY != 0.0 && signX == 0.0)
            {
                newW = Math.Clamp(newH * _targetAspect, MinAreaMm, maxDim);
                newH = newW / _targetAspect;
            }
            else if (signX != 0.0 && signY != 0.0)
            {
                // Corner drag: follow whichever axis has the larger relative stretch from drag start.
                double relW = Math.Abs(newW - _dragStartW) / Math.Max(1.0, _dragStartW);
                double relH = Math.Abs(newH - _dragStartH) / Math.Max(1.0, _dragStartH);
                if (relW >= relH)
                {
                    newH = Math.Clamp(newW / _targetAspect, MinAreaMm, maxDim);
                    newW = newH * _targetAspect;
                }
                else
                {
                    newW = Math.Clamp(newH * _targetAspect, MinAreaMm, maxDim);
                    newH = newW / _targetAspect;
                }
            }
        }

        // Recompute center from the pinned anchor point.
        double offsetLocalX = signX * newW * 0.5;
        double offsetLocalY = signY * newH * 0.5;
        Point newCenter = LocalToMm(offsetLocalX, offsetLocalY, _resizeAnchorMm.X, _resizeAnchorMm.Y, _dragStartRot);

        _areaW = newW;
        _areaH = newH;
        _centerX = newCenter.X;
        _centerY = newCenter.Y;
    }

    private DragMode HitTest(Point canvasPos, double scale, double phoneLeft, double phoneTop)
    {
        foreach ((DragMode mode, Point handlePt) in GetCanvasHandlePoints(scale, phoneLeft, phoneTop))
        {
            if ((canvasPos - handlePt).Length <= HandleHitRadius)
            {
                return mode;
            }
        }

        // Check inside rotated active area rectangle.
        Point mm = CanvasToMm(canvasPos, scale, phoneLeft, phoneTop);
        Point local = MmToLocal(mm.X, mm.Y, _centerX, _centerY, _rotationDeg);
        if (Math.Abs(local.X) <= _areaW * 0.5 && Math.Abs(local.Y) <= _areaH * 0.5)
        {
            return DragMode.Move;
        }

        return DragMode.None;
    }

    private (DragMode Mode, Point Pt)[] GetCanvasHandlePoints(double scale, double phoneLeft, double phoneTop)
    {
        double hw = _areaW * 0.5;
        double hh = _areaH * 0.5;
        double rotOffsetMm = hh + RotateStemPx / scale;

        return
        [
            (DragMode.Rotate, LocalToCanvas(0, -rotOffsetMm, scale, phoneLeft, phoneTop)),
            (DragMode.ResizeNW, LocalToCanvas(-hw, -hh, scale, phoneLeft, phoneTop)),
            (DragMode.ResizeNE, LocalToCanvas(hw, -hh, scale, phoneLeft, phoneTop)),
            (DragMode.ResizeSE, LocalToCanvas(hw, hh, scale, phoneLeft, phoneTop)),
            (DragMode.ResizeSW, LocalToCanvas(-hw, hh, scale, phoneLeft, phoneTop)),
            (DragMode.ResizeN, LocalToCanvas(0, -hh, scale, phoneLeft, phoneTop)),
            (DragMode.ResizeE, LocalToCanvas(hw, 0, scale, phoneLeft, phoneTop)),
            (DragMode.ResizeS, LocalToCanvas(0, hh, scale, phoneLeft, phoneTop)),
            (DragMode.ResizeW, LocalToCanvas(-hw, 0, scale, phoneLeft, phoneTop)),
        ];
    }

    private static (double LocalX, double LocalY) GetOppositeAnchorLocal(DragMode mode, double w, double h) => mode switch
    {
        DragMode.ResizeNW => (w * 0.5, h * 0.5),
        DragMode.ResizeNE => (-w * 0.5, h * 0.5),
        DragMode.ResizeSE => (-w * 0.5, -h * 0.5),
        DragMode.ResizeSW => (w * 0.5, -h * 0.5),
        DragMode.ResizeN => (0.0, h * 0.5),
        DragMode.ResizeS => (0.0, -h * 0.5),
        DragMode.ResizeE => (-w * 0.5, 0.0),
        DragMode.ResizeW => (w * 0.5, 0.0),
        _ => (0.0, 0.0),
    };

    private static Cursor GetCursorForMode(DragMode mode) => mode switch
    {
        DragMode.Move => Cursors.SizeAll,
        DragMode.Rotate => Cursors.Hand,
        DragMode.ResizeNW or DragMode.ResizeSE or DragMode.ResizeNE or DragMode.ResizeSW
            or DragMode.ResizeN or DragMode.ResizeS or DragMode.ResizeE or DragMode.ResizeW => Cursors.Cross,
        _ => Cursors.Arrow,
    };

    private void GetTransform(out double scale, out double phoneLeft, out double phoneTop)
    {
        double availW = Math.Max(1.0, ActualWidth - PadX * 2.0);
        double availH = Math.Max(1.0, ActualHeight - PadTop - PadBottom);
        scale = Math.Min(availW / _phoneW, availH / _phoneH);
        phoneLeft = (ActualWidth - _phoneW * scale) * 0.5;
        phoneTop = PadTop + (availH - _phoneH * scale) * 0.5;
    }

    private Point LocalToCanvas(double lx, double ly, double scale, double phoneLeft, double phoneTop)
    {
        Point mm = LocalToMm(lx, ly, _centerX, _centerY, _rotationDeg);
        return MmToCanvas(mm.X, mm.Y, scale, phoneLeft, phoneTop);
    }

    private static Point LocalToMm(double lx, double ly, double cx, double cy, double rotDeg)
    {
        double rad = rotDeg * (Math.PI / 180.0);
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        return new Point(cx + lx * cos - ly * sin, cy + lx * sin + ly * cos);
    }

    private static Point MmToLocal(double mx, double my, double cx, double cy, double rotDeg)
    {
        double rad = rotDeg * (Math.PI / 180.0);
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double dx = mx - cx;
        double dy = my - cy;
        return new Point(dx * cos + dy * sin, -dx * sin + dy * cos);
    }

    private static Point MmToCanvas(double mx, double my, double phoneLeftScale, double phoneLeft, double phoneTop)
    {
        return new Point(phoneLeft + mx * phoneLeftScale, phoneTop + my * phoneLeftScale);
    }

    private static Point CanvasToMm(Point pt, double scale, double phoneLeft, double phoneTop)
    {
        return new Point((pt.X - phoneLeft) / scale, (pt.Y - phoneTop) / scale);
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
        Rotate,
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

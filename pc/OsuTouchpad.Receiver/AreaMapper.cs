namespace OsuTouchpad.Receiver;

public readonly record struct AreaMappingOptions(
    double SrcX = 0.0,
    double SrcY = 0.0,
    double SrcW = 1.0,
    double SrcH = 1.0,
    bool LockAspectRatio = false,
    double? PhoneAspectRatio = null,
    double RotationDegrees = 0.0,
    bool InvertX = false,
    bool InvertY = false,
    bool UseMm = false,
    double PhoneWidthMm = 155.0,
    double PhoneHeightMm = 70.0,
    double WidthMm = 155.0,
    double HeightMm = 70.0,
    double CenterXMm = 77.5,
    double CenterYMm = 35.0)
{
    public AreaMappingOptions() : this(0.0, 0.0, 1.0, 1.0) { }
}

/// <summary>
/// Maps normalized phone touch coordinates (0..1) into PC virtual-desktop pixel coordinates.
/// Supports OpenTabletDriver-style physical mm area (Center X/Y, Width/Height), normalized 0..1
/// sub-areas, aspect-ratio locking, arbitrary clockwise rotation (0..360 deg), and axis inversion.
/// Precomputes affine terms so Map() performs zero trig calls and zero heap allocations per packet.
/// </summary>
public sealed class AreaMapper
{
    private readonly double _phoneW;
    private readonly double _phoneH;
    private readonly double _centerX;
    private readonly double _centerY;
    private readonly double _effWidth;
    private readonly double _effHeight;
    private readonly double _invWidth;
    private readonly double _invHeight;
    private readonly double _cos;
    private readonly double _sin;
    private readonly double _rotationDegrees;
    private readonly bool _invertX;
    private readonly bool _invertY;
    private readonly bool _useMm;
    private readonly ScreenRect _targetRect;

    public AreaMapper(
        AreaMappingOptions options,
        ScreenRect targetRect,
        double? defaultPhoneAspectRatio = null)
    {
        if (targetRect.Width <= 0 || targetRect.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetRect), "Target rect width and height must be positive.");
        }

        if (!double.IsFinite(options.RotationDegrees))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.RotationDegrees, "Rotation must be a finite number of degrees.");
        }

        if (options.PhoneAspectRatio is not null &&
            (!double.IsFinite(options.PhoneAspectRatio.Value) || options.PhoneAspectRatio.Value <= 0.0))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.PhoneAspectRatio, "PhoneAspectRatio must be positive when specified.");
        }

        double targetAspect = (double)targetRect.Width / targetRect.Height;
        double normalizedRot = NormalizeAngleDegrees(options.RotationDegrees);

        double phoneW;
        double phoneH;
        double centerX;
        double centerY;
        double areaW;
        double areaH;

        if (options.UseMm)
        {
            if (!double.IsFinite(options.PhoneWidthMm) || options.PhoneWidthMm <= 0.0 ||
                !double.IsFinite(options.PhoneHeightMm) || options.PhoneHeightMm <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "PhoneWidthMm and PhoneHeightMm must be positive.");
            }

            if (!double.IsFinite(options.WidthMm) || options.WidthMm <= 0.0 ||
                !double.IsFinite(options.HeightMm) || options.HeightMm <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "WidthMm and HeightMm must be positive.");
            }

            if (!double.IsFinite(options.CenterXMm) || !double.IsFinite(options.CenterYMm))
            {
                throw new ArgumentOutOfRangeException(nameof(options), "CenterXMm and CenterYMm must be finite.");
            }

            phoneW = options.PhoneWidthMm;
            phoneH = options.PhoneHeightMm;
            centerX = options.CenterXMm;
            centerY = options.CenterYMm;
            areaW = options.WidthMm;
            areaH = options.HeightMm;
        }
        else
        {
            if (!double.IsFinite(options.SrcW) || options.SrcW <= 0.0 ||
                !double.IsFinite(options.SrcH) || options.SrcH <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "Source width and height must be positive.");
            }

            double srcX = Math.Clamp(options.SrcX, 0.0, 1.0);
            double srcY = Math.Clamp(options.SrcY, 0.0, 1.0);
            double srcW = Math.Clamp(options.SrcW, 1e-6, 1.0 - srcX > 1e-6 ? 1.0 - srcX : 1.0);
            double srcH = Math.Clamp(options.SrcH, 1e-6, 1.0 - srcY > 1e-6 ? 1.0 - srcY : 1.0);

            if (srcX + srcW > 1.0)
            {
                srcX = Math.Max(0.0, 1.0 - srcW);
            }

            if (srcY + srcH > 1.0)
            {
                srcY = Math.Max(0.0, 1.0 - srcH);
            }

            // Use physical aspect ratio in normalized mode so lockAspectRatio and arbitrary rotation
            // remain physically isotropic (circles on phone map to circles on screen).
            double phoneAspect = options.PhoneAspectRatio
                ?? (defaultPhoneAspectRatio is > 0.0 ? defaultPhoneAspectRatio.Value : targetAspect);

            phoneW = phoneAspect;
            phoneH = 1.0;
            centerX = (srcX + srcW * 0.5) * phoneW;
            centerY = (srcY + srcH * 0.5) * phoneH;

            // In normalized mode, srcW/srcH specify the unrotated box extents; if rotated 90/270 deg,
            // map local width/height cleanly onto the phone extents.
            areaW = srcW * phoneW;
            areaH = srcH * phoneH;
        }

        if (options.LockAspectRatio)
        {
            double currentAspect = areaW / areaH;
            if (currentAspect > targetAspect)
            {
                areaW = areaH * targetAspect;
            }
            else if (currentAspect < targetAspect)
            {
                areaH = areaW / targetAspect;
            }
        }

        double radians = normalizedRot * (Math.PI / 180.0);
        // Exact snap for cardinal angles avoids tiny trig drift (e.g. cos(90deg) == 6.12e-17).
        double cos;
        double sin;
        if (Math.Abs(normalizedRot) < 1e-9 || Math.Abs(normalizedRot - 360.0) < 1e-9)
        {
            cos = 1.0;
            sin = 0.0;
        }
        else if (Math.Abs(normalizedRot - 90.0) < 1e-9)
        {
            cos = 0.0;
            sin = 1.0;
        }
        else if (Math.Abs(normalizedRot - 180.0) < 1e-9)
        {
            cos = -1.0;
            sin = 0.0;
        }
        else if (Math.Abs(normalizedRot - 270.0) < 1e-9)
        {
            cos = 0.0;
            sin = -1.0;
        }
        else
        {
            cos = Math.Cos(radians);
            sin = Math.Sin(radians);
        }

        _phoneW = phoneW;
        _phoneH = phoneH;
        _centerX = centerX;
        _centerY = centerY;
        _effWidth = areaW;
        _effHeight = areaH;
        _invWidth = 1.0 / areaW;
        _invHeight = 1.0 / areaH;
        _cos = cos;
        _sin = sin;
        _rotationDegrees = normalizedRot;
        _invertX = options.InvertX;
        _invertY = options.InvertY;
        _useMm = options.UseMm;
        _targetRect = targetRect;
    }

    public bool UseMm => _useMm;
    public double PhoneWidth => _phoneW;
    public double PhoneHeight => _phoneH;
    public double CenterX => _centerX;
    public double CenterY => _centerY;
    public double EffectiveWidth => _effWidth;
    public double EffectiveHeight => _effHeight;

    // Effective normalized bounds (exact at 0/180 deg; axis-aligned equivalent centered around CenterX/Y).
    public double EffectiveSrcX => (_centerX - _effWidth * 0.5) / _phoneW;
    public double EffectiveSrcY => (_centerY - _effHeight * 0.5) / _phoneH;
    public double EffectiveSrcW => _effWidth / _phoneW;
    public double EffectiveSrcH => _effHeight / _phoneH;

    public double RotationDegrees => _rotationDegrees;
    public bool InvertX => _invertX;
    public bool InvertY => _invertY;
    public ScreenRect TargetRect => _targetRect;

    public static double NormalizeAngleDegrees(double degrees)
    {
        double mod = degrees % 360.0;
        if (mod < 0.0)
        {
            mod += 360.0;
        }

        return Math.Abs(mod - 360.0) < 1e-9 ? 0.0 : mod;
    }

    /// <summary>
    /// Computes the centered 4:3 osu! playfield rect (512x384 scaled to 80% of the limiting
    /// monitor dimension, i.e., min(width/640, height/480)) inside the given monitor bounds.
    /// </summary>
    public static ScreenRect ComputeOsuPlayfieldRect(ScreenRect monitor)
    {
        if (monitor.Width <= 0 || monitor.Height <= 0)
        {
            return monitor;
        }

        double scale = Math.Min(monitor.Width / 640.0, monitor.Height / 480.0);
        int width = Math.Max(1, (int)Math.Round(512.0 * scale));
        int height = Math.Max(1, (int)Math.Round(384.0 * scale));
        int x = monitor.X + (monitor.Width - width) / 2;
        int y = monitor.Y + (monitor.Height - height) / 2;

        return new ScreenRect(x, y, width, height);
    }

    /// <summary>
    /// Maps normalized phone coordinates (0..1) to target PC virtual-desktop pixel coordinates
    /// using OpenTabletDriver's rotated-area projection (area rotated clockwise by RotationDegrees).
    /// Touches outside the active box clamp cleanly to its edges. Zero allocations.
    /// </summary>
    public void Map(double rawX, double rawY, out double pixelX, out double pixelY)
    {
        double dx = rawX * _phoneW - _centerX;
        double dy = rawY * _phoneH - _centerY;

        // Project onto the active area's local axes (rotated clockwise by RotationDegrees on the phone).
        double lx = dx * _cos + dy * _sin;
        double ly = -dx * _sin + dy * _cos;

        double u = Math.Clamp(lx * _invWidth + 0.5, 0.0, 1.0);
        double v = Math.Clamp(ly * _invHeight + 0.5, 0.0, 1.0);

        if (_invertX)
        {
            u = 1.0 - u;
        }

        if (_invertY)
        {
            v = 1.0 - v;
        }

        pixelX = _targetRect.X + u * Math.Max(0, _targetRect.Width - 1);
        pixelY = _targetRect.Y + v * Math.Max(0, _targetRect.Height - 1);
    }
}

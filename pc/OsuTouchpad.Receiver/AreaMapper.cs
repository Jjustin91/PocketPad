namespace OsuTouchpad.Receiver;

public readonly record struct AreaMappingOptions(
    double SrcX = 0.0,
    double SrcY = 0.0,
    double SrcW = 1.0,
    double SrcH = 1.0,
    bool LockAspectRatio = false,
    double? PhoneAspectRatio = null,
    int RotationDegrees = 0,
    bool InvertX = false,
    bool InvertY = false)
{
    public AreaMappingOptions() : this(0.0, 0.0, 1.0, 1.0) { }
}

/// <summary>
/// Maps normalized phone touch coordinates (0..1) into PC virtual-desktop pixel coordinates.
/// Precomputes effective source bounds (including aspect-ratio lock) so Map() is zero-allocation.
/// </summary>
public sealed class AreaMapper
{
    private readonly double _effSrcX;
    private readonly double _effSrcY;
    private readonly double _effSrcW;
    private readonly double _effSrcH;
    private readonly int _rotationDegrees;
    private readonly bool _invertX;
    private readonly bool _invertY;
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

        if (options.SrcW <= 0.0 || options.SrcH <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Source width and height must be positive.");
        }

        if (options.RotationDegrees is not (0 or 90 or 180 or 270))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.RotationDegrees, "Rotation must be 0, 90, 180, or 270 degrees.");
        }

        if (options.PhoneAspectRatio is <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.PhoneAspectRatio, "PhoneAspectRatio must be positive when specified.");
        }

        double srcX = Math.Clamp(options.SrcX, 0.0, 1.0);
        double srcY = Math.Clamp(options.SrcY, 0.0, 1.0);
        double srcW = Math.Clamp(options.SrcW, 1e-6, 1.0 - srcX > 1e-6 ? 1.0 - srcX : 1.0);
        double srcH = Math.Clamp(options.SrcH, 1e-6, 1.0 - srcY > 1e-6 ? 1.0 - srcY : 1.0);

        // If srcX or srcY was at 1.0, pull back so the sub-area stays inside [0, 1].
        if (srcX + srcW > 1.0)
        {
            srcX = Math.Max(0.0, 1.0 - srcW);
        }

        if (srcY + srcH > 1.0)
        {
            srcY = Math.Max(0.0, 1.0 - srcH);
        }

        double effSrcX = srcX;
        double effSrcY = srcY;
        double effSrcW = srcW;
        double effSrcH = srcH;

        if (options.LockAspectRatio)
        {
            double targetAspect = (double)targetRect.Width / targetRect.Height;
            double phoneAspect = options.PhoneAspectRatio
                ?? (defaultPhoneAspectRatio is > 0.0 ? defaultPhoneAspectRatio.Value : targetAspect);

            bool isQuarterTurn = options.RotationDegrees is 90 or 270;
            if (!isQuarterTurn)
            {
                double currentAspect = (srcW / srcH) * phoneAspect;
                if (currentAspect > targetAspect)
                {
                    effSrcW = srcW * (targetAspect / currentAspect);
                    effSrcX = srcX + (srcW - effSrcW) * 0.5;
                }
                else if (currentAspect < targetAspect)
                {
                    effSrcH = srcH * (currentAspect / targetAspect);
                    effSrcY = srcY + (srcH - effSrcH) * 0.5;
                }
            }
            else
            {
                // After 90/270 deg rotation, phone Y (srcH) becomes horizontal and phone X (srcW) becomes vertical.
                double currentAspect = (srcH / srcW) / phoneAspect;
                if (currentAspect > targetAspect)
                {
                    effSrcH = srcH * (targetAspect / currentAspect);
                    effSrcY = srcY + (srcH - effSrcH) * 0.5;
                }
                else if (currentAspect < targetAspect)
                {
                    effSrcW = srcW * (currentAspect / targetAspect);
                    effSrcX = srcX + (srcW - effSrcW) * 0.5;
                }
            }
        }

        _effSrcX = effSrcX;
        _effSrcY = effSrcY;
        _effSrcW = effSrcW;
        _effSrcH = effSrcH;
        _rotationDegrees = options.RotationDegrees;
        _invertX = options.InvertX;
        _invertY = options.InvertY;
        _targetRect = targetRect;
    }

    public double EffectiveSrcX => _effSrcX;
    public double EffectiveSrcY => _effSrcY;
    public double EffectiveSrcW => _effSrcW;
    public double EffectiveSrcH => _effSrcH;
    public int RotationDegrees => _rotationDegrees;
    public bool InvertX => _invertX;
    public bool InvertY => _invertY;
    public ScreenRect TargetRect => _targetRect;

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
    /// Maps normalized phone coordinates (0..1) to target PC virtual-desktop pixel coordinates.
    /// Touches outside the effective source rect are clamped to its edge. Zero allocations.
    /// </summary>
    public void Map(double rawX, double rawY, out double pixelX, out double pixelY)
    {
        double u = Math.Clamp((rawX - _effSrcX) / _effSrcW, 0.0, 1.0);
        double v = Math.Clamp((rawY - _effSrcY) / _effSrcH, 0.0, 1.0);

        double rx;
        double ry;
        switch (_rotationDegrees)
        {
            case 90:
                rx = 1.0 - v;
                ry = u;
                break;
            case 180:
                rx = 1.0 - u;
                ry = 1.0 - v;
                break;
            case 270:
                rx = v;
                ry = 1.0 - u;
                break;
            default:
                rx = u;
                ry = v;
                break;
        }

        if (_invertX)
        {
            rx = 1.0 - rx;
        }

        if (_invertY)
        {
            ry = 1.0 - ry;
        }

        pixelX = _targetRect.X + rx * Math.Max(0, _targetRect.Width - 1);
        pixelY = _targetRect.Y + ry * Math.Max(0, _targetRect.Height - 1);
    }
}

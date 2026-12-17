namespace OsuTouchpad.Receiver;

public readonly record struct RadialDeadzoneOptions(
    bool Enabled = false,
    double RadiusPx = 0.0,
    double ReleaseSpeedPxPerSec = 1200.0)
{
    public RadialDeadzoneOptions() : this(false, 0.0, 1200.0) { }
}

/// <summary>
/// Velocity-adaptive radial deadzone ("Pinpoint Lock / Anti-Roll") for capacitive touchscreens.
///
/// - Starts locked on every touch-down. While locked, any movement inside [RadiusPx] — even
///   snappy high-frequency fingertip roll — produces zero cursor movement.
/// - Once the finger moves beyond [RadiusPx], unlocks into a smooth leash (no sudden snap).
/// - During fast swipes/flicks (speed approaching [ReleaseSpeedPxPerSec]), smoothly collapses
///   the leash radius to 0 so osu! jumps land with zero undershoot.
/// - When the finger comes to rest again, cleanly re-locks at the landed cursor position.
/// - Zero heap allocations on the hot path.
/// </summary>
public sealed class RadialDeadzoneFilter
{
    private const double TwoPi = 2.0 * Math.PI;
    private const double SpeedFilterCutoffHz = 12.0;
    private const double FallbackDtSeconds = 0.004;

    private bool _initialized;
    private bool _isLocked;
    private double _outX;
    private double _outY;
    private double _prevRawX;
    private double _prevRawY;
    private double _speedHat;
    private double _effRadiusPx;
    private uint _lastTimestampMs;

    public RadialDeadzoneFilter(RadialDeadzoneOptions options)
    {
        if (!double.IsFinite(options.RadiusPx) || options.RadiusPx < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.RadiusPx, "RadiusPx must be finite and >= 0.");
        }

        if (!double.IsFinite(options.ReleaseSpeedPxPerSec) || options.ReleaseSpeedPxPerSec < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.ReleaseSpeedPxPerSec, "ReleaseSpeedPxPerSec must be finite and >= 0.");
        }

        Options = options;
        _effRadiusPx = options.RadiusPx;
    }

    public RadialDeadzoneOptions Options { get; }

    public bool Enabled => Options.Enabled && Options.RadiusPx > 0.0;

    public bool IsLocked => _isLocked;

    public double CurrentEffectiveRadiusPx => _effRadiusPx;

    public void Reset()
    {
        _initialized = false;
        _isLocked = true;
        _outX = 0.0;
        _outY = 0.0;
        _prevRawX = 0.0;
        _prevRawY = 0.0;
        _speedHat = 0.0;
        _effRadiusPx = Options.RadiusPx;
        _lastTimestampMs = 0;
    }

    public void Filter(double x, double y, uint timestampMs, out double outX, out double outY)
    {
        if (!Enabled)
        {
            outX = x;
            outY = y;
            return;
        }

        if (!_initialized)
        {
            _initialized = true;
            _isLocked = true;
            _outX = x;
            _outY = y;
            _prevRawX = x;
            _prevRawY = y;
            _speedHat = 0.0;
            _effRadiusPx = Options.RadiusPx;
            _lastTimestampMs = timestampMs;
            outX = x;
            outY = y;
            return;
        }

        uint deltaMs = unchecked(timestampMs - _lastTimestampMs);
        double dtSeconds;
        if (deltaMs == 0 || deltaMs > 0x8000_0000u)
        {
            dtSeconds = FallbackDtSeconds;
        }
        else
        {
            _lastTimestampMs = timestampMs;
            dtSeconds = deltaMs * 0.001;
        }

        // Track smoothed input speed.
        double stepDx = x - _prevRawX;
        double stepDy = y - _prevRawY;
        _prevRawX = x;
        _prevRawY = y;

        double rawSpeed = Math.Sqrt(stepDx * stepDx + stepDy * stepDy) / dtSeconds;
        double tau = 1.0 / (TwoPi * SpeedFilterCutoffHz);
        double alphaV = dtSeconds / (dtSeconds + tau);
        _speedHat = alphaV * rawSpeed + (1.0 - alphaV) * _speedHat;

        double dx = x - _outX;
        double dy = y - _outY;
        double distSq = dx * dx + dy * dy;
        double maxR = Options.RadiusPx;

        // While pinpoint-locked, never shrink the deadzone for in-circle fingertip roll/wobble.
        if (_isLocked)
        {
            if (distSq <= maxR * maxR)
            {
                _effRadiusPx = maxR;
                outX = _outX;
                outY = _outY;
                return;
            }

            // Finger broke out of the deadzone circle -> unlock into smooth leash / flick release.
            _isLocked = false;
            _effRadiusPx = maxR;
        }

        // Unlocked: adapt leash radius based on speed (0 on fast flicks -> zero jump undershoot).
        double lowSpeed = Options.ReleaseSpeedPxPerSec * 0.15;
        double targetRadius = maxR;
        if (Options.ReleaseSpeedPxPerSec > 0.0)
        {
            double span = Math.Max(1.0, Options.ReleaseSpeedPxPerSec - lowSpeed);
            double t = Math.Clamp((_speedHat - lowSpeed) / span, 0.0, 1.0);
            double smoothStep = t * t * (3.0 - 2.0 * t);
            targetRadius = maxR * (1.0 - smoothStep);
        }

        if (targetRadius <= _effRadiusPx)
        {
            _effRadiusPx = targetRadius;
        }
        else
        {
            double growAlpha = Math.Clamp(dtSeconds * 14.0, 0.0, 1.0);
            _effRadiusPx += (targetRadius - _effRadiusPx) * growAlpha;
        }

        double r = _effRadiusPx;
        if (r <= 1e-6)
        {
            _outX = x;
            _outY = y;
        }
        else if (distSq > r * r)
        {
            double dist = Math.Sqrt(distSq);
            double pull = (dist - r) / dist;
            _outX += dx * pull;
            _outY += dy * pull;
        }

        // Re-lock once the finger has slowed to rest and deadzone radius has recovered.
        if (Options.ReleaseSpeedPxPerSec > 0.0 && _speedHat <= lowSpeed && _effRadiusPx >= maxR * 0.85)
        {
            _isLocked = true;
            _effRadiusPx = maxR;
        }

        outX = _outX;
        outY = _outY;
    }
}

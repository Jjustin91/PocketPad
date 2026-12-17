namespace OsuTouchpad.Receiver;

public readonly record struct OneEuroFilterOptions(
    bool Enabled = true,
    double MinCutoff = 1.5,
    double Beta = 0.05,
    double DCutoff = 1.0)
{
    public OneEuroFilterOptions() : this(true, 1.5, 0.05, 1.0) { }
}

/// <summary>
/// Single-axis 1€ Filter (Casiez, Roussel, Vogel 2012): speed-adaptive low-pass filter
/// that heavily smooths slow jitter while raising cutoff frequency during fast flicks.
/// Struct implementation ensures zero heap allocations on the hot path.
/// </summary>
public struct OneEuroFilter1D
{
    private const double TwoPi = 2.0 * Math.PI;

    private readonly double _minCutoff;
    private readonly double _beta;
    private readonly double _dCutoff;

    private bool _initialized;
    private double _xHat;
    private double _dxHat;

    public OneEuroFilter1D(double minCutoff = 1.5, double beta = 0.05, double dCutoff = 1.0)
    {
        if (!double.IsFinite(minCutoff) || minCutoff <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(minCutoff), minCutoff, "minCutoff must be finite and > 0.");
        }

        if (!double.IsFinite(beta) || beta < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(beta), beta, "beta must be finite and >= 0.");
        }

        if (!double.IsFinite(dCutoff) || dCutoff <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(dCutoff), dCutoff, "dCutoff must be finite and > 0.");
        }

        _minCutoff = minCutoff;
        _beta = beta;
        _dCutoff = dCutoff;
        _initialized = false;
        _xHat = 0.0;
        _dxHat = 0.0;
    }

    public bool IsInitialized => _initialized;

    public void Reset()
    {
        _initialized = false;
        _xHat = 0.0;
        _dxHat = 0.0;
    }

    public double Filter(double value, double dtSeconds)
    {
        if (!_initialized)
        {
            _initialized = true;
            _xHat = value;
            _dxHat = 0.0;
            return value;
        }

        double dt = dtSeconds > 0.0 ? dtSeconds : 0.001;

        double dx = (value - _xHat) / dt;
        double aD = ComputeAlpha(dt, _dCutoff);
        double dxHat = aD * dx + (1.0 - aD) * _dxHat;

        double cutoff = _minCutoff + _beta * Math.Abs(dxHat);
        double aX = ComputeAlpha(dt, cutoff);
        double xHat = aX * value + (1.0 - aX) * _xHat;

        _xHat = xHat;
        _dxHat = dxHat;
        return xHat;
    }

    private static double ComputeAlpha(double dtSeconds, double cutoffHz)
    {
        double tau = 1.0 / (TwoPi * cutoffHz);
        return dtSeconds / (dtSeconds + tau);
    }
}

/// <summary>
/// Per-axis 2D 1€ Filter driven by unsigned 32-bit packet timestamps (ms) rather than
/// PC arrival time. Toggleable, resettable on touch-down, and allocation-free per sample.
/// </summary>
public sealed class OneEuroFilter2D
{
    private const double FallbackDtSeconds = 0.001;

    private OneEuroFilter1D _filterX;
    private OneEuroFilter1D _filterY;
    private bool _hasTimestamp;
    private uint _lastTimestampMs;

    public OneEuroFilter2D(OneEuroFilterOptions options)
    {
        Options = options;
        _filterX = new OneEuroFilter1D(options.MinCutoff, options.Beta, options.DCutoff);
        _filterY = new OneEuroFilter1D(options.MinCutoff, options.Beta, options.DCutoff);
    }

    public OneEuroFilterOptions Options { get; }

    public bool Enabled => Options.Enabled;

    public void Reset()
    {
        _filterX.Reset();
        _filterY.Reset();
        _hasTimestamp = false;
        _lastTimestampMs = 0;
    }

    /// <summary>
    /// Filters a mapped (x, y) position using the packet's own millisecond timestamp for dt.
    /// The first sample after construction or Reset() passes through unmodified.
    /// </summary>
    public void Filter(double x, double y, uint timestampMs, out double filteredX, out double filteredY)
    {
        if (!Options.Enabled)
        {
            filteredX = x;
            filteredY = y;
            return;
        }

        if (!_hasTimestamp)
        {
            _hasTimestamp = true;
            _lastTimestampMs = timestampMs;
            filteredX = _filterX.Filter(x, FallbackDtSeconds);
            filteredY = _filterY.Filter(y, FallbackDtSeconds);
            return;
        }

        // Unsigned subtraction handles 32-bit uptimeMillis() wrap-around cleanly.
        uint deltaMs = unchecked(timestampMs - _lastTimestampMs);
        double dtSeconds;
        if (deltaMs == 0)
        {
            dtSeconds = FallbackDtSeconds;
        }
        else if (deltaMs > 0x8000_0000u)
        {
            // Out-of-order (backward) timestamp: use safe fallback dt without moving clock backward.
            dtSeconds = FallbackDtSeconds;
        }
        else
        {
            _lastTimestampMs = timestampMs;
            dtSeconds = deltaMs * 0.001;
        }

        filteredX = _filterX.Filter(x, dtSeconds);
        filteredY = _filterY.Filter(y, dtSeconds);
    }
}

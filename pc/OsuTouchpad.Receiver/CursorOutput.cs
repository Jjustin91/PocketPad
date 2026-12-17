using System.Runtime.InteropServices;

namespace OsuTouchpad.Receiver;

public readonly record struct ScreenRect(int X, int Y, int Width, int Height);

public readonly record struct MonitorInfo(
    int Index,
    string DeviceName,
    ScreenRect Bounds,
    bool IsPrimary);

public interface ICursorOutput
{
    ScreenRect PrimaryMonitor { get; }
    ScreenRect VirtualDesktop { get; }
    IReadOnlyList<MonitorInfo> Monitors { get; }
    void RefreshMetrics();
    void MoveToPixel(double pixelX, double pixelY);
}

/// <summary>
/// Moves the Windows cursor using Win32 SendInput with absolute virtual-desktop coordinates.
/// Never sends mouse button events, and allocates nothing per packet on the hot path.
/// </summary>
public sealed class CursorOutput : ICursorOutput
{
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const uint MONITORINFOF_PRIMARY = 0x00000001;

    private const uint INPUT_MOUSE = 0;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MoveAbsoluteVirtualDeskFlags =
        MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;

    private static readonly nint DpiAwarenessContextPerMonitorAwareV2 = (nint)(-4);
    private static readonly int InputStructSize = Marshal.SizeOf<INPUT>();
    private static readonly int MonitorInfoExStructSize = Marshal.SizeOf<MONITORINFOEX>();

    private ScreenRect _primaryMonitor;
    private ScreenRect _virtualDesktop;
    private IReadOnlyList<MonitorInfo> _monitors = Array.Empty<MonitorInfo>();

    public CursorOutput()
    {
        RefreshMetrics();
    }

    public static int NativeInputStructSize => InputStructSize;

    public ScreenRect PrimaryMonitor => _primaryMonitor;

    public ScreenRect VirtualDesktop => _virtualDesktop;

    public IReadOnlyList<MonitorInfo> Monitors => _monitors;

    /// <summary>
    /// Ensures Per-Monitor v2 DPI awareness as a runtime safeguard in addition to app.manifest.
    /// </summary>
    public static bool EnsureDpiAware()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            return SetProcessDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Converts a virtual-desktop pixel coordinate into Windows SendInput's 0..65535 absolute range.
    /// Targets the center of each pixel bucket so Windows' (coord * virtualSize) >> 16 mapping
    /// hits the exact pixel with zero off-by-one rounding error on single or multi-monitor setups.
    /// </summary>
    public static int ToVirtualDesktopCoord(double pixel, int virtualOrigin, int virtualSize)
    {
        if (virtualSize <= 1)
        {
            return 0;
        }

        double relative = Math.Clamp(pixel - virtualOrigin, 0.0, virtualSize - 1.0);
        int scaled = (int)Math.Floor((relative + 0.5) * 65536.0 / virtualSize);
        return Math.Clamp(scaled, 0, 65535);
    }

    public void RefreshMetrics()
    {
        if (!OperatingSystem.IsWindows())
        {
            _primaryMonitor = default;
            _virtualDesktop = default;
            _monitors = Array.Empty<MonitorInfo>();
            return;
        }

        int primaryWidth = GetSystemMetrics(SM_CXSCREEN);
        int primaryHeight = GetSystemMetrics(SM_CYSCREEN);
        int virtualX = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int virtualY = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int virtualWidth = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int virtualHeight = GetSystemMetrics(SM_CYVIRTUALSCREEN);

        _primaryMonitor = new ScreenRect(0, 0, primaryWidth, primaryHeight);
        _virtualDesktop = new ScreenRect(virtualX, virtualY, virtualWidth, virtualHeight);
        _monitors = EnumerateMonitors(_primaryMonitor);
    }

    /// <summary>
    /// Refreshes only the fast virtual-desktop metrics without allocating a new monitor list
    /// (safe to call on TouchDown in the hot path).
    /// </summary>
    public void RefreshVirtualDesktopFast()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        int virtualX = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int virtualY = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int virtualWidth = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int virtualHeight = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        _virtualDesktop = new ScreenRect(virtualX, virtualY, virtualWidth, virtualHeight);
    }

    public void MoveToPixel(double pixelX, double pixelY)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        ScreenRect vd = _virtualDesktop;
        if (vd.Width <= 0 || vd.Height <= 0)
        {
            return;
        }

        INPUT input = new()
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = ToVirtualDesktopCoord(pixelX, vd.X, vd.Width),
                    dy = ToVirtualDesktopCoord(pixelY, vd.Y, vd.Height),
                    mouseData = 0,
                    dwFlags = MoveAbsoluteVirtualDeskFlags,
                    time = 0,
                    dwExtraInfo = 0,
                },
            },
        };

        _ = SendInput(1, ref input, InputStructSize);
    }

    private static IReadOnlyList<MonitorInfo> EnumerateMonitors(ScreenRect fallbackPrimary)
    {
        var raw = new List<(string DeviceName, ScreenRect Bounds, bool IsPrimary)>();

        MonitorEnumProc callback = (nint hMonitor, nint _, ref RECT _, nint _) =>
        {
            MONITORINFOEX info = new() { cbSize = MonitorInfoExStructSize };
            if (GetMonitorInfo(hMonitor, ref info))
            {
                int width = info.rcMonitor.Right - info.rcMonitor.Left;
                int height = info.rcMonitor.Bottom - info.rcMonitor.Top;
                if (width > 0 && height > 0)
                {
                    bool isPrimary = (info.dwFlags & MONITORINFOF_PRIMARY) != 0;
                    string name = string.IsNullOrWhiteSpace(info.szDevice)
                        ? $"DISPLAY{raw.Count + 1}"
                        : info.szDevice;
                    raw.Add((name, new ScreenRect(info.rcMonitor.Left, info.rcMonitor.Top, width, height), isPrimary));
                }
            }

            return true;
        };

        EnumDisplayMonitors(0, 0, callback, 0);

        if (raw.Count == 0 && fallbackPrimary.Width > 0 && fallbackPrimary.Height > 0)
        {
            return [new MonitorInfo(0, "PRIMARY", fallbackPrimary, IsPrimary: true)];
        }

        // Deterministic ordering: monitor 0 is always the primary monitor, then left-to-right, top-to-bottom.
        raw.Sort((a, b) =>
        {
            int primaryCmp = b.IsPrimary.CompareTo(a.IsPrimary);
            if (primaryCmp != 0) return primaryCmp;

            int xCmp = a.Bounds.X.CompareTo(b.Bounds.X);
            if (xCmp != 0) return xCmp;

            return a.Bounds.Y.CompareTo(b.Bounds.Y);
        });

        var result = new MonitorInfo[raw.Count];
        for (int i = 0; i < raw.Count; i++)
        {
            result[i] = new MonitorInfo(i, raw[i].DeviceName, raw[i].Bounds, raw[i].IsPrimary);
        }

        return result;
    }

    private delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, ref RECT lprcMonitor, nint dwData);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, ref INPUT pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(nint dpiContext);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFOEX lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MOUSEINPUT mi;

        [FieldOffset(0)]
        public KEYBDINPUT ki;

        [FieldOffset(0)]
        public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }
}

/// <summary>
/// Routes touch packets from the first active pointer through [AreaMapper], [RadialDeadzoneFilter],
/// and [OneEuroFilter2D] to [ICursorOutput]. Supports lock-free, allocation-free hot-swapping on config reload.
/// </summary>
public sealed class TouchCursorController
{
    private readonly ICursorOutput _cursorOutput;
    private AreaMapper? _mapper;
    private OneEuroFilter2D? _filter;
    private RadialDeadzoneFilter? _deadzone;
    private int _activePointerId = -1;

    public TouchCursorController(
        ICursorOutput cursorOutput,
        AreaMapper? mapper = null,
        OneEuroFilter2D? filter = null,
        RadialDeadzoneFilter? deadzone = null)
    {
        ArgumentNullException.ThrowIfNull(cursorOutput);
        _cursorOutput = cursorOutput;
        _mapper = mapper;
        _filter = filter;
        _deadzone = deadzone;
    }

    public int ActivePointerId => _activePointerId;

    public AreaMapper? CurrentMapper => Volatile.Read(ref _mapper);

    public OneEuroFilter2D? CurrentFilter => Volatile.Read(ref _filter);

    public RadialDeadzoneFilter? CurrentDeadzone => Volatile.Read(ref _deadzone);

    public void UpdateMapper(AreaMapper mapper)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        Volatile.Write(ref _mapper, mapper);
    }

    public void UpdateFilter(OneEuroFilter2D? filter)
    {
        Volatile.Write(ref _filter, filter);
    }

    public void UpdateDeadzone(RadialDeadzoneFilter? deadzone)
    {
        Volatile.Write(ref _deadzone, deadzone);
    }

    public void Reset()
    {
        _activePointerId = -1;
        Volatile.Read(ref _deadzone)?.Reset();
        Volatile.Read(ref _filter)?.Reset();
    }

    public void HandlePacket(in TouchPacket packet)
    {
        switch (packet.Type)
        {
            case TouchEventType.Down:
                if (_activePointerId != -1 && _activePointerId != packet.PointerId)
                {
                    return;
                }

                _activePointerId = packet.PointerId;
                if (_cursorOutput is CursorOutput nativeOutput)
                {
                    nativeOutput.RefreshVirtualDesktopFast();
                }
                else
                {
                    _cursorOutput.RefreshMetrics();
                }

                // Always reset deadzone and filter state on touch-down so cursor jumps directly with zero glide.
                MoveMapped(in packet, resetFilters: true);
                break;

            case TouchEventType.Move:
                if (_activePointerId == -1 || _activePointerId != packet.PointerId)
                {
                    return;
                }

                MoveMapped(in packet, resetFilters: false);
                break;

            case TouchEventType.Up:
                if (_activePointerId == packet.PointerId)
                {
                    _activePointerId = -1;
                    Volatile.Read(ref _deadzone)?.Reset();
                    Volatile.Read(ref _filter)?.Reset();
                }
                // Hold last position: intentionally send nothing on touch-up.
                break;
        }
    }

    private void MoveMapped(in TouchPacket packet, bool resetFilters)
    {
        double pixelX;
        double pixelY;

        AreaMapper? mapper = Volatile.Read(ref _mapper);
        if (mapper is not null)
        {
            mapper.Map(packet.NormalizedX, packet.NormalizedY, out pixelX, out pixelY);
        }
        else
        {
            ScreenRect primary = _cursorOutput.PrimaryMonitor;
            if (primary.Width <= 0 || primary.Height <= 0)
            {
                return;
            }

            pixelX = primary.X + packet.NormalizedX * Math.Max(0, primary.Width - 1);
            pixelY = primary.Y + packet.NormalizedY * Math.Max(0, primary.Height - 1);
        }

        RadialDeadzoneFilter? deadzone = Volatile.Read(ref _deadzone);
        if (deadzone is not null)
        {
            if (resetFilters)
            {
                deadzone.Reset();
            }

            deadzone.Filter(pixelX, pixelY, packet.TimestampMs, out pixelX, out pixelY);
        }

        OneEuroFilter2D? filter = Volatile.Read(ref _filter);
        if (filter is not null)
        {
            if (resetFilters)
            {
                filter.Reset();
            }

            filter.Filter(pixelX, pixelY, packet.TimestampMs, out pixelX, out pixelY);
        }

        _cursorOutput.MoveToPixel(pixelX, pixelY);
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;

namespace OsuTouchpad.Receiver;

public sealed class ReceiverConfig
{
    public int Port { get; set; } = TcpServer.DefaultPort;
    public int Monitor { get; set; } = 0;
    public bool UseOsuPlayfield { get; set; } = false;
    public bool MinimizeToTray { get; set; } = true;
    public TargetRectConfig? TargetRect { get; set; }
    public AreaConfig Area { get; set; } = new();
    public FilterConfig Filter { get; set; } = new();
    public DeadzoneConfig Deadzone { get; set; } = new();

    public void Validate()
    {
        if (Port is < 1 or > 65535)
        {
            throw new InvalidDataException($"config.port must be between 1 and 65535 (got {Port}).");
        }

        if (Monitor < 0)
        {
            throw new InvalidDataException($"config.monitor must be >= 0 (got {Monitor}).");
        }

        if (TargetRect is not null && (TargetRect.Width <= 0 || TargetRect.Height <= 0))
        {
            throw new InvalidDataException(
                $"config.targetRect width and height must be positive (got {TargetRect.Width}x{TargetRect.Height}).");
        }

        Area ??= new AreaConfig();
        Filter ??= new FilterConfig();
        Deadzone ??= new DeadzoneConfig();

        if (!double.IsFinite(Area.RotationDegrees))
        {
            throw new InvalidDataException($"config.area.rotationDegrees must be finite (got {Area.RotationDegrees}).");
        }

        if (!double.IsFinite(Area.PhoneWidthMm) || Area.PhoneWidthMm <= 0.0 ||
            !double.IsFinite(Area.PhoneHeightMm) || Area.PhoneHeightMm <= 0.0)
        {
            throw new InvalidDataException(
                $"config.area phoneWidthMm and phoneHeightMm must be positive (got {Area.PhoneWidthMm}x{Area.PhoneHeightMm}).");
        }

        if (Area.UseMm)
        {
            if (!double.IsFinite(Area.WidthMm) || Area.WidthMm <= 0.0 ||
                !double.IsFinite(Area.HeightMm) || Area.HeightMm <= 0.0)
            {
                throw new InvalidDataException(
                    $"config.area widthMm and heightMm must be positive (got {Area.WidthMm}x{Area.HeightMm}).");
            }

            if (!double.IsFinite(Area.CenterXMm) || !double.IsFinite(Area.CenterYMm))
            {
                throw new InvalidDataException("config.area centerXMm and centerYMm must be finite numbers.");
            }
        }
        else
        {
            if (!double.IsFinite(Area.SrcX) || !double.IsFinite(Area.SrcY) ||
                !double.IsFinite(Area.SrcW) || !double.IsFinite(Area.SrcH))
            {
                throw new InvalidDataException("config.area srcX/srcY/srcW/srcH must be finite numbers.");
            }

            if (Area.SrcX is < 0.0 or > 1.0 || Area.SrcY is < 0.0 or > 1.0)
            {
                throw new InvalidDataException(
                    $"config.area srcX and srcY must be within 0..1 (got srcX={Area.SrcX}, srcY={Area.SrcY}).");
            }

            if (Area.SrcW is <= 0.0 or > 1.0 || Area.SrcH is <= 0.0 or > 1.0)
            {
                throw new InvalidDataException(
                    $"config.area srcW and srcH must be within (0, 1] (got srcW={Area.SrcW}, srcH={Area.SrcH}).");
            }

            if (Area.SrcX + Area.SrcW > 1.000001 || Area.SrcY + Area.SrcH > 1.000001)
            {
                throw new InvalidDataException(
                    $"config.area exceeds normalized 0..1 bounds (srcX+srcW={Area.SrcX + Area.SrcW:F3}, srcY+srcH={Area.SrcY + Area.SrcH:F3}).");
            }
        }

        if (Area.PhoneAspectRatio is not null &&
            (!double.IsFinite(Area.PhoneAspectRatio.Value) || Area.PhoneAspectRatio.Value <= 0.0))
        {
            throw new InvalidDataException(
                $"config.area.phoneAspectRatio must be positive when set (got {Area.PhoneAspectRatio}).");
        }

        if (!double.IsFinite(Filter.MinCutoff) || Filter.MinCutoff <= 0.0 ||
            !double.IsFinite(Filter.DCutoff) || Filter.DCutoff <= 0.0 ||
            !double.IsFinite(Filter.Beta) || Filter.Beta < 0.0)
        {
            throw new InvalidDataException("config.filter requires minCutoff > 0, dCutoff > 0, and beta >= 0.");
        }

        if (!double.IsFinite(Deadzone.RadiusMm) || Deadzone.RadiusMm < 0.0 ||
            !double.IsFinite(Deadzone.ReleaseSpeedPxPerSec) || Deadzone.ReleaseSpeedPxPerSec < 0.0)
        {
            throw new InvalidDataException("config.deadzone requires radiusMm >= 0 and releaseSpeedPxPerSec >= 0.");
        }
    }

    public ScreenRect ResolveTargetRect(
        IReadOnlyList<MonitorInfo> monitors,
        ScreenRect fallbackPrimary,
        out MonitorInfo selectedMonitor,
        out bool monitorFallbackUsed)
    {
        monitorFallbackUsed = false;

        if (monitors.Count > 0)
        {
            if (Monitor >= 0 && Monitor < monitors.Count)
            {
                selectedMonitor = monitors[Monitor];
            }
            else
            {
                selectedMonitor = monitors[0];
                monitorFallbackUsed = true;
            }
        }
        else
        {
            selectedMonitor = new MonitorInfo(0, "PRIMARY", fallbackPrimary, IsPrimary: true);
            monitorFallbackUsed = Monitor != 0;
        }

        if (TargetRect is not null)
        {
            return new ScreenRect(TargetRect.X, TargetRect.Y, TargetRect.Width, TargetRect.Height);
        }

        if (UseOsuPlayfield)
        {
            return AreaMapper.ComputeOsuPlayfieldRect(selectedMonitor.Bounds);
        }

        return selectedMonitor.Bounds;
    }

    public AreaMapper CreateMapper(
        IReadOnlyList<MonitorInfo> monitors,
        ScreenRect fallbackPrimary,
        out MonitorInfo selectedMonitor,
        out bool monitorFallbackUsed)
    {
        ScreenRect targetRect = ResolveTargetRect(monitors, fallbackPrimary, out selectedMonitor, out monitorFallbackUsed);

        double? defaultPhoneAspect = selectedMonitor.Bounds.Width > 0 && selectedMonitor.Bounds.Height > 0
            ? (double)selectedMonitor.Bounds.Width / selectedMonitor.Bounds.Height
            : null;

        var options = new AreaMappingOptions(
            SrcX: Area.SrcX,
            SrcY: Area.SrcY,
            SrcW: Area.SrcW,
            SrcH: Area.SrcH,
            LockAspectRatio: Area.LockAspectRatio,
            PhoneAspectRatio: Area.PhoneAspectRatio,
            RotationDegrees: Area.RotationDegrees,
            InvertX: Area.InvertX,
            InvertY: Area.InvertY,
            UseMm: Area.UseMm,
            PhoneWidthMm: Area.PhoneWidthMm,
            PhoneHeightMm: Area.PhoneHeightMm,
            WidthMm: Area.WidthMm,
            HeightMm: Area.HeightMm,
            CenterXMm: Area.CenterXMm,
            CenterYMm: Area.CenterYMm);

        return new AreaMapper(options, targetRect, defaultPhoneAspect);
    }

    public OneEuroFilter2D CreateFilter(bool forceDisable = false)
    {
        var options = new OneEuroFilterOptions(
            Enabled: !forceDisable && Filter.Enabled,
            MinCutoff: Filter.MinCutoff,
            Beta: Filter.Beta,
            DCutoff: Filter.DCutoff);

        return new OneEuroFilter2D(options);
    }

    public RadialDeadzoneFilter CreateDeadzone(AreaMapper mapper)
    {
        ArgumentNullException.ThrowIfNull(mapper);

        // Convert physical phone mm radius to mapped screen pixels using the active area's px/mm scale.
        double activeWidthMm = mapper.UseMm
            ? mapper.EffectiveWidth
            : Math.Max(1.0, mapper.EffectiveSrcW * Area.PhoneWidthMm);
        double activeHeightMm = mapper.UseMm
            ? mapper.EffectiveHeight
            : Math.Max(1.0, mapper.EffectiveSrcH * Area.PhoneHeightMm);

        double pxPerMmX = mapper.TargetRect.Width / Math.Max(0.1, activeWidthMm);
        double pxPerMmY = mapper.TargetRect.Height / Math.Max(0.1, activeHeightMm);
        double avgPxPerMm = 0.5 * (pxPerMmX + pxPerMmY);
        double radiusPx = Deadzone.RadiusMm * avgPxPerMm;

        var options = new RadialDeadzoneOptions(
            Enabled: Deadzone.Enabled && Deadzone.RadiusMm > 0.0,
            RadiusPx: radiusPx,
            ReleaseSpeedPxPerSec: Deadzone.ReleaseSpeedPxPerSec);

        return new RadialDeadzoneFilter(options);
    }
}

public sealed class TargetRectConfig
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

public sealed class AreaConfig
{
    public bool UseMm { get; set; } = false;
    public double PhoneWidthMm { get; set; } = 155.0;
    public double PhoneHeightMm { get; set; } = 70.0;
    public double WidthMm { get; set; } = 155.0;
    public double HeightMm { get; set; } = 70.0;
    public double CenterXMm { get; set; } = 77.5;
    public double CenterYMm { get; set; } = 35.0;

    public double SrcX { get; set; } = 0.0;
    public double SrcY { get; set; } = 0.0;
    public double SrcW { get; set; } = 1.0;
    public double SrcH { get; set; } = 1.0;
    public bool LockAspectRatio { get; set; } = false;
    public double? PhoneAspectRatio { get; set; }
    public double RotationDegrees { get; set; } = 0.0;
    public bool InvertX { get; set; } = false;
    public bool InvertY { get; set; } = false;
}

public sealed class FilterConfig
{
    public bool Enabled { get; set; } = true;
    public double MinCutoff { get; set; } = 1.5;
    public double Beta { get; set; } = 0.05;
    public double DCutoff { get; set; } = 1.0;
}

public sealed class DeadzoneConfig
{
    public bool Enabled { get; set; } = true;
    public double RadiusMm { get; set; } = 0.4;
    public double ReleaseSpeedPxPerSec { get; set; } = 1200.0;
}

public static class ConfigLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string ResolveDefaultConfigPath()
    {
        string cwd = Directory.GetCurrentDirectory();
        string cwdConfig = Path.Combine(cwd, "config.json");
        if (File.Exists(cwdConfig))
        {
            return Path.GetFullPath(cwdConfig);
        }

        string projectConfig = Path.Combine(cwd, "pc", "OsuTouchpad.Receiver", "config.json");
        if (File.Exists(projectConfig))
        {
            return Path.GetFullPath(projectConfig);
        }

        // Also walk up from AppContext.BaseDirectory so launching Settings/Receiver binaries directly
        // still finds the shared pc/OsuTouchpad.Receiver/config.json.
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir is not null; i++)
        {
            string candidateA = Path.Combine(dir.FullName, "OsuTouchpad.Receiver", "config.json");
            if (File.Exists(candidateA))
            {
                return Path.GetFullPath(candidateA);
            }

            string candidateB = Path.Combine(dir.FullName, "pc", "OsuTouchpad.Receiver", "config.json");
            if (File.Exists(candidateB))
            {
                return Path.GetFullPath(candidateB);
            }

            dir = dir.Parent;
        }

        // When running installed standalone (e.g. Program Files or dist/), store config in %APPDATA%\PocketPad\config.json.
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            return Path.GetFullPath(Path.Combine(appData, "PocketPad", "config.json"));
        }

        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "config.json"));
    }

    public static ReceiverConfig LoadOrCreate(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            var defaultConfig = new ReceiverConfig();
            Save(fullPath, defaultConfig);
            return defaultConfig;
        }

        return Load(fullPath);
    }

    public static ReceiverConfig Load(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        ReceiverConfig? config = JsonSerializer.Deserialize<ReceiverConfig>(stream, JsonOptions);
        if (config is null)
        {
            throw new InvalidDataException("Config file deserialized to null.");
        }

        config.Validate();
        return config;
    }

    public static ReceiverConfig ParseJson(string json)
    {
        ReceiverConfig? config = JsonSerializer.Deserialize<ReceiverConfig>(json, JsonOptions);
        if (config is null)
        {
            throw new InvalidDataException("Config JSON deserialized to null.");
        }

        config.Validate();
        return config;
    }

    public static void Save(string path, ReceiverConfig config)
    {
        config.Validate();

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(path, json + Environment.NewLine);
    }
}

/// <summary>
/// Watches config.json for changes (including atomic editor temp-file renames), debounces
/// rapid write bursts, retries briefly if locked, and invokes callbacks with validated configs.
/// </summary>
public sealed class ConfigWatcher : IDisposable
{
    private readonly string _fullPath;
    private readonly Action<ReceiverConfig> _onReloaded;
    private readonly Action<string> _onError;
    private readonly int _debounceMs;
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _debounceTimer;
    private readonly object _reloadLock = new();
    private bool _disposed;

    public ConfigWatcher(
        string configPath,
        Action<ReceiverConfig> onReloaded,
        Action<string> onError,
        int debounceMs = 150)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentNullException.ThrowIfNull(onReloaded);
        ArgumentNullException.ThrowIfNull(onError);

        _fullPath = Path.GetFullPath(configPath);
        _onReloaded = onReloaded;
        _onError = onError;
        _debounceMs = Math.Max(10, debounceMs);

        string directory = Path.GetDirectoryName(_fullPath)
            ?? throw new ArgumentException("Config path must include a directory.", nameof(configPath));
        Directory.CreateDirectory(directory);

        _debounceTimer = new Timer(_ => ReloadNow(), null, Timeout.Infinite, Timeout.Infinite);

        _watcher = new FileSystemWatcher(directory)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true,
        };

        _watcher.Changed += OnFileSystemEvent;
        _watcher.Created += OnFileSystemEvent;
        _watcher.Renamed += OnRenamedEvent;
    }

    public string ConfigPath => _fullPath;

    public void Dispose()
    {
        lock (_reloadLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _debounceTimer.Dispose();
        }
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        if (PathsMatch(e.FullPath))
        {
            ScheduleReload();
        }
    }

    private void OnRenamedEvent(object sender, RenamedEventArgs e)
    {
        if (PathsMatch(e.FullPath) || PathsMatch(e.OldFullPath))
        {
            ScheduleReload();
        }
    }

    private bool PathsMatch(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(candidate), _fullPath, comparison);
    }

    private void ScheduleReload()
    {
        lock (_reloadLock)
        {
            if (_disposed)
            {
                return;
            }

            _debounceTimer.Change(_debounceMs, Timeout.Infinite);
        }
    }

    private void ReloadNow()
    {
        lock (_reloadLock)
        {
            if (_disposed)
            {
                return;
            }

            Exception? lastException = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    ReceiverConfig config = ConfigLoader.Load(_fullPath);
                    _onReloaded(config);
                    return;
                }
                catch (IOException ex)
                {
                    lastException = ex;
                    Thread.Sleep(50);
                }
                catch (Exception ex)
                {
                    _onError(ex.Message);
                    return;
                }
            }

            if (lastException is not null)
            {
                _onError(lastException.Message);
            }
        }
    }
}

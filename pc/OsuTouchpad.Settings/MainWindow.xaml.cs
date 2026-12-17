using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OsuTouchpad.Receiver;
using OsuTouchpad.Settings.Services;

namespace OsuTouchpad.Settings;

public partial class MainWindow : Window
{
    private readonly string _configPath;
    private readonly CursorOutput _cursorOutput;
    private readonly TouchCursorController _cursorController;
    private readonly DispatcherTimer _autoSaveTimer;
    private readonly DispatcherTimer _statusTimer;
    private readonly TrayIconManager _trayIcon;

    private TcpServer? _tcpServer;
    private AdbManager? _adbManager;
    private ReceiverConfig _config = new();
    private ScreenRect _outputRect;

    private bool _showPercent;
    private bool _suppressUiEvents = true;
    private bool _forceExit;
    private bool _cursorPaused;
    private bool _phoneConnected;
    private string? _receiverError;
    private long _packetsSincePoll;
    private long _lastPollTicks = Stopwatch.GetTimestamp();

    public MainWindow(bool startMinimized = false)
    {
        InitializeComponent();

        CursorOutput.EnsureDpiAware();
        _cursorOutput = new CursorOutput();
        _cursorController = new TouchCursorController(_cursorOutput);

        _configPath = ResolveConfigPathFromArgs(Environment.GetCommandLineArgs());
        ConfigPathText.Text = _configPath;
        ConfigPathText.ToolTip = _configPath;

        _autoSaveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(120),
        };
        _autoSaveTimer.Tick += (_, _) =>
        {
            _autoSaveTimer.Stop();
            SaveConfig(showToast: true);
        };

        _statusTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _statusTimer.Tick += (_, _) => RefreshLiveStatus();

        _trayIcon = new TrayIconManager(
            onOpenRequested: () => Dispatcher.BeginInvoke(RestoreFromTray),
            onTogglePauseRequested: () => Dispatcher.BeginInvoke(TogglePause),
            onExitRequested: () => Dispatcher.BeginInvoke(ExitApplication));

        DisplayCanvas.OutputRectChanged += OnDisplayCanvasChanged;
        PhoneCanvas.AreaChanged += OnPhoneCanvasChanged;

        BuildMonitorPresetButtons();
        LoadFromDisk();
        StartReceiverAndAdb();
        _statusTimer.Start();

        if (startMinimized)
        {
            Hide();
        }
    }

    private static string ResolveConfigPathFromArgs(string[] args)
    {
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] is "-c" or "--config" && i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                return System.IO.Path.GetFullPath(args[i + 1]);
            }
        }

        return ConfigLoader.ResolveDefaultConfigPath();
    }

    private void StartReceiverAndAdb()
    {
        StartTcpServer(_config.Port);

        _adbManager?.Dispose();
        _adbManager = new AdbManager(_config.Port, status =>
        {
            Dispatcher.BeginInvoke(() => ApplyAdbStatus(status));
        });
        _adbManager.Start();
    }

    private void StartTcpServer(int port)
    {
        _tcpServer?.Dispose();
        _tcpServer = null;
        Volatile.Write(ref _phoneConnected, false);
        _receiverError = null;

        var server = new TcpServer(
            port,
            onPacket: (in TouchPacket packet) =>
            {
                if (!Volatile.Read(ref _cursorPaused))
                {
                    _cursorController.HandlePacket(in packet);
                }

                Interlocked.Increment(ref _packetsSincePoll);
            },
            onClientConnected: _ =>
            {
                _cursorController.Reset();
                Volatile.Write(ref _phoneConnected, true);
            },
            onClientDisconnected: _ =>
            {
                _cursorController.Reset();
                Volatile.Write(ref _phoneConnected, false);
            });

        try
        {
            server.Start();
            _tcpServer = server;
        }
        catch (Exception ex)
        {
            server.Dispose();
            _receiverError = $"Port {port} busy — close any other PocketPad/Receiver instance ({ex.Message})";
        }

        RefreshLiveStatus();
    }

    private void ApplyLivePipeline()
    {
        AreaMapper mapper = _config.CreateMapper(
            _cursorOutput.Monitors,
            _cursorOutput.PrimaryMonitor,
            out _,
            out _);
        RadialDeadzoneFilter deadzone = _config.CreateDeadzone(mapper);
        OneEuroFilter2D filter = _config.CreateFilter();

        _cursorController.UpdateMapper(mapper);
        _cursorController.UpdateDeadzone(deadzone);
        _cursorController.UpdateFilter(filter);
    }

    private void RefreshLiveStatus()
    {
        long nowTicks = Stopwatch.GetTimestamp();
        double elapsedSec = Math.Max(0.05, (double)(nowTicks - _lastPollTicks) / Stopwatch.Frequency);
        _lastPollTicks = nowTicks;

        long packets = Interlocked.Exchange(ref _packetsSincePoll, 0);
        double pktPerSec = packets / elapsedSec;
        bool connected = Volatile.Read(ref _phoneConnected);
        bool paused = Volatile.Read(ref _cursorPaused);

        if (!string.IsNullOrEmpty(_receiverError))
        {
            ReceiverDot.Fill = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            ReceiverStatusText.Text = $"Port {_config.Port} in use";
            ReceiverPill.ToolTip = _receiverError;
            _trayIcon.UpdateStatus($"PocketPad — Port {_config.Port} in use", paused);
        }
        else if (paused)
        {
            ReceiverDot.Fill = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            ReceiverStatusText.Text = connected ? "Paused (phone linked)" : "Paused";
            ReceiverPill.ToolTip = "Cursor output is paused";
            _trayIcon.UpdateStatus("PocketPad — Paused", isPaused: true);
        }
        else if (connected)
        {
            ReceiverDot.Fill = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            ReceiverStatusText.Text = string.Create(CultureInfo.InvariantCulture, $"Phone Connected · {pktPerSec:F0} pkt/s");
            ReceiverPill.ToolTip = $"Receiving touch packets on 127.0.0.1:{_config.Port}";
            _trayIcon.UpdateStatus($"PocketPad — Connected ({pktPerSec:F0} pkt/s)", isPaused: false);
        }
        else
        {
            ReceiverDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            ReceiverStatusText.Text = $"Waiting for Phone (:{_config.Port})";
            ReceiverPill.ToolTip = $"Listening on 127.0.0.1:{_config.Port}";
            _trayIcon.UpdateStatus($"PocketPad — Waiting on :{_config.Port}", isPaused: false);
        }

        PauseButton.Content = paused ? "Resume Cursor" : "Pause Cursor";
    }

    private void ApplyAdbStatus(AdbStatus status)
    {
        AdbStatusText.Text = status.Message;
        AdbStatusText.Foreground = status.State switch
        {
            AdbLinkState.Ready => new SolidColorBrush(Color.FromRgb(134, 239, 172)),
            AdbLinkState.Unauthorized => new SolidColorBrush(Color.FromRgb(253, 224, 71)),
            AdbLinkState.AdbMissing or AdbLinkState.Error => new SolidColorBrush(Color.FromRgb(248, 113, 113)),
            _ => (Brush)FindResource("TextSecondary"),
        };
    }

    internal void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void TogglePause()
    {
        bool next = !Volatile.Read(ref _cursorPaused);
        Volatile.Write(ref _cursorPaused, next);
        if (next)
        {
            _cursorController.Reset();
        }

        RefreshLiveStatus();
    }

    private void ExitApplication()
    {
        _forceExit = true;
        _statusTimer.Stop();
        _autoSaveTimer.Stop();
        _adbManager?.Dispose();
        _adbManager = null;
        _tcpServer?.Dispose();
        _tcpServer = null;
        _trayIcon.Dispose();
        Application.Current.Shutdown();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_forceExit && _config.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            _trayIcon.ShowMinimizedTipOnce();
            return;
        }

        base.OnClosing(e);
        if (!_forceExit)
        {
            ExitApplication();
        }
    }

    private void BuildMonitorPresetButtons()
    {
        MonitorPresetsPanel.Children.Clear();
        Style chipStyle = (Style)FindResource("ChipButton");

        foreach (MonitorInfo mon in _cursorOutput.Monitors)
        {
            string label = mon.IsPrimary ? $"Monitor {mon.Index} (Primary)" : $"Monitor {mon.Index}";
            var btn = new Button
            {
                Content = label,
                Style = chipStyle,
                Margin = new Thickness(6, 0, 0, 0),
                Padding = new Thickness(8, 4, 8, 4),
            };
            MonitorInfo captured = mon;
            btn.Click += (_, _) => SelectMonitor(captured);
            MonitorPresetsPanel.Children.Add(btn);
        }

        var fullDesktopBtn = new Button
        {
            Content = "Full Desktop",
            Style = chipStyle,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(8, 4, 8, 4),
        };
        fullDesktopBtn.Click += (_, _) =>
        {
            _config.UseOsuPlayfield = false;
            SetCustomOutputRect(_cursorOutput.VirtualDesktop);
        };
        MonitorPresetsPanel.Children.Add(fullDesktopBtn);

        var osuPlayfieldBtn = new Button
        {
            Content = "osu! Playfield (4:3)",
            Style = chipStyle,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(8, 4, 8, 4),
        };
        osuPlayfieldBtn.Click += (_, _) => SelectOsuPlayfield();
        MonitorPresetsPanel.Children.Add(osuPlayfieldBtn);
    }

    private void LoadFromDisk()
    {
        _cursorOutput.RefreshMetrics();
        DisplayCanvas.SetDisplayLayout(_cursorOutput.Monitors, _cursorOutput.VirtualDesktop);

        try
        {
            _config = ConfigLoader.LoadOrCreate(_configPath);
        }
        catch (Exception ex)
        {
            _config = new ReceiverConfig();
            SetStatus($"Loaded defaults (config error: {ex.Message})", isError: true);
        }

        if (!_config.Area.UseMm)
        {
            double pw = _config.Area.PhoneWidthMm > 0 ? _config.Area.PhoneWidthMm : 155.0;
            double ph = _config.Area.PhoneHeightMm > 0 ? _config.Area.PhoneHeightMm : 70.0;
            _config.Area.PhoneWidthMm = pw;
            _config.Area.PhoneHeightMm = ph;
            _config.Area.WidthMm = Math.Max(8.0, _config.Area.SrcW * pw);
            _config.Area.HeightMm = Math.Max(8.0, _config.Area.SrcH * ph);
            _config.Area.CenterXMm = (_config.Area.SrcX + _config.Area.SrcW * 0.5) * pw;
            _config.Area.CenterYMm = (_config.Area.SrcY + _config.Area.SrcH * 0.5) * ph;
        }

        _outputRect = _config.ResolveTargetRect(
            _cursorOutput.Monitors,
            _cursorOutput.PrimaryMonitor,
            out _,
            out _);

        if (_config.Area.LockAspectRatio)
        {
            EnforceAspectRatioOnArea(preserveWidth: true);
        }

        ApplyLivePipeline();
        SyncUiFromState();
        SetStatus("PocketPad receiver running — changes apply live.");
    }

    private void SelectMonitor(MonitorInfo mon)
    {
        _config.Monitor = mon.Index;
        _config.UseOsuPlayfield = false;
        _config.TargetRect = null;
        _outputRect = mon.Bounds;

        if (_config.Area.LockAspectRatio)
        {
            EnforceAspectRatioOnArea(preserveWidth: true);
        }

        CommitLiveChange();
    }

    private void SelectOsuPlayfield()
    {
        int monIndex = _config.Monitor >= 0 && _config.Monitor < _cursorOutput.Monitors.Count
            ? _config.Monitor
            : 0;
        ScreenRect monBounds = _cursorOutput.Monitors.Count > 0
            ? _cursorOutput.Monitors[monIndex].Bounds
            : _cursorOutput.PrimaryMonitor;

        _config.Monitor = monIndex;
        _config.UseOsuPlayfield = true;
        _config.TargetRect = null;
        _outputRect = AreaMapper.ComputeOsuPlayfieldRect(monBounds);

        if (_config.Area.LockAspectRatio)
        {
            EnforceAspectRatioOnArea(preserveWidth: false);
        }

        CommitLiveChange();
    }

    private void SetCustomOutputRect(ScreenRect rect)
    {
        _outputRect = rect;

        int matchedIndex = -1;
        for (int i = 0; i < _cursorOutput.Monitors.Count; i++)
        {
            if (_cursorOutput.Monitors[i].Bounds == rect)
            {
                matchedIndex = _cursorOutput.Monitors[i].Index;
                break;
            }
        }

        if (matchedIndex >= 0)
        {
            _config.Monitor = matchedIndex;
            _config.UseOsuPlayfield = false;
            _config.TargetRect = null;
        }
        else
        {
            _config.UseOsuPlayfield = false;
            _config.TargetRect = new TargetRectConfig
            {
                X = rect.X,
                Y = rect.Y,
                Width = rect.Width,
                Height = rect.Height,
            };
        }

        if (_config.Area.LockAspectRatio)
        {
            EnforceAspectRatioOnArea(preserveWidth: true);
        }

        CommitLiveChange();
    }

    private void CommitLiveChange()
    {
        _config.Area.UseMm = true;
        SyncNormalizedFallbackFields();
        ApplyLivePipeline();
        SyncUiFromState();
        ScheduleAutoSave();
    }

    private void OnDisplayCanvasChanged(ScreenRect newRect)
    {
        SetCustomOutputRect(newRect);
    }

    private void OnPhoneCanvasChanged(double widthMm, double heightMm, double centerXMm, double centerYMm, double rotationDeg)
    {
        _config.Area.UseMm = true;
        _config.Area.WidthMm = Math.Round(widthMm, 2);
        _config.Area.HeightMm = Math.Round(heightMm, 2);
        _config.Area.CenterXMm = Math.Round(centerXMm, 2);
        _config.Area.CenterYMm = Math.Round(centerYMm, 2);
        _config.Area.RotationDegrees = Math.Round(AreaMapper.NormalizeAngleDegrees(rotationDeg), 1);

        CommitLiveChange();
    }

    private void SyncUiFromState()
    {
        _suppressUiEvents = true;
        try
        {
            DisplayCanvas.SetOutputRect(_outputRect);
            PhoneCanvas.SetState(
                _config.Area.PhoneWidthMm,
                _config.Area.PhoneHeightMm,
                _config.Area.WidthMm,
                _config.Area.HeightMm,
                _config.Area.CenterXMm,
                _config.Area.CenterYMm,
                _config.Area.RotationDegrees,
                _config.Area.LockAspectRatio,
                _outputRect.Width,
                _outputRect.Height,
                _showPercent);

            OutWBox.Text = _outputRect.Width.ToString(CultureInfo.InvariantCulture);
            OutHBox.Text = _outputRect.Height.ToString(CultureInfo.InvariantCulture);
            OutXBox.Text = (_outputRect.X + _outputRect.Width * 0.5).ToString("F0", CultureInfo.InvariantCulture);
            OutYBox.Text = (_outputRect.Y + _outputRect.Height * 0.5).ToString("F0", CultureInfo.InvariantCulture);

            if (_showPercent)
            {
                AreaWLabel.Text = "Width (%)";
                AreaHLabel.Text = "Height (%)";
                AreaXLabel.Text = "Center X (%)";
                AreaYLabel.Text = "Center Y (%)";
                AreaWBox.Text = ((_config.Area.WidthMm / _config.Area.PhoneWidthMm) * 100.0).ToString("F1", CultureInfo.InvariantCulture);
                AreaHBox.Text = ((_config.Area.HeightMm / _config.Area.PhoneHeightMm) * 100.0).ToString("F1", CultureInfo.InvariantCulture);
                AreaXBox.Text = ((_config.Area.CenterXMm / _config.Area.PhoneWidthMm) * 100.0).ToString("F1", CultureInfo.InvariantCulture);
                AreaYBox.Text = ((_config.Area.CenterYMm / _config.Area.PhoneHeightMm) * 100.0).ToString("F1", CultureInfo.InvariantCulture);
            }
            else
            {
                AreaWLabel.Text = "Width (mm)";
                AreaHLabel.Text = "Height (mm)";
                AreaXLabel.Text = "X (mm)";
                AreaYLabel.Text = "Y (mm)";
                AreaWBox.Text = _config.Area.WidthMm.ToString("F2", CultureInfo.InvariantCulture);
                AreaHBox.Text = _config.Area.HeightMm.ToString("F2", CultureInfo.InvariantCulture);
                AreaXBox.Text = _config.Area.CenterXMm.ToString("F2", CultureInfo.InvariantCulture);
                AreaYBox.Text = _config.Area.CenterYMm.ToString("F2", CultureInfo.InvariantCulture);
            }

            AreaRotBox.Text = _config.Area.RotationDegrees.ToString("F1", CultureInfo.InvariantCulture);

            LockAspectCheck.IsChecked = _config.Area.LockAspectRatio;
            InvertXCheck.IsChecked = _config.Area.InvertX;
            InvertYCheck.IsChecked = _config.Area.InvertY;

            PhoneWBox.Text = _config.Area.PhoneWidthMm.ToString("F1", CultureInfo.InvariantCulture);
            PhoneHBox.Text = _config.Area.PhoneHeightMm.ToString("F1", CultureInfo.InvariantCulture);

            FilterEnabledCheck.IsChecked = _config.Filter.Enabled;
            MinCutoffSlider.Value = Math.Clamp(_config.Filter.MinCutoff, MinCutoffSlider.Minimum, MinCutoffSlider.Maximum);
            BetaSlider.Value = Math.Clamp(_config.Filter.Beta, BetaSlider.Minimum, BetaSlider.Maximum);
            DCutoffSlider.Value = Math.Clamp(_config.Filter.DCutoff, DCutoffSlider.Minimum, DCutoffSlider.Maximum);
            MinCutoffValText.Text = _config.Filter.MinCutoff.ToString("F2", CultureInfo.InvariantCulture);
            BetaValText.Text = _config.Filter.Beta.ToString("F3", CultureInfo.InvariantCulture);
            DCutoffValText.Text = _config.Filter.DCutoff.ToString("F2", CultureInfo.InvariantCulture);

            PortBox.Text = _config.Port.ToString(CultureInfo.InvariantCulture);
            MinimizeToTrayCheck.IsChecked = _config.MinimizeToTray;
            StartWithWindowsCheck.IsChecked = StartupManager.IsEnabled();

            double sensX = _outputRect.Width / Math.Max(0.1, _config.Area.WidthMm);
            double sensY = _outputRect.Height / Math.Max(0.1, _config.Area.HeightMm);
            SensXText.Text = string.Create(CultureInfo.InvariantCulture, $"{sensX:F1} px/mm");
            SensYText.Text = string.Create(CultureInfo.InvariantCulture, $"{sensY:F1} px/mm");

            DeadzoneEnabledCheck.IsChecked = _config.Deadzone.Enabled;
            DeadzoneRadiusSlider.Value = Math.Clamp(_config.Deadzone.RadiusMm, DeadzoneRadiusSlider.Minimum, DeadzoneRadiusSlider.Maximum);
            DeadzoneReleaseSlider.Value = Math.Clamp(_config.Deadzone.ReleaseSpeedPxPerSec, DeadzoneReleaseSlider.Minimum, DeadzoneReleaseSlider.Maximum);
            UpdateDeadzoneLabels(sensX, sensY);

            UnitMmBtn.Style = (Style)FindResource(_showPercent ? "ChipButton" : "PrimaryButton");
            UnitPctBtn.Style = (Style)FindResource(_showPercent ? "PrimaryButton" : "ChipButton");
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void EnforceAspectRatioOnArea(bool preserveWidth)
    {
        double targetAspect = (double)_outputRect.Width / Math.Max(1, _outputRect.Height);
        if (preserveWidth)
        {
            double newH = _config.Area.WidthMm / targetAspect;
            if (newH > _config.Area.PhoneHeightMm)
            {
                newH = _config.Area.PhoneHeightMm;
                _config.Area.WidthMm = Math.Round(newH * targetAspect, 2);
            }
            _config.Area.HeightMm = Math.Round(Math.Max(5.0, newH), 2);
        }
        else
        {
            double newW = _config.Area.HeightMm * targetAspect;
            if (newW > _config.Area.PhoneWidthMm)
            {
                newW = _config.Area.PhoneWidthMm;
                _config.Area.HeightMm = Math.Round(newW / targetAspect, 2);
            }
            _config.Area.WidthMm = Math.Round(Math.Max(5.0, newW), 2);
        }

        SyncNormalizedFallbackFields();
    }

    private void SyncNormalizedFallbackFields()
    {
        double pw = Math.Max(1.0, _config.Area.PhoneWidthMm);
        double ph = Math.Max(1.0, _config.Area.PhoneHeightMm);
        double srcW = Math.Clamp(_config.Area.WidthMm / pw, 0.01, 1.0);
        double srcH = Math.Clamp(_config.Area.HeightMm / ph, 0.01, 1.0);
        double srcX = Math.Clamp((_config.Area.CenterXMm - _config.Area.WidthMm * 0.5) / pw, 0.0, 1.0 - srcW);
        double srcY = Math.Clamp((_config.Area.CenterYMm - _config.Area.HeightMm * 0.5) / ph, 0.0, 1.0 - srcH);

        _config.Area.SrcX = Math.Round(srcX, 4);
        _config.Area.SrcY = Math.Round(srcY, 4);
        _config.Area.SrcW = Math.Round(srcW, 4);
        _config.Area.SrcH = Math.Round(srcH, 4);
    }

    private void ScheduleAutoSave()
    {
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    private void SaveConfig(bool showToast)
    {
        try
        {
            _config.Area.UseMm = true;
            SyncNormalizedFallbackFields();
            ConfigLoader.Save(_configPath, _config);

            if (showToast)
            {
                SetStatus($"Applied & saved at {DateTime.Now:HH:mm:ss}.");
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Save failed: {ex.Message}", isError: true);
        }
    }

    private void SetStatus(string text, bool isError = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = isError
            ? new SolidColorBrush(Color.FromRgb(248, 113, 113))
            : (Brush)FindResource("TextSecondary");
    }

    private static bool TryParseDouble(string text, out double value)
    {
        return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value);
    }

    private void OnNumericKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Keyboard.ClearFocus();
            FocusManager.SetFocusedElement(this, this);
            e.Handled = true;
        }
    }

    private void OnDisplayNumericCommit(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;

        if (!TryParseDouble(OutWBox.Text, out double w) ||
            !TryParseDouble(OutHBox.Text, out double h) ||
            !TryParseDouble(OutXBox.Text, out double cx) ||
            !TryParseDouble(OutYBox.Text, out double cy))
        {
            SyncUiFromState();
            return;
        }

        int wi = Math.Max(100, (int)Math.Round(w));
        int hi = Math.Max(100, (int)Math.Round(h));
        int xi = (int)Math.Round(cx - wi * 0.5);
        int yi = (int)Math.Round(cy - hi * 0.5);
        SetCustomOutputRect(new ScreenRect(xi, yi, wi, hi));
    }

    private void OnAreaWidthCommit(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (!TryParseDouble(AreaWBox.Text, out double val) || val <= 0.1)
        {
            SyncUiFromState();
            return;
        }

        double widthMm = _showPercent ? (val / 100.0) * _config.Area.PhoneWidthMm : val;
        _config.Area.WidthMm = Math.Round(Math.Max(5.0, widthMm), 2);
        if (_config.Area.LockAspectRatio)
        {
            double targetAspect = (double)_outputRect.Width / Math.Max(1, _outputRect.Height);
            _config.Area.HeightMm = Math.Round(Math.Max(5.0, _config.Area.WidthMm / targetAspect), 2);
        }

        CommitLiveChange();
    }

    private void OnAreaHeightCommit(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (!TryParseDouble(AreaHBox.Text, out double val) || val <= 0.1)
        {
            SyncUiFromState();
            return;
        }

        double heightMm = _showPercent ? (val / 100.0) * _config.Area.PhoneHeightMm : val;
        _config.Area.HeightMm = Math.Round(Math.Max(5.0, heightMm), 2);
        if (_config.Area.LockAspectRatio)
        {
            double targetAspect = (double)_outputRect.Width / Math.Max(1, _outputRect.Height);
            _config.Area.WidthMm = Math.Round(Math.Max(5.0, _config.Area.HeightMm * targetAspect), 2);
        }

        CommitLiveChange();
    }

    private void OnAreaPosRotCommit(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (!TryParseDouble(AreaXBox.Text, out double xVal) ||
            !TryParseDouble(AreaYBox.Text, out double yVal) ||
            !TryParseDouble(AreaRotBox.Text, out double rotVal))
        {
            SyncUiFromState();
            return;
        }

        _config.Area.CenterXMm = Math.Round(_showPercent ? (xVal / 100.0) * _config.Area.PhoneWidthMm : xVal, 2);
        _config.Area.CenterYMm = Math.Round(_showPercent ? (yVal / 100.0) * _config.Area.PhoneHeightMm : yVal, 2);
        _config.Area.RotationDegrees = Math.Round(AreaMapper.NormalizeAngleDegrees(rotVal), 1);

        CommitLiveChange();
    }

    private void OnPhoneDimsCommit(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (!TryParseDouble(PhoneWBox.Text, out double pw) || pw < 20.0 ||
            !TryParseDouble(PhoneHBox.Text, out double ph) || ph < 20.0)
        {
            SyncUiFromState();
            return;
        }

        _config.Area.PhoneWidthMm = Math.Round(pw, 1);
        _config.Area.PhoneHeightMm = Math.Round(ph, 1);
        _config.Area.CenterXMm = Math.Clamp(_config.Area.CenterXMm, 0.0, _config.Area.PhoneWidthMm);
        _config.Area.CenterYMm = Math.Clamp(_config.Area.CenterYMm, 0.0, _config.Area.PhoneHeightMm);

        CommitLiveChange();
    }

    private void OnPhonePresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            string[] parts = tag.Split(',');
            if (parts.Length == 2 &&
                TryParseDouble(parts[0], out double pw) &&
                TryParseDouble(parts[1], out double ph))
            {
                _config.Area.PhoneWidthMm = pw;
                _config.Area.PhoneHeightMm = ph;
                _config.Area.CenterXMm = Math.Round(pw * 0.5, 2);
                _config.Area.CenterYMm = Math.Round(ph * 0.5, 2);
                CommitLiveChange();
            }
        }
    }

    private void OnLockAspectChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _config.Area.LockAspectRatio = LockAspectCheck.IsChecked == true;
        if (_config.Area.LockAspectRatio)
        {
            EnforceAspectRatioOnArea(preserveWidth: true);
        }

        CommitLiveChange();
    }

    private void OnSimpleOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _config.Area.InvertX = InvertXCheck.IsChecked == true;
        _config.Area.InvertY = InvertYCheck.IsChecked == true;
        CommitLiveChange();
    }

    private void OnRotPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && TryParseDouble(tag, out double deg))
        {
            _config.Area.RotationDegrees = deg;
            CommitLiveChange();
        }
    }

    private void OnUnitMmClick(object sender, RoutedEventArgs e)
    {
        _showPercent = false;
        SyncUiFromState();
    }

    private void OnUnitPctClick(object sender, RoutedEventArgs e)
    {
        _showPercent = true;
        SyncUiFromState();
    }

    private void OnFullAreaClick(object sender, RoutedEventArgs e)
    {
        _config.Area.WidthMm = _config.Area.PhoneWidthMm;
        _config.Area.HeightMm = _config.Area.PhoneHeightMm;
        _config.Area.CenterXMm = Math.Round(_config.Area.PhoneWidthMm * 0.5, 2);
        _config.Area.CenterYMm = Math.Round(_config.Area.PhoneHeightMm * 0.5, 2);
        _config.Area.RotationDegrees = 0.0;

        if (_config.Area.LockAspectRatio)
        {
            EnforceAspectRatioOnArea(preserveWidth: false);
        }

        CommitLiveChange();
    }

    private void OnCenterAreaClick(object sender, RoutedEventArgs e)
    {
        _config.Area.CenterXMm = Math.Round(_config.Area.PhoneWidthMm * 0.5, 2);
        _config.Area.CenterYMm = Math.Round(_config.Area.PhoneHeightMm * 0.5, 2);
        CommitLiveChange();
    }

    private void ApplyAreaPresetMm(double widthMm, double heightMm)
    {
        _config.Area.WidthMm = widthMm;
        _config.Area.HeightMm = heightMm;
        if (_config.Area.LockAspectRatio)
        {
            EnforceAspectRatioOnArea(preserveWidth: true);
        }
        _config.Area.CenterXMm = Math.Round(_config.Area.PhoneWidthMm * 0.5, 2);
        _config.Area.CenterYMm = Math.Round(_config.Area.PhoneHeightMm * 0.5, 2);

        CommitLiveChange();
    }

    private void OnPreset60Click(object sender, RoutedEventArgs e) => ApplyAreaPresetMm(60.0, 33.75);
    private void OnPreset80Click(object sender, RoutedEventArgs e) => ApplyAreaPresetMm(80.0, 45.0);
    private void OnPreset100Click(object sender, RoutedEventArgs e) => ApplyAreaPresetMm(100.0, 56.25);

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _config.Filter.Enabled = FilterEnabledCheck.IsChecked == true;
        ApplyLivePipeline();
        ScheduleAutoSave();
    }

    private void OnFilterSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || MinCutoffSlider is null || BetaSlider is null || DCutoffSlider is null) return;

        _config.Filter.MinCutoff = Math.Round(MinCutoffSlider.Value, 2);
        _config.Filter.Beta = Math.Round(BetaSlider.Value, 3);
        _config.Filter.DCutoff = Math.Round(DCutoffSlider.Value, 2);

        MinCutoffValText.Text = _config.Filter.MinCutoff.ToString("F2", CultureInfo.InvariantCulture);
        BetaValText.Text = _config.Filter.Beta.ToString("F3", CultureInfo.InvariantCulture);
        DCutoffValText.Text = _config.Filter.DCutoff.ToString("F2", CultureInfo.InvariantCulture);

        ApplyLivePipeline();
        ScheduleAutoSave();
    }

    private void OnDeadzoneChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || DeadzoneEnabledCheck is null) return;
        _config.Deadzone.Enabled = DeadzoneEnabledCheck.IsChecked == true;
        ApplyLivePipeline();
        ScheduleAutoSave();
    }

    private void OnDeadzoneSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || DeadzoneRadiusSlider is null || DeadzoneReleaseSlider is null) return;

        _config.Deadzone.RadiusMm = Math.Round(DeadzoneRadiusSlider.Value, 2);
        _config.Deadzone.ReleaseSpeedPxPerSec = Math.Round(DeadzoneReleaseSlider.Value, 0);

        double sensX = _outputRect.Width / Math.Max(0.1, _config.Area.WidthMm);
        double sensY = _outputRect.Height / Math.Max(0.1, _config.Area.HeightMm);
        UpdateDeadzoneLabels(sensX, sensY);

        ApplyLivePipeline();
        ScheduleAutoSave();
    }

    private void UpdateDeadzoneLabels(double sensX, double sensY)
    {
        double avgPxPerMm = 0.5 * (sensX + sensY);
        double approxPx = _config.Deadzone.RadiusMm * avgPxPerMm;
        DeadzoneRadiusValText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"{_config.Deadzone.RadiusMm:F2} mm (~{approxPx:F0} px)");
        DeadzoneReleaseValText.Text = _config.Deadzone.ReleaseSpeedPxPerSec > 0.0
            ? string.Create(CultureInfo.InvariantCulture, $"{_config.Deadzone.ReleaseSpeedPxPerSec:F0} px/s")
            : "Fixed leash";
    }

    private void OnTraySettingChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || MinimizeToTrayCheck is null) return;
        _config.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        ScheduleAutoSave();
    }

    private void OnStartWithWindowsChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || StartWithWindowsCheck is null) return;
        bool want = StartWithWindowsCheck.IsChecked == true;
        if (!StartupManager.TrySetEnabled(want, out string? error))
        {
            SetStatus($"Startup setting failed: {error}", isError: true);
            SyncUiFromState();
        }
        else
        {
            SetStatus(want ? "PocketPad will start minimized with Windows." : "Removed PocketPad from Windows startup.");
        }
    }

    private void OnPortCommit(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (int.TryParse(PortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) &&
            port is >= 1 and <= 65535)
        {
            if (_config.Port != port)
            {
                _config.Port = port;
                StartTcpServer(port);
                _adbManager?.SetPort(port);
                ScheduleAutoSave();
            }
        }
        else
        {
            SyncUiFromState();
        }
    }

    private void OnTogglePauseClick(object sender, RoutedEventArgs e)
    {
        TogglePause();
    }

    private void OnRefreshAdbClick(object sender, RoutedEventArgs e)
    {
        _adbManager?.TriggerRefresh();
        SetStatus("Refreshing USB ADB connection...");
    }

    private void OnResetFullClick(object sender, RoutedEventArgs e)
    {
        _config.Monitor = 0;
        _config.UseOsuPlayfield = false;
        _config.TargetRect = null;
        _config.Area.LockAspectRatio = false;
        _config.Area.InvertX = false;
        _config.Area.InvertY = false;
        _config.Area.RotationDegrees = 0.0;
        _config.Area.WidthMm = _config.Area.PhoneWidthMm;
        _config.Area.HeightMm = _config.Area.PhoneHeightMm;
        _config.Area.CenterXMm = Math.Round(_config.Area.PhoneWidthMm * 0.5, 2);
        _config.Area.CenterYMm = Math.Round(_config.Area.PhoneHeightMm * 0.5, 2);

        _outputRect = _cursorOutput.Monitors.Count > 0
            ? _cursorOutput.Monitors[0].Bounds
            : _cursorOutput.PrimaryMonitor;

        CommitLiveChange();
        SaveConfig(showToast: true);
    }

    private void OnApplyNowClick(object sender, RoutedEventArgs e)
    {
        _autoSaveTimer.Stop();
        ApplyLivePipeline();
        SaveConfig(showToast: true);
    }
}

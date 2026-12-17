using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OsuTouchpad.Receiver;

namespace OsuTouchpad.Settings;

public partial class MainWindow : Window
{
    private readonly string _configPath;
    private readonly CursorOutput _displayProbe;
    private readonly DispatcherTimer _autoSaveTimer;

    private ReceiverConfig _config = new();
    private ScreenRect _outputRect;
    private bool _showPercent;
    private bool _suppressUiEvents = true;

    public MainWindow()
    {
        InitializeComponent();

        CursorOutput.EnsureDpiAware();
        _displayProbe = new CursorOutput();

        _configPath = ResolveConfigPathFromArgs(Environment.GetCommandLineArgs());
        ConfigPathText.Text = $"Config: {_configPath}";

        _autoSaveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(90),
        };
        _autoSaveTimer.Tick += (_, _) =>
        {
            _autoSaveTimer.Stop();
            SaveConfig(showToast: true);
        };

        DisplayCanvas.OutputRectChanged += OnDisplayCanvasChanged;
        PhoneCanvas.AreaChanged += OnPhoneCanvasChanged;

        BuildMonitorPresetButtons();
        LoadFromDisk();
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

    private void BuildMonitorPresetButtons()
    {
        MonitorPresetsPanel.Children.Clear();
        Style chipStyle = (Style)FindResource("ChipButton");

        foreach (MonitorInfo mon in _displayProbe.Monitors)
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
            SetCustomOutputRect(_displayProbe.VirtualDesktop);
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
        _displayProbe.RefreshMetrics();
        DisplayCanvas.SetDisplayLayout(_displayProbe.Monitors, _displayProbe.VirtualDesktop);

        try
        {
            _config = ConfigLoader.LoadOrCreate(_configPath);
        }
        catch (Exception ex)
        {
            _config = new ReceiverConfig();
            SetStatus($"Loaded defaults (config error: {ex.Message})", isError: true);
        }

        // Convert legacy normalized-only configs cleanly into physical mm values for the visual editor.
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
            _displayProbe.Monitors,
            _displayProbe.PrimaryMonitor,
            out _,
            out _);

        if (_config.Area.LockAspectRatio)
        {
            EnforceAspectRatioOnArea(preserveWidth: true);
        }

        SyncUiFromState();
        SetStatus($"Loaded {_configPath}");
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

        SyncUiFromState();
        ScheduleAutoSave();
    }

    private void SelectOsuPlayfield()
    {
        int monIndex = _config.Monitor >= 0 && _config.Monitor < _displayProbe.Monitors.Count
            ? _config.Monitor
            : 0;
        ScreenRect monBounds = _displayProbe.Monitors.Count > 0
            ? _displayProbe.Monitors[monIndex].Bounds
            : _displayProbe.PrimaryMonitor;

        _config.Monitor = monIndex;
        _config.UseOsuPlayfield = true;
        _config.TargetRect = null;
        _outputRect = AreaMapper.ComputeOsuPlayfieldRect(monBounds);

        if (_config.Area.LockAspectRatio)
        {
            EnforceAspectRatioOnArea(preserveWidth: false);
        }

        SyncUiFromState();
        ScheduleAutoSave();
    }

    private void SetCustomOutputRect(ScreenRect rect)
    {
        _outputRect = rect;

        // If the rect exactly matches a monitor, keep config clean (TargetRect = null, Monitor = i).
        int matchedIndex = -1;
        for (int i = 0; i < _displayProbe.Monitors.Count; i++)
        {
            if (_displayProbe.Monitors[i].Bounds == rect)
            {
                matchedIndex = _displayProbe.Monitors[i].Index;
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

        SyncNormalizedFallbackFields();
        SyncUiFromState();
        ScheduleAutoSave();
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

            double sensX = _outputRect.Width / Math.Max(0.1, _config.Area.WidthMm);
            double sensY = _outputRect.Height / Math.Max(0.1, _config.Area.HeightMm);
            SensXText.Text = string.Create(CultureInfo.InvariantCulture, $"{sensX:F1} px/mm");
            SensYText.Text = string.Create(CultureInfo.InvariantCulture, $"{sensY:F1} px/mm");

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
        if (AutoApplyCheck.IsChecked == true)
        {
            _autoSaveTimer.Stop();
            _autoSaveTimer.Start();
        }
        else
        {
            SetStatus("Unsaved changes — click Apply & Save to update receiver.");
        }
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
                SetStatus($"Saved at {DateTime.Now:HH:mm:ss} — receiver hot-reloaded automatically.");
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
        _config.Area.UseMm = true;
        _config.Area.WidthMm = Math.Round(Math.Max(5.0, widthMm), 2);
        if (_config.Area.LockAspectRatio)
        {
            double targetAspect = (double)_outputRect.Width / Math.Max(1, _outputRect.Height);
            _config.Area.HeightMm = Math.Round(Math.Max(5.0, _config.Area.WidthMm / targetAspect), 2);
        }

        SyncNormalizedFallbackFields();
        SyncUiFromState();
        ScheduleAutoSave();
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
        _config.Area.UseMm = true;
        _config.Area.HeightMm = Math.Round(Math.Max(5.0, heightMm), 2);
        if (_config.Area.LockAspectRatio)
        {
            double targetAspect = (double)_outputRect.Width / Math.Max(1, _outputRect.Height);
            _config.Area.WidthMm = Math.Round(Math.Max(5.0, _config.Area.HeightMm * targetAspect), 2);
        }

        SyncNormalizedFallbackFields();
        SyncUiFromState();
        ScheduleAutoSave();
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

        _config.Area.UseMm = true;
        _config.Area.CenterXMm = Math.Round(_showPercent ? (xVal / 100.0) * _config.Area.PhoneWidthMm : xVal, 2);
        _config.Area.CenterYMm = Math.Round(_showPercent ? (yVal / 100.0) * _config.Area.PhoneHeightMm : yVal, 2);
        _config.Area.RotationDegrees = Math.Round(AreaMapper.NormalizeAngleDegrees(rotVal), 1);

        SyncNormalizedFallbackFields();
        SyncUiFromState();
        ScheduleAutoSave();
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

        SyncNormalizedFallbackFields();
        SyncUiFromState();
        ScheduleAutoSave();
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
                SyncNormalizedFallbackFields();
                SyncUiFromState();
                ScheduleAutoSave();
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

        SyncUiFromState();
        ScheduleAutoSave();
    }

    private void OnSimpleOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _config.Area.InvertX = InvertXCheck.IsChecked == true;
        _config.Area.InvertY = InvertYCheck.IsChecked == true;
        ScheduleAutoSave();
    }

    private void OnRotPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && TryParseDouble(tag, out double deg))
        {
            _config.Area.UseMm = true;
            _config.Area.RotationDegrees = deg;
            SyncUiFromState();
            ScheduleAutoSave();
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
        _config.Area.UseMm = true;
        _config.Area.WidthMm = _config.Area.PhoneWidthMm;
        _config.Area.HeightMm = _config.Area.PhoneHeightMm;
        _config.Area.CenterXMm = Math.Round(_config.Area.PhoneWidthMm * 0.5, 2);
        _config.Area.CenterYMm = Math.Round(_config.Area.PhoneHeightMm * 0.5, 2);
        _config.Area.RotationDegrees = 0.0;

        if (_config.Area.LockAspectRatio)
        {
            EnforceAspectRatioOnArea(preserveWidth: false);
        }

        SyncNormalizedFallbackFields();
        SyncUiFromState();
        ScheduleAutoSave();
    }

    private void OnCenterAreaClick(object sender, RoutedEventArgs e)
    {
        _config.Area.UseMm = true;
        _config.Area.CenterXMm = Math.Round(_config.Area.PhoneWidthMm * 0.5, 2);
        _config.Area.CenterYMm = Math.Round(_config.Area.PhoneHeightMm * 0.5, 2);
        SyncNormalizedFallbackFields();
        SyncUiFromState();
        ScheduleAutoSave();
    }

    private void ApplyAreaPresetMm(double widthMm, double heightMm)
    {
        _config.Area.UseMm = true;
        _config.Area.WidthMm = widthMm;
        _config.Area.HeightMm = heightMm;
        if (_config.Area.LockAspectRatio)
        {
            EnforceAspectRatioOnArea(preserveWidth: true);
        }
        _config.Area.CenterXMm = Math.Round(_config.Area.PhoneWidthMm * 0.5, 2);
        _config.Area.CenterYMm = Math.Round(_config.Area.PhoneHeightMm * 0.5, 2);

        SyncNormalizedFallbackFields();
        SyncUiFromState();
        ScheduleAutoSave();
    }

    private void OnPreset60Click(object sender, RoutedEventArgs e) => ApplyAreaPresetMm(60.0, 33.75);
    private void OnPreset80Click(object sender, RoutedEventArgs e) => ApplyAreaPresetMm(80.0, 45.0);
    private void OnPreset100Click(object sender, RoutedEventArgs e) => ApplyAreaPresetMm(100.0, 56.25);

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _config.Filter.Enabled = FilterEnabledCheck.IsChecked == true;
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

        ScheduleAutoSave();
    }

    private void OnPortCommit(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (int.TryParse(PortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) &&
            port is >= 1 and <= 65535)
        {
            _config.Port = port;
            ScheduleAutoSave();
        }
        else
        {
            SyncUiFromState();
        }
    }

    private void OnReloadClick(object sender, RoutedEventArgs e)
    {
        _autoSaveTimer.Stop();
        LoadFromDisk();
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

        _outputRect = _displayProbe.Monitors.Count > 0
            ? _displayProbe.Monitors[0].Bounds
            : _displayProbe.PrimaryMonitor;

        SyncNormalizedFallbackFields();
        SyncUiFromState();
        SaveConfig(showToast: true);
    }

    private void OnApplyNowClick(object sender, RoutedEventArgs e)
    {
        _autoSaveTimer.Stop();
        SaveConfig(showToast: true);
    }
}

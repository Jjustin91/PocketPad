using System.Diagnostics;

namespace OsuTouchpad.Receiver;

public enum AdbLinkState
{
    Unknown = 0,
    AdbMissing = 1,
    WaitingForPhone = 2,
    Unauthorized = 3,
    Ready = 4,
    Error = 5,
}

public readonly record struct AdbDeviceInfo(string Serial, string State);

public readonly record struct AdbStatus(
    AdbLinkState State,
    string Message,
    string? AdbExecutablePath,
    string? ConnectedSerial = null);

/// <summary>
/// Watches for USB-connected Android phones and automatically runs `adb reverse tcp:<port> tcp:<port>`
/// using bundled or system adb.exe so users never have to run manual ADB commands.
/// </summary>
public sealed class AdbManager : IDisposable
{
    private readonly Action<AdbStatus> _onStatusChanged;
    private readonly object _sync = new();
    private readonly HashSet<string> _forwardedSerials = new(StringComparer.Ordinal);
    private readonly ManualResetEventSlim _wakeSignal = new(false);

    private CancellationTokenSource? _cts;
    private Thread? _workerThread;
    private int _port;
    private AdbStatus _lastStatus;
    private bool _disposed;

    public AdbManager(int port, Action<AdbStatus> onStatusChanged)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        ArgumentNullException.ThrowIfNull(onStatusChanged);

        _port = port;
        _onStatusChanged = onStatusChanged;
        _lastStatus = new AdbStatus(AdbLinkState.Unknown, "USB: Checking ADB...", null);
    }

    public AdbStatus CurrentStatus
    {
        get
        {
            lock (_sync)
            {
                return _lastStatus;
            }
        }
    }

    public static string? FindAdbExecutable()
    {
        // 1. Bundled alongside PocketPad.exe (production standalone distribution).
        string bundledSubdir = Path.Combine(AppContext.BaseDirectory, "adb", "adb.exe");
        if (File.Exists(bundledSubdir))
        {
            return bundledSubdir;
        }

        string bundledRoot = Path.Combine(AppContext.BaseDirectory, "adb.exe");
        if (File.Exists(bundledRoot))
        {
            return bundledRoot;
        }

        // 2. System PATH.
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string candidate = Path.Combine(entry, "adb.exe");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }
        }

        // 3. Default Android SDK platform-tools location on Windows.
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string sdkAdb = Path.Combine(localAppData, "Android", "Sdk", "platform-tools", "adb.exe");
            if (File.Exists(sdkAdb))
            {
                return sdkAdb;
            }
        }

        return null;
    }

    /// <summary>
    /// Parses the stdout of `adb devices` into structured (Serial, State) pairs.
    /// </summary>
    public static IReadOnlyList<AdbDeviceInfo> ParseDevicesOutput(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return Array.Empty<AdbDeviceInfo>();
        }

        var list = new List<AdbDeviceInfo>();
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 ||
                trimmed.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("*", StringComparison.Ordinal))
            {
                continue;
            }

            string[] parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                list.Add(new AdbDeviceInfo(parts[0], parts[1]));
            }
        }

        return list;
    }

    public void Start()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_workerThread is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            _workerThread = new Thread(() => RunLoop(_cts.Token))
            {
                Name = "PocketPad-AdbWatcher",
                IsBackground = true,
            };
            _workerThread.Start();
        }
    }

    public void SetPort(int port)
    {
        if (port is < 1 or > 65535)
        {
            return;
        }

        lock (_sync)
        {
            if (_port != port)
            {
                _port = port;
                _forwardedSerials.Clear();
                _wakeSignal.Set();
            }
        }
    }

    public void TriggerRefresh()
    {
        lock (_sync)
        {
            _forwardedSerials.Clear();
            _wakeSignal.Set();
        }
    }

    public void Dispose()
    {
        Thread? threadToJoin;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _cts?.Cancel();
            _wakeSignal.Set();
            threadToJoin = _workerThread;
        }

        if (threadToJoin is not null && Thread.CurrentThread != threadToJoin)
        {
            threadToJoin.Join(TimeSpan.FromSeconds(2));
        }

        lock (_sync)
        {
            _cts?.Dispose();
            _cts = null;
            _workerThread = null;
            _wakeSignal.Dispose();
        }
    }

    private void RunLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            _wakeSignal.Reset();

            try
            {
                PollOnce(token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                PublishStatus(new AdbStatus(AdbLinkState.Error, $"USB ADB error: {ex.Message}", null));
            }

            try
            {
                _wakeSignal.Wait(TimeSpan.FromSeconds(2), token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void PollOnce(CancellationToken token)
    {
        string? adbPath = FindAdbExecutable();
        if (adbPath is null)
        {
            lock (_sync)
            {
                _forwardedSerials.Clear();
            }

            PublishStatus(new AdbStatus(
                AdbLinkState.AdbMissing,
                "USB: adb.exe not found — place adb.exe in the adb\\ folder or install Android Platform Tools",
                null));
            return;
        }

        int port;
        lock (_sync)
        {
            port = _port;
        }

        if (!TryRunAdb(adbPath, "devices", token, out string stdout, out string stderr))
        {
            PublishStatus(new AdbStatus(
                AdbLinkState.Error,
                $"USB: ADB failed ({(string.IsNullOrWhiteSpace(stderr) ? "timeout" : stderr.Trim())})",
                adbPath));
            return;
        }

        IReadOnlyList<AdbDeviceInfo> devices = ParseDevicesOutput(stdout);
        var activeSerials = new HashSet<string>(StringComparer.Ordinal);
        string? firstReadySerial = null;
        bool anyUnauthorized = false;
        bool anyOffline = false;

        foreach (AdbDeviceInfo dev in devices)
        {
            if (string.Equals(dev.State, "device", StringComparison.OrdinalIgnoreCase))
            {
                activeSerials.Add(dev.Serial);
                firstReadySerial ??= dev.Serial;
            }
            else if (string.Equals(dev.State, "unauthorized", StringComparison.OrdinalIgnoreCase))
            {
                anyUnauthorized = true;
            }
            else if (string.Equals(dev.State, "offline", StringComparison.OrdinalIgnoreCase))
            {
                anyOffline = true;
            }
        }

        // Prune disconnected serials so replugging automatically re-applies `adb reverse`.
        lock (_sync)
        {
            _forwardedSerials.RemoveWhere(s => !activeSerials.Contains(s));
        }

        if (activeSerials.Count == 0)
        {
            if (anyUnauthorized)
            {
                PublishStatus(new AdbStatus(
                    AdbLinkState.Unauthorized,
                    "USB: Tap \"Allow USB debugging\" on your phone",
                    adbPath));
            }
            else if (anyOffline)
            {
                PublishStatus(new AdbStatus(
                    AdbLinkState.WaitingForPhone,
                    "USB: Phone offline — unplug and replug USB cable",
                    adbPath));
            }
            else
            {
                PublishStatus(new AdbStatus(
                    AdbLinkState.WaitingForPhone,
                    "USB: Plug in Android phone (USB Debugging ON)",
                    adbPath));
            }

            return;
        }

        // Apply `adb reverse tcp:<port> tcp:<port>` to every newly attached authorized phone.
        foreach (string serial in activeSerials)
        {
            bool needsForward;
            lock (_sync)
            {
                needsForward = !_forwardedSerials.Contains(serial);
            }

            if (needsForward)
            {
                string args = $"-s {serial} reverse tcp:{port} tcp:{port}";
                if (TryRunAdb(adbPath, args, token, out _, out string revErr))
                {
                    lock (_sync)
                    {
                        _forwardedSerials.Add(serial);
                    }
                }
                else
                {
                    PublishStatus(new AdbStatus(
                        AdbLinkState.Error,
                        $"USB: Port forward failed ({revErr.Trim()})",
                        adbPath,
                        serial));
                    return;
                }
            }
        }

        PublishStatus(new AdbStatus(
            AdbLinkState.Ready,
            $"USB Ready · {firstReadySerial} (port {port} forwarded)",
            adbPath,
            firstReadySerial));
    }

    private void PublishStatus(AdbStatus status)
    {
        bool changed;
        lock (_sync)
        {
            changed = _lastStatus != status;
            _lastStatus = status;
        }

        if (changed)
        {
            _onStatusChanged(status);
        }
    }

    private static bool TryRunAdb(
        string adbPath,
        string arguments,
        CancellationToken token,
        out string stdout,
        out string stderr)
    {
        stdout = string.Empty;
        stderr = string.Empty;

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = adbPath,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };

        try
        {
            if (!process.Start())
            {
                return false;
            }

            Task<string> outTask = process.StandardOutput.ReadToEndAsync(token);
            Task<string> errTask = process.StandardError.ReadToEndAsync(token);

            if (!process.WaitForExit(3000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            stdout = outTask.GetAwaiter().GetResult();
            stderr = errTask.GetAwaiter().GetResult();
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            stderr = ex.Message;
            return false;
        }
    }
}

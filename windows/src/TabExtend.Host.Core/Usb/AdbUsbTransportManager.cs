using System.Diagnostics;

namespace TabExtend.Host.Core.Usb;

public sealed record UsbDeviceStatus(
    bool AdbAvailable,
    string? ConnectedSerial,
    bool ReverseTunnelActive,
    string StatusMessage);

/// <summary>
/// Manages zero-internet USB connectivity between Windows and the Galaxy Tab S7+
/// via Android Debug Bridge (adb reverse) and monitors USB connection state.
/// </summary>
public sealed class AdbUsbTransportManager : IAsyncDisposable
{
    private readonly int _controlPort;
    private readonly int _videoPort;
    private CancellationTokenSource? _cts;
    private Task? _monitorTask;

    public UsbDeviceStatus CurrentStatus { get; private set; } = new(false, null, false, "Not started");
    public event Action<UsbDeviceStatus>? StatusChanged;

    public AdbUsbTransportManager(int controlPort = 38601, int videoPort = 38602)
    {
        _controlPort = controlPort;
        _videoPort = videoPort;
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        _monitorTask = MonitorLoopAsync(_cts.Token);
    }

    public async Task<UsbDeviceStatus> RefreshAndBindAsync(CancellationToken ct = default)
    {
        string? adbPath = FindAdbExecutable();
        if (adbPath is null)
        {
            var noAdb = new UsbDeviceStatus(false, null, false,
                "adb.exe not found in PATH or Android SDK Platform-Tools. Install Platform-Tools or use Wi-Fi / USB Accessory.");
            UpdateStatus(noAdb);
            return noAdb;
        }

        var devicesOutput = await RunAdbAsync(adbPath, "devices", ct).ConfigureAwait(false);
        string? serial = ParseFirstAuthorizedDevice(devicesOutput);
        if (serial is null)
        {
            var noDev = new UsbDeviceStatus(true, null, false,
                "Waiting for Galaxy Tab S7+ over USB (enable USB Debugging or connect cable).");
            UpdateStatus(noDev);
            return noDev;
        }

        // Bind adb reverse so Android connects to 127.0.0.1:38601 directly over USB without internet!
        await RunAdbAsync(adbPath, $"-s {serial} reverse tcp:{_controlPort} tcp:{_controlPort}", ct).ConfigureAwait(false);
        await RunAdbAsync(adbPath, $"-s {serial} reverse tcp:{_videoPort} tcp:{_videoPort}", ct).ConfigureAwait(false);

        var ok = new UsbDeviceStatus(true, serial, true, $"USB tunnel active ({serial} -> 127.0.0.1:{_controlPort})");
        UpdateStatus(ok);
        return ok;
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RefreshAndBindAsync(ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
        }
    }

    private void UpdateStatus(UsbDeviceStatus status)
    {
        if (status != CurrentStatus)
        {
            CurrentStatus = status;
            StatusChanged?.Invoke(status);
        }
    }

    private static string? ParseFirstAuthorizedDevice(string output)
    {
        foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
                continue;
            string[] parts = line.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[1].Equals("device", StringComparison.OrdinalIgnoreCase))
                return parts[0];
        }
        return null;
    }

    private static string? FindAdbExecutable()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Android\Sdk\platform-tools\adb.exe"),
            @"C:\Android\platform-tools\adb.exe",
            "adb.exe"
        ];

        foreach (string c in candidates)
        {
            if (Path.IsPathRooted(c))
            {
                if (File.Exists(c)) return c;
            }
            else
            {
                string? pathEnv = Environment.GetEnvironmentVariable("PATH");
                if (pathEnv is null) continue;
                foreach (string dir in pathEnv.Split(';'))
                {
                    string full = Path.Combine(dir.Trim(), c);
                    if (File.Exists(full)) return full;
                }
            }
        }
        return null;
    }

    private static async Task<string> RunAdbAsync(string adbPath, string args, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = adbPath,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        proc.Start();
        string output = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return output;
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            if (_monitorTask is not null)
                try { await _monitorTask.ConfigureAwait(false); } catch { }
            _cts.Dispose();
            _cts = null;
        }
    }
}

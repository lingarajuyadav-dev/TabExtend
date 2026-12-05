using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using TabExtend.Host.Core.Display;
using TabExtend.Host.Core.Networking;
using TabExtend.Host.Core.Security;
using TabExtend.Host.Core.Streaming;
using TabExtend.Host.Core.SystemServices;
using TabExtend.Host.Core.Usb;
using TabExtend.Protocol;

namespace TabExtend.Host.App;

public partial class MainWindow : Window, IPairingApprover
{
    private string _dataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "TabExtend");

    private HostIdentity? _identity;
    private CertificateManager? _certMgr;
    private TrustedDeviceStore? _trustedStore;
    private DiscoveryResponder? _discovery;
    private HostServer? _server;
    private StreamCoordinator? _coordinator;
    private AdbUsbTransportManager? _usbManager;
    private readonly VirtualDisplayController _virtualDisplay = new();
    private bool _serverRunning;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
        }
        catch
        {
            // Fall back to LocalApplicationData if ProgramData is not writable without elevation.
            _dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TabExtend");
            Directory.CreateDirectory(_dataDir);
        }

        _identity = new HostIdentity(_dataDir);
        _certMgr = new CertificateManager(_dataDir);
        _trustedStore = new TrustedDeviceStore(_dataDir);
        _coordinator = new StreamCoordinator();
        _coordinator.TelemetryUpdated += t => Dispatcher.Invoke(() => UpdateTelemetryUi(t));
        _coordinator.StatusChanged += msg => Dispatcher.Invoke(() => FooterText.Text = msg);

        _usbManager = new AdbUsbTransportManager();
        _usbManager.StatusChanged += s => Dispatcher.Invoke(() => UsbStatusText.Text = $"USB: {s.StatusMessage}");
        _usbManager.Start();

        AutoStartCheck.IsChecked = StartupManager.IsAutoStartEnabled();
        RefreshTrustedDevices();
        RefreshDiagnostics();
        StartHostServices();
    }

    private void StartHostServices()
    {
        if (_serverRunning || _identity is null || _certMgr is null || _trustedStore is null || _coordinator is null)
            return;

        var cert = _certMgr.GetOrCreateCertificate(_identity.HostName);
        string fp = CertificateManager.GetSha256Fingerprint(cert);

        _server = new HostServer(_identity, cert, _trustedStore, this, _coordinator);
        _server.IsVirtualDisplayReady = _virtualDisplay.IsDriverInstalled();
        _server.SessionAuthenticated += s => Dispatcher.Invoke(() =>
        {
            ClientInfoText.Text = $"Connected: {s.Info?.DeviceName} ({s.Info?.DeviceModel})\nIP: {s.Info?.RemoteAddress} • Mode: {s.Info?.TransportMode}";
            RefreshTrustedDevices();
        });
        _server.SessionDisconnected += _ => Dispatcher.Invoke(() =>
        {
            ClientInfoText.Text = "No tablet connected. Open TabExtend on your Galaxy Tab S7+.";
            StreamTelemetryText.Text = "Stream: Idle";
            StopStreamButton.IsEnabled = false;
        });
        _server.Start();

        _discovery = new DiscoveryResponder(() => new DiscoveryAnnouncement(
            ProtocolConstants.ProtocolVersion,
            _identity.HostId,
            _identity.HostName,
            _server.BoundControlPort,
            ProtocolConstants.VideoUdpPort,
            fp,
            _virtualDisplay.IsDriverInstalled(),
            SupportsHevc: true,
            Environment.OSVersion.VersionString,
            DiscoveryResponder.GetLocalIPv4Addresses()));
        _discovery.Start();

        _serverRunning = true;
        HostStatusText.Text = $"Listening :{ _server.BoundControlPort }";
        HostSubtitleText.Text = $"PC: {_identity.HostName}  |  IPs: {string.Join(", ", DiscoveryResponder.GetLocalIPv4Addresses())}  |  FP: {fp[..12]}...";
        ToggleServerButton.Content = "Stop Host";
    }

    private async Task StopHostServicesAsync()
    {
        if (!_serverRunning) return;
        _serverRunning = false;
        if (_discovery is not null) { await _discovery.DisposeAsync(); _discovery = null; }
        if (_server is not null) { await _server.DisposeAsync(); _server = null; }
        HostStatusText.Text = "Stopped";
        ToggleServerButton.Content = "Start Host";
    }

    public Task<bool> RequestApprovalAsync(PairingPromptContext context, CancellationToken ct)
    {
        return Dispatcher.InvokeAsync(() =>
        {
            var result = MessageBox.Show(
                this,
                $"Approve pairing request from:\n\n" +
                $"Device: {context.DeviceName} ({context.DeviceModel})\n" +
                $"Address: {context.RemoteAddress}\n\n" +
                $"Verification Code: {context.SixDigitCode}\n\n" +
                $"Confirm this 6-digit code matches your Galaxy Tab S7+ screen.",
                "TabExtend — New Device Pairing Request",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            return result == MessageBoxResult.Yes;
        }).Task;
    }

    private void UpdateTelemetryUi(StreamTelemetrySnapshot t)
    {
        StopStreamButton.IsEnabled = t.IsStreaming;
        if (!t.IsStreaming)
        {
            StreamTelemetryText.Text = "Stream: Idle";
            return;
        }
        StreamTelemetryText.Text =
            $"Streaming {t.Width}x{t.Height} @ {t.ActualSendFps:F1}/{t.TargetFps} FPS\n" +
            $"Encoder: {t.EncoderName}\n" +
            $"Bitrate: {t.CurrentBitrateBps / 1_000_000.0:F2} Mbps  |  Client FPS: {t.ClientFps:F1}\n" +
            $"Decode: {t.ClientDecodeLatencyMs:F1} ms  |  Loss: {t.PacketLossRate * 100f:F2}%";
    }

    private (int Width, int Height, int Hz) ReadSelectedDisplayConfig()
    {
        string resTag = (ResolutionCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "1920x1200";
        string[] parts = resTag.Split('x');
        int w = int.Parse(parts[0]);
        int h = int.Parse(parts[1]);
        int hz = int.Parse((RefreshRateCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "60");
        return (w, h, hz);
    }

    private void OnAttachVirtualDisplayClick(object sender, RoutedEventArgs e)
    {
        var (w, h, hz) = ReadSelectedDisplayConfig();
        bool ok = _virtualDisplay.PlugVirtualMonitor(w, h, hz);
        RefreshDiagnostics();
        MessageBox.Show(
            this,
            ok
                ? $"Virtual extended monitor attached at {w}x{h} @ {hz} Hz.\nOpen Windows Display Settings -> 'Extend these displays' if not already extended."
                : "Could not reach TabExtend Virtual Display Driver.\nRun scripts/install-driver.ps1 as Administrator first.",
            "Virtual Display",
            MessageBoxButton.OK,
            ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void OnDetachVirtualDisplayClick(object sender, RoutedEventArgs e)
    {
        _virtualDisplay.UnplugVirtualMonitor();
        RefreshDiagnostics();
    }

    private async void OnBindUsbClick(object sender, RoutedEventArgs e)
    {
        if (_usbManager is null) return;
        var st = await _usbManager.RefreshAndBindAsync();
        UsbStatusText.Text = $"USB: {st.StatusMessage}";
    }

    private async void OnStopStreamClick(object sender, RoutedEventArgs e)
    {
        if (_coordinator is not null)
            await _coordinator.StopActiveStreamAsync();
    }

    private async void OnToggleServerClick(object sender, RoutedEventArgs e)
    {
        if (_serverRunning)
            await StopHostServicesAsync();
        else
            StartHostServices();
    }

    private void OnRevokeDeviceClick(object sender, RoutedEventArgs e)
    {
        if (TrustedDevicesList.SelectedIndex >= 0 &&
            TrustedDevicesList.Tag is List<TrustedDeviceRecord> list &&
            TrustedDevicesList.SelectedIndex < list.Count &&
            _trustedStore is not null)
        {
            _trustedStore.Revoke(list[TrustedDevicesList.SelectedIndex].DeviceId);
            RefreshTrustedDevices();
        }
    }

    private void OnAutoStartChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        StartupManager.SetAutoStart(AutoStartCheck.IsChecked == true);
    }

    private void OnRefreshDiagnosticsClick(object sender, RoutedEventArgs e) => RefreshDiagnostics();

    private void RefreshTrustedDevices()
    {
        if (_trustedStore is null) return;
        TrustedDevicesList.ItemsSource = _trustedStore.GetAll()
            .Select(d => $"{d.DeviceName} ({d.DeviceModel}) - {d.DeviceId[..Math.Min(8, d.DeviceId.Length)]}")
            .ToList();
        TrustedDevicesList.Tag = _trustedStore.GetAll().ToList();
    }

    private void RefreshDiagnostics()
    {
        var report = DiagnosticsService.Collect();
        DriverStatusText.Text = report.VirtualDisplayDriverDetected
            ? $"Driver: Installed ({report.ActiveMonitorCount} active Windows display(s))"
            : "Driver: Not installed (run scripts/install-driver.ps1 as Administrator)";

        var sb = new StringBuilder();
        sb.AppendLine($"OS Version        : {report.OsVersion}");
        sb.AppendLine($"Network Up        : {report.NetworkUp}");
        sb.AppendLine($"Local IPv4s       : {string.Join(", ", report.LocalIpv4Addresses)}");
        sb.AppendLine($"Control Port (TLS): {ProtocolConstants.ControlTcpPort}");
        sb.AppendLine($"Video Port (UDP)  : {ProtocolConstants.VideoUdpPort}");
        sb.AppendLine($"Discovery (UDP)   : {ProtocolConstants.DiscoveryUdpPort} + mDNS {ProtocolConstants.MdnsServiceType}");
        sb.AppendLine($"IDD Driver        : {(report.VirtualDisplayDriverDetected ? "Detected" : "Not Installed")}");
        sb.AppendLine($"NativeEngine DLL  : {(report.NativeEngineDllLoaded ? "Loaded" : "Missing (build TabExtend.NativeEngine.vcxproj)")}");
        sb.AppendLine($"HW H.264 Encoder  : {(report.HardwareH264Available ? "Yes" : "No")} ({report.HardwareH264Encoder})");
        sb.AppendLine($"HW HEVC Encoder   : {(report.HardwareHevcAvailable ? "Yes" : "No")} ({report.HardwareHevcEncoder})");
        sb.AppendLine();
        sb.AppendLine("Active Windows Monitors:");
        foreach (var m in VirtualDisplayController.EnumerateMonitors())
        {
            sb.AppendLine($"  - {m.DeviceName} | {m.FriendlyName} | {m.Width}x{m.Height} @ ({m.Left},{m.Top}) | Primary={m.IsPrimary} | TabExtend={m.IsTabExtendVirtual}");
        }
        DiagnosticsBox.Text = sb.ToString();
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_usbManager is not null) await _usbManager.DisposeAsync();
        if (_coordinator is not null) await _coordinator.DisposeAsync();
        await StopHostServicesAsync();
    }
}

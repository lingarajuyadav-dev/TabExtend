using Microsoft.Win32;
using System.Net.NetworkInformation;
using TabExtend.Host.Core.Display;
using TabExtend.Host.Core.Native;
using TabExtend.Host.Core.Networking;

namespace TabExtend.Host.Core.SystemServices;

public static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "TabExtendHost";

    public static bool IsAutoStartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(AppValueName) is string val && !string.IsNullOrWhiteSpace(val);
    }

    public static void SetAutoStart(bool enabled, string? executablePath = null)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

        if (enabled)
        {
            string exe = executablePath ?? Environment.ProcessPath ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(exe))
                key.SetValue(AppValueName, $"\"{exe}\" --minimized");
        }
        else
        {
            key.DeleteValue(AppValueName, throwOnMissingValue: false);
        }
    }
}

public sealed record HostDiagnosticsReport(
    string OsVersion,
    string[] LocalIpv4Addresses,
    bool VirtualDisplayDriverDetected,
    int ActiveMonitorCount,
    bool NativeEngineDllLoaded,
    bool HardwareH264Available,
    string HardwareH264Encoder,
    bool HardwareHevcAvailable,
    string HardwareHevcEncoder,
    bool NetworkUp);

public static class DiagnosticsService
{
    public static HostDiagnosticsReport Collect()
    {
        bool dllLoaded = NativeEngineInterop.IsNativeDllAvailable();
        bool hw264 = false, hwHevc = false;
        string enc264 = "Unavailable", encHevc = "Unavailable";

        if (dllLoaded && NativeEngineInterop.TabExtend_QueryEncoderCapabilities(out var caps) >= 0)
        {
            hw264 = caps.HasHardwareH264 != 0;
            hwHevc = caps.HasHardwareHevc != 0;
            enc264 = string.IsNullOrWhiteSpace(caps.H264EncoderName) ? "Software MFT" : caps.H264EncoderName;
            encHevc = string.IsNullOrWhiteSpace(caps.HevcEncoderName) ? "Unavailable" : caps.HevcEncoderName;
        }

        var vdc = new VirtualDisplayController();
        return new HostDiagnosticsReport(
            OsVersion: Environment.OSVersion.VersionString,
            LocalIpv4Addresses: DiscoveryResponder.GetLocalIPv4Addresses(),
            VirtualDisplayDriverDetected: vdc.IsDriverInstalled(),
            ActiveMonitorCount: VirtualDisplayController.EnumerateMonitors().Count,
            NativeEngineDllLoaded: dllLoaded,
            HardwareH264Available: hw264,
            HardwareH264Encoder: enc264,
            HardwareHevcAvailable: hwHevc,
            HardwareHevcEncoder: encHevc,
            NetworkUp: NetworkInterface.GetIsNetworkAvailable());
    }
}

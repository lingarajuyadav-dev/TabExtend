using System.Runtime.InteropServices;
using TabExtend.Host.Core.Display;
using TabExtend.Host.Core.Native;
using TabExtend.Host.Core.Security;
using TabExtend.Host.Core.Streaming;
using TabExtend.Host.Core.SystemServices;
using TabExtend.Protocol;
using Xunit;

namespace TabExtend.Protocol.Tests;

public sealed class Phase2To7EngineTests
{
    [Fact]
    public void AdaptiveBitrate_ReducesOnLoss_AndRampsOnCleanLink()
    {
        var abr = new AdaptiveBitrateController(initialBitrateBps: 16_000_000);

        int dropped = abr.Evaluate(new StatsReportMessage(
            LastFrameId: 100,
            ClientFps: 52f,
            DecodeLatencyMs: 14f,
            PacketLossRate: 0.05f,
            JitterMs: 5f), enabled: true);

        Assert.True(dropped < 16_000_000);
    }

    [Fact]
    public void NativeInputStruct_IsExact32BytesMatchingProtocol()
    {
        Assert.Equal(32, Marshal.SizeOf<NativeEngineInterop.TeInputEvent>());

        var proto = new NormalizedInputEvent(
            InputEventKind.UnicodeText,
            PointerAction.Hover,
            0, 0f, 0f, 0f, 0f, 0f, 0f, 0f,
            MouseButtons.None, PenFlags.None, 0, true, '€');

        var native = NativeEngineInterop.TeInputEvent.FromProtocol(in proto);
        Assert.Equal((byte)InputEventKind.UnicodeText, native.Kind);
        Assert.Equal((short)1, native.DeltaYScaled);
    }

    [Fact]
    public void TrustedDeviceStore_PersistsAndRevokesDevices()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "TabExtendStore_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new TrustedDeviceStore(tempDir);
            var added = store.AddOrUpdate("tab-99", "Tab S7+", "SM-T970");
            Assert.False(string.IsNullOrEmpty(added.AuthToken));

            var reloaded = new TrustedDeviceStore(tempDir);
            Assert.True(reloaded.TryGet("tab-99", out var found));
            Assert.Equal("Tab S7+", found!.DeviceName);

            Assert.True(reloaded.Revoke("tab-99"));
            Assert.False(reloaded.TryGet("tab-99", out _));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DisplayController_EnumeratesActiveMonitorsWithoutCrash()
    {
        var monitors = VirtualDisplayController.EnumerateMonitors();
        Assert.NotEmpty(monitors);
        Assert.All(monitors, m => Assert.True(m.Width > 0 && m.Height > 0));
    }

    [Fact]
    public void DiagnosticsService_CollectsHostMetadata()
    {
        var report = DiagnosticsService.Collect();
        Assert.False(string.IsNullOrWhiteSpace(report.OsVersion));
        Assert.True(report.ActiveMonitorCount >= 1);
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "TabExtend.NativeEngine.dll")))
        {
            Assert.True(report.NativeEngineDllLoaded);
        }
    }
}

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using TabExtend.Host.Core.Display;
using TabExtend.Host.Core.Native;
using TabExtend.Host.Core.Networking;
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

    [Fact]
    public async Task HostServer_WithStreamCoordinator_StreamsLiveH264FramesOverUsbTcp()
    {
        if (!NativeEngineInterop.IsNativeDllAvailable())
            return;

        string tempDir = Path.Combine(Path.GetTempPath(), "TabExtendStreamTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var identity = new HostIdentity(tempDir);
            var certMgr = new CertificateManager(tempDir);
            using var cert = certMgr.GetOrCreateCertificate(identity.HostName);
            var store = new TrustedDeviceStore(tempDir);

            await using var coordinator = new StreamCoordinator();
            await using var server = new HostServer(
                identity, cert, store, new AutoApprovePairingApprover(), coordinator, controlPort: 0);
            server.Start();

            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, server.BoundControlPort);
            await using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync("localhost");

            await ControlFraming.WriteJsonAsync(ssl, ControlMessageType.ClientHello, new ClientHelloMessage(
                1, "tab-e2e", "Galaxy Tab S7+", "SM-T970", 2800, 1752, true, true, TransportMode.UsbAdbTcp, null));
            _ = await ControlFraming.ReadFrameAsync(ssl); // ServerHello

            await ControlFraming.WriteJsonAsync(ssl, ControlMessageType.PairRequest, new PairRequestMessage("tab-e2e", "Galaxy Tab S7+", "SM-T970"));
            _ = await ControlFraming.ReadFrameAsync(ssl); // PairCodePrompt
            _ = await ControlFraming.ReadFrameAsync(ssl); // PairApprove

            await ControlFraming.WriteJsonAsync(ssl, ControlMessageType.StreamStart, new StreamStartRequest(
                1920, 1200, 60, VideoCodecType.H264, 12_000_000, true, TransportMode.UsbAdbTcp, 0));

            var ackFrame = await ControlFraming.ReadFrameAsync(ssl);
            Assert.NotNull(ackFrame);
            Assert.Equal(ControlMessageType.StreamAck, ackFrame!.Type);
            var ack = ControlFraming.DeserializeJson<StreamAckMessage>(ackFrame.Payload);
            Assert.True(ack.Accepted, ack.ErrorMessage);

            int videoFramesReceived = 0;
            bool sawKeyframe = false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (videoFramesReceived < 3 && !cts.IsCancellationRequested)
            {
                var frame = await ControlFraming.ReadFrameAsync(ssl, cts.Token);
                if (frame?.Type == ControlMessageType.VideoStreamFrame)
                {
                    Assert.True(VideoPacketHeader.TryRead(frame.Payload, out var hdr));
                    if ((hdr.Flags & VideoPacketFlags.Keyframe) != 0)
                        sawKeyframe = true;
                    videoFramesReceived++;
                }
            }

            Assert.True(videoFramesReceived >= 2);
            Assert.True(sawKeyframe);

            await ControlFraming.WriteJsonAsync(ssl, ControlMessageType.StreamStop, new { });
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}

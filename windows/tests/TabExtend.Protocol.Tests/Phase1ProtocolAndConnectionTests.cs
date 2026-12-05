using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using TabExtend.Host.Core.Networking;
using TabExtend.Host.Core.Security;
using TabExtend.Protocol;
using Xunit;

namespace TabExtend.Protocol.Tests;

public sealed class Phase1ProtocolAndConnectionTests
{
    [Fact]
    public async Task ControlFraming_RoundTrips_JsonAndBinaryFrames()
    {
        using var ms = new MemoryStream();
        var hello = new ClientHelloMessage(
            ProtocolConstants.ProtocolVersion,
            "dev-1",
            "Galaxy Tab S7+",
            "SM-T970",
            2800,
            1752,
            SupportsHevc: true,
            SupportsStylus: true,
            TransportMode.WiFiUdp,
            ExistingAuthToken: null);

        await ControlFraming.WriteJsonAsync(ms, ControlMessageType.ClientHello, hello);
        ms.Position = 0;

        var frame = await ControlFraming.ReadFrameAsync(ms);
        Assert.NotNull(frame);
        Assert.Equal(ControlMessageType.ClientHello, frame!.Type);

        var decoded = ControlFraming.DeserializeJson<ClientHelloMessage>(frame.Payload);
        Assert.Equal(hello, decoded);
    }

    [Fact]
    public void VideoPacket_EncryptDecrypt_DetectsTampering()
    {
        byte[] key = CryptoHelper.GenerateRandomBytes(ProtocolConstants.Aes128KeySize);
        byte[] salt = CryptoHelper.GenerateRandomBytes(ProtocolConstants.SessionSaltSize);
        using var aes = new AesGcm(key, ProtocolConstants.AesGcmTagSize);

        byte[] nal = [0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x21, 0xFF];
        var header = new VideoPacketHeader(
            VideoPacketFlags.Keyframe | VideoPacketFlags.EndOfFrame,
            VideoCodecType.H264,
            FrameId: 42,
            PacketIndex: 0,
            PacketCount: 1,
            TimestampUs: 123456789UL,
            PayloadLength: (ushort)nal.Length);

        byte[] datagram = new byte[ProtocolConstants.VideoHeaderSize + nal.Length + ProtocolConstants.AesGcmTagSize];
        int written = CryptoHelper.EncryptVideoPacket(aes, salt, header, nal, datagram);
        Assert.Equal(datagram.Length, written);

        byte[] plaintext = new byte[nal.Length];
        Assert.True(CryptoHelper.TryDecryptVideoPacket(aes, salt, datagram, out var outHeader, plaintext, out int decLen));
        Assert.Equal(nal.Length, decLen);
        Assert.Equal(nal, plaintext);
        Assert.Equal(42u, outHeader.FrameId);

        // Tamper with payload byte -> GCM auth must fail.
        datagram[ProtocolConstants.VideoHeaderSize + 2] ^= 0x55;
        Assert.False(CryptoHelper.TryDecryptVideoPacket(aes, salt, datagram, out _, plaintext, out _));
    }

    [Fact]
    public void InputEvents_BatchRoundTrip_PreservesPenTouchAndKeyboard()
    {
        NormalizedInputEvent[] events =
        [
            new(InputEventKind.PenSample, PointerAction.Move, 1, 0.525f, 0.310f, 0.78f, 12.5f, -4.0f, 0f, 0f,
                MouseButtons.None, PenFlags.InRange | PenFlags.InContact | PenFlags.Barrel, 0, false, 0),
            new(InputEventKind.TouchContact, PointerAction.Down, 3, 0.12f, 0.88f, 1.0f, 0f, 0f, 0f, 0f,
                MouseButtons.Left, PenFlags.None, 0, false, 0),
            new(InputEventKind.MouseScroll, PointerAction.Move, 0, 0.5f, 0.5f, 0f, 0f, 0f, 0f, -2.5f,
                MouseButtons.None, PenFlags.None, 0, false, 0),
            new(InputEventKind.KeyEvent, PointerAction.Hover, 0, 0f, 0f, 0f, 0f, 0f, 0f, 0f,
                MouseButtons.None, PenFlags.None, 0x41, true, 0),
            new(InputEventKind.UnicodeText, PointerAction.Hover, 0, 0f, 0f, 0f, 0f, 0f, 0f, 0f,
                MouseButtons.None, PenFlags.None, 0, true, 'Ω')
        ];

        byte[] batch = NormalizedInputEvent.SerializeBatch(events);
        var decoded = NormalizedInputEvent.DeserializeBatch(batch);
        Assert.Equal(events.Length, decoded.Length);
        Assert.Equal(events[0].Pressure, decoded[0].Pressure, 3);
        Assert.Equal(PenFlags.InRange | PenFlags.InContact | PenFlags.Barrel, decoded[0].PenFlags);
        Assert.Equal(events[2].DeltaY, decoded[2].DeltaY, 2);
        Assert.Equal((ushort)0x41, decoded[3].VirtualKey);
        Assert.True(decoded[3].IsKeyDown);
        Assert.Equal((uint)'Ω', decoded[4].UnicodeCodePoint);
    }

    [Fact]
    public async Task DiscoveryResponder_RespondsToUdpProbe()
    {
        await using var responder = new DiscoveryResponder(
            () => new DiscoveryAnnouncement(
                ProtocolConstants.ProtocolVersion,
                "host-123",
                "TestLaptop",
                38601,
                38602,
                "ABCD",
                VirtualDisplayAvailable: true,
                SupportsHevc: true,
                OsVersion: "Windows 11",
                LocalAddresses: ["127.0.0.1"]),
            udpPort: 0);

        responder.Start();

        using var client = new UdpClient(AddressFamily.InterNetwork);
        byte[] probe = DiscoveryResponder.BuildProbePacket("tab-1", "nonce1");
        await client.SendAsync(probe, new IPEndPoint(IPAddress.Loopback, responder.BoundUdpPort));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var recv = await client.ReceiveAsync(cts.Token);
        Assert.True(DiscoveryResponder.TryParseAnnouncement(recv.Buffer, out var announcement));
        Assert.NotNull(announcement);
        Assert.Equal("host-123", announcement!.HostId);
        Assert.Equal("TestLaptop", announcement.HostName);
    }

    [Fact]
    public async Task HostServer_PairsNewDevice_AndAuthenticatesReconnectWithHmac()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "TabExtendTests_" + Guid.NewGuid().ToString("N"));
        try
        {
            var identity = new HostIdentity(tempDir);
            var certMgr = new CertificateManager(tempDir);
            using var cert = certMgr.GetOrCreateCertificate(identity.HostName);
            var store = new TrustedDeviceStore(tempDir);
            string expectedFp = CertificateManager.GetSha256Fingerprint(cert);

            await using var server = new HostServer(
                identity,
                cert,
                store,
                new AutoApprovePairingApprover(),
                streamHandler: null,
                controlPort: 0);
            server.IsVirtualDisplayReady = true;
            server.Start();

            string issuedToken;
            // 1. First connection: interactive pairing
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, server.BoundControlPort);
                await using var ssl = new SslStream(tcp.GetStream(), false, (_, c, _, _) =>
                    c is not null && CertificateManager.GetSha256Fingerprint(new System.Security.Cryptography.X509Certificates.X509Certificate2(c)) == expectedFp);
                await ssl.AuthenticateAsClientAsync("localhost");

                await ControlFraming.WriteJsonAsync(ssl, ControlMessageType.ClientHello, new ClientHelloMessage(
                    1, "tab-s7-001", "My Tab S7+", "SM-T970", 2800, 1752, true, true, TransportMode.WiFiUdp, null));

                var srvHello = ControlFraming.DeserializeJson<ServerHelloMessage>((await ControlFraming.ReadFrameAsync(ssl))!.Payload);
                Assert.True(srvHello.PairingRequired);

                await ControlFraming.WriteJsonAsync(ssl, ControlMessageType.PairRequest, new PairRequestMessage(
                    "tab-s7-001", "My Tab S7+", "SM-T970"));

                var codeFrame = await ControlFraming.ReadFrameAsync(ssl);
                Assert.Equal(ControlMessageType.PairCodePrompt, codeFrame!.Type);
                var prompt = ControlFraming.DeserializeJson<PairCodePromptMessage>(codeFrame.Payload);
                Assert.Equal(6, prompt.SixDigitCode.Length);

                var approveFrame = await ControlFraming.ReadFrameAsync(ssl);
                Assert.Equal(ControlMessageType.PairApprove, approveFrame!.Type);
                var approved = ControlFraming.DeserializeJson<PairApproveMessage>(approveFrame.Payload);
                Assert.False(string.IsNullOrEmpty(approved.AuthToken));
                issuedToken = approved.AuthToken;
            }

            // 2. Second connection: HMAC challenge-response without pairing prompt
            using (var tcp2 = new TcpClient())
            {
                await tcp2.ConnectAsync(IPAddress.Loopback, server.BoundControlPort);
                await using var ssl2 = new SslStream(tcp2.GetStream(), false, (_, _, _, _) => true);
                await ssl2.AuthenticateAsClientAsync("localhost");

                await ControlFraming.WriteJsonAsync(ssl2, ControlMessageType.ClientHello, new ClientHelloMessage(
                    1, "tab-s7-001", "My Tab S7+", "SM-T970", 2800, 1752, true, true, TransportMode.WiFiUdp, issuedToken));

                var srvHello2 = ControlFraming.DeserializeJson<ServerHelloMessage>((await ControlFraming.ReadFrameAsync(ssl2))!.Payload);
                Assert.False(srvHello2.PairingRequired);
                Assert.NotNull(srvHello2.AuthChallengeNonce);

                string hmac = CryptoHelper.ComputeHmacSha256Base64(issuedToken, srvHello2.AuthChallengeNonce!);
                await ControlFraming.WriteJsonAsync(ssl2, ControlMessageType.AuthTokenResponse,
                    new AuthTokenResponseMessage("tab-s7-001", hmac));

                var approve2 = await ControlFraming.ReadFrameAsync(ssl2);
                Assert.Equal(ControlMessageType.PairApprove, approve2!.Type);

                // Heartbeat Ping/Pong
                await ControlFraming.WriteJsonAsync(ssl2, ControlMessageType.Ping, new PingMessage(12345L, 7));
                var pongFrame = await ControlFraming.ReadFrameAsync(ssl2);
                Assert.Equal(ControlMessageType.Pong, pongFrame!.Type);
                var pong = ControlFraming.DeserializeJson<PongMessage>(pongFrame.Payload);
                Assert.Equal(7u, pong.Sequence);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}

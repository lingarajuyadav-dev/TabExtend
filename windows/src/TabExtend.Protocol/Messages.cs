namespace TabExtend.Protocol;

public sealed record DiscoveryProbe(
    int ProtocolVersion,
    string ClientId,
    string Nonce);

public sealed record DiscoveryAnnouncement(
    int ProtocolVersion,
    string HostId,
    string HostName,
    int ControlPort,
    int VideoPort,
    string TlsFingerprintSha256,
    bool VirtualDisplayAvailable,
    bool SupportsHevc,
    string OsVersion,
    string[] LocalAddresses);

public sealed record ClientHelloMessage(
    int ProtocolVersion,
    string DeviceId,
    string DeviceName,
    string DeviceModel,
    int NativeWidth,
    int NativeHeight,
    bool SupportsHevc,
    bool SupportsStylus,
    TransportMode TransportMode,
    string? ExistingAuthToken);

public sealed record ServerHelloMessage(
    int ProtocolVersion,
    string HostId,
    string HostName,
    bool PairingRequired,
    bool Authenticated,
    bool VirtualDisplayReady,
    bool SupportsHevc,
    string EncoderName,
    string? AuthChallengeNonce);

public sealed record PairRequestMessage(
    string DeviceId,
    string DeviceName,
    string DeviceModel);

public sealed record PairCodePromptMessage(
    string PairingSessionId,
    string SixDigitCode);

public sealed record PairApproveMessage(
    string PairingSessionId,
    string AuthToken);

public sealed record PairRejectMessage(
    string Reason);

public sealed record AuthTokenChallengeMessage(
    string NonceBase64);

public sealed record AuthTokenResponseMessage(
    string DeviceId,
    string HmacBase64);

public sealed record StreamStartRequest(
    int Width,
    int Height,
    int TargetFps,
    VideoCodecType Codec,
    int InitialBitrateBps,
    bool AdaptiveBitrate,
    TransportMode TransportMode,
    int ClientVideoUdpPort);

public sealed record StreamAckMessage(
    bool Accepted,
    int Width,
    int Height,
    int ActualFps,
    VideoCodecType Codec,
    string? SessionKeyBase64,
    string? SessionSaltBase64,
    string? ErrorMessage);

public sealed record StreamConfigUpdateMessage(
    int? Width = null,
    int? Height = null,
    int? TargetFps = null,
    int? BitrateBps = null,
    VideoCodecType? Codec = null);

public sealed record StatsReportMessage(
    uint LastFrameId,
    float ClientFps,
    float DecodeLatencyMs,
    float PacketLossRate,
    float JitterMs);

public sealed record PingMessage(long TimestampUtcTicks, uint Sequence);
public sealed record PongMessage(long ClientTimestampUtcTicks, long ServerTimestampUtcTicks, uint Sequence);
public sealed record ErrorMessage(string Code, string Message);

public static class DisplayPresets
{
    public static (int Width, int Height) GetDimensions(DisplayPreset preset, bool portrait = false)
    {
        var (w, h) = preset switch
        {
            DisplayPreset.Hd1280x800 => (1280, 800),
            DisplayPreset.Wuxga1920x1200 => (1920, 1200),
            DisplayPreset.Wqxga2560x1600 => (2560, 1600),
            DisplayPreset.Native2800x1752 => (2800, 1752),
            _ => (1920, 1200)
        };
        return portrait ? (h, w) : (w, h);
    }
}

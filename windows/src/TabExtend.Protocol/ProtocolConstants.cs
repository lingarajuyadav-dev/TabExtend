namespace TabExtend.Protocol;

public static class ProtocolConstants
{
    public const int ProtocolVersion = 1;

    public const int DiscoveryUdpPort = 38600;
    public const int ControlTcpPort = 38601;
    public const int VideoUdpPort = 38602;
    public const int InputUdpPort = 38603;

    public const string MdnsServiceType = "_tabextend._tcp";

    public const ushort ControlMagic = 0x5854; // 'T', 'X' little-endian
    public const ushort VideoMagic = 0x5654;   // 'T', 'V' little-endian
    public const uint DiscoveryMagic = 0x50445854; // 'T','X','D','P'

    public const int ControlHeaderSize = 8;
    public const int MaxControlPayloadSize = 1024 * 1024; // 1 MiB

    public const int VideoHeaderSize = 24;
    public const int MaxVideoPayloadPerDatagram = 1340; // Fits safely inside 1500-byte Ethernet MTU with header + 16B GCM tag
    public const int AesGcmTagSize = 16;
    public const int AesGcmNonceSize = 12;
    public const int Aes128KeySize = 16;
    public const int SessionSaltSize = 4;
}

public enum ControlMessageType : byte
{
    ClientHello = 0x01,
    ServerHello = 0x02,
    PairRequest = 0x03,
    PairCodePrompt = 0x04,
    PairApprove = 0x05,
    PairReject = 0x06,
    AuthTokenChallenge = 0x07,
    AuthTokenResponse = 0x08,

    StreamStart = 0x10,
    StreamStop = 0x11,
    StreamConfigUpdate = 0x12,
    RequestIdr = 0x13,
    StatsReport = 0x14,
    StreamAck = 0x15,

    InputEventBatch = 0x20,
    VideoStreamFrame = 0x21, // Used when video is multiplexed over USB TCP/AOA stream

    Ping = 0x30,
    Pong = 0x31,
    Error = 0x7F
}

[Flags]
public enum ControlFrameFlags : byte
{
    None = 0,
    RequiresAck = 1 << 0
}

[Flags]
public enum VideoPacketFlags : byte
{
    None = 0,
    Keyframe = 1 << 0,
    CodecConfig = 1 << 1,
    EndOfFrame = 1 << 2,
    Encrypted = 1 << 3
}

public enum VideoCodecType : byte
{
    H264 = 1,
    Hevc = 2
}

public enum TransportMode : byte
{
    WiFiUdp = 1,
    UsbAdbTcp = 2,
    UsbAccessory = 3
}

public enum DisplayPreset
{
    Hd1280x800,
    Wuxga1920x1200,
    Wqxga2560x1600,
    Native2800x1752
}

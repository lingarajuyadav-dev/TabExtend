using System.Buffers.Binary;

namespace TabExtend.Protocol;

public readonly record struct VideoPacketHeader(
    VideoPacketFlags Flags,
    VideoCodecType Codec,
    uint FrameId,
    ushort PacketIndex,
    ushort PacketCount,
    ulong TimestampUs,
    ushort PayloadLength)
{
    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ProtocolConstants.VideoHeaderSize)
            throw new ArgumentException("Destination buffer too small for VideoPacketHeader.");

        BinaryPrimitives.WriteUInt16LittleEndian(destination[0..2], ProtocolConstants.VideoMagic);
        destination[2] = (byte)Flags;
        destination[3] = (byte)Codec;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..8], FrameId);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[8..10], PacketIndex);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[10..12], PacketCount);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[12..20], TimestampUs);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[20..22], PayloadLength);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[22..24], 0);
    }

    public static bool TryRead(ReadOnlySpan<byte> source, out VideoPacketHeader header)
    {
        header = default;
        if (source.Length < ProtocolConstants.VideoHeaderSize)
            return false;

        if (BinaryPrimitives.ReadUInt16LittleEndian(source[0..2]) != ProtocolConstants.VideoMagic)
            return false;

        header = new VideoPacketHeader(
            Flags: (VideoPacketFlags)source[2],
            Codec: (VideoCodecType)source[3],
            FrameId: BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]),
            PacketIndex: BinaryPrimitives.ReadUInt16LittleEndian(source[8..10]),
            PacketCount: BinaryPrimitives.ReadUInt16LittleEndian(source[10..12]),
            TimestampUs: BinaryPrimitives.ReadUInt64LittleEndian(source[12..20]),
            PayloadLength: BinaryPrimitives.ReadUInt16LittleEndian(source[20..22]));
        return true;
    }
}

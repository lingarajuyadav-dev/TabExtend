using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace TabExtend.Protocol;

public static class CryptoHelper
{
    public static byte[] GenerateRandomBytes(int length)
    {
        byte[] bytes = new byte[length];
        RandomNumberGenerator.Fill(bytes);
        return bytes;
    }

    public static string GenerateSixDigitCode()
    {
        int code = RandomNumberGenerator.GetInt32(0, 1_000_000);
        return code.ToString("D6");
    }

    public static string ComputeHmacSha256Base64(string secretBase64OrUtf8, string nonceBase64)
    {
        byte[] key = Encoding.UTF8.GetBytes(secretBase64OrUtf8);
        byte[] nonce = Convert.FromBase64String(nonceBase64);
        byte[] mac = HMACSHA256.HashData(key, nonce);
        return Convert.ToBase64String(mac);
    }

    public static bool VerifyHmacSha256Base64(string secretBase64OrUtf8, string nonceBase64, string candidateMacBase64)
    {
        byte[] expected = Convert.FromBase64String(ComputeHmacSha256Base64(secretBase64OrUtf8, nonceBase64));
        byte[] actual;
        try
        {
            actual = Convert.FromBase64String(candidateMacBase64);
        }
        catch (FormatException)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    public static void BuildVideoNonce(
        ReadOnlySpan<byte> sessionSalt4,
        uint frameId,
        ushort packetIndex,
        Span<byte> nonce12)
    {
        if (sessionSalt4.Length < ProtocolConstants.SessionSaltSize)
            throw new ArgumentException("Session salt must be 4 bytes.", nameof(sessionSalt4));
        if (nonce12.Length < ProtocolConstants.AesGcmNonceSize)
            throw new ArgumentException("Nonce buffer must be 12 bytes.", nameof(nonce12));

        sessionSalt4[..4].CopyTo(nonce12[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(nonce12[4..8], frameId);
        BinaryPrimitives.WriteUInt16LittleEndian(nonce12[8..10], packetIndex);
        nonce12[10] = 0;
        nonce12[11] = 0;
    }

    public static int EncryptVideoPacket(
        AesGcm aesGcm,
        ReadOnlySpan<byte> sessionSalt4,
        VideoPacketHeader header,
        ReadOnlySpan<byte> plaintext,
        Span<byte> datagramBuffer)
    {
        int required = ProtocolConstants.VideoHeaderSize + plaintext.Length + ProtocolConstants.AesGcmTagSize;
        if (datagramBuffer.Length < required)
            throw new ArgumentException("Datagram buffer too small.", nameof(datagramBuffer));

        var encryptedHeader = header with
        {
            Flags = header.Flags | VideoPacketFlags.Encrypted,
            PayloadLength = (ushort)plaintext.Length
        };

        Span<byte> headerSpan = datagramBuffer[..ProtocolConstants.VideoHeaderSize];
        encryptedHeader.WriteTo(headerSpan);

        Span<byte> nonce = stackalloc byte[ProtocolConstants.AesGcmNonceSize];
        BuildVideoNonce(sessionSalt4, encryptedHeader.FrameId, encryptedHeader.PacketIndex, nonce);

        Span<byte> ciphertext = datagramBuffer.Slice(ProtocolConstants.VideoHeaderSize, plaintext.Length);
        Span<byte> tag = datagramBuffer.Slice(ProtocolConstants.VideoHeaderSize + plaintext.Length, ProtocolConstants.AesGcmTagSize);

        // Bind header as AAD so tampering with FrameId, Flags, or PacketIndex fails authentication.
        aesGcm.Encrypt(nonce, plaintext, ciphertext, tag, headerSpan);
        return required;
    }

    public static bool TryDecryptVideoPacket(
        AesGcm aesGcm,
        ReadOnlySpan<byte> sessionSalt4,
        ReadOnlySpan<byte> datagram,
        out VideoPacketHeader header,
        Span<byte> plaintextDestination,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (!VideoPacketHeader.TryRead(datagram, out header))
            return false;

        int payloadOffset = ProtocolConstants.VideoHeaderSize;
        if ((header.Flags & VideoPacketFlags.Encrypted) == 0)
        {
            if (datagram.Length < payloadOffset + header.PayloadLength || plaintextDestination.Length < header.PayloadLength)
                return false;
            datagram.Slice(payloadOffset, header.PayloadLength).CopyTo(plaintextDestination);
            bytesWritten = header.PayloadLength;
            return true;
        }

        int expectedLen = payloadOffset + header.PayloadLength + ProtocolConstants.AesGcmTagSize;
        if (datagram.Length < expectedLen || plaintextDestination.Length < header.PayloadLength)
            return false;

        Span<byte> nonce = stackalloc byte[ProtocolConstants.AesGcmNonceSize];
        BuildVideoNonce(sessionSalt4, header.FrameId, header.PacketIndex, nonce);

        ReadOnlySpan<byte> aad = datagram[..payloadOffset];
        ReadOnlySpan<byte> ciphertext = datagram.Slice(payloadOffset, header.PayloadLength);
        ReadOnlySpan<byte> tag = datagram.Slice(payloadOffset + header.PayloadLength, ProtocolConstants.AesGcmTagSize);

        try
        {
            aesGcm.Decrypt(nonce, ciphertext, tag, plaintextDestination[..header.PayloadLength], aad);
            bytesWritten = header.PayloadLength;
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
    }
}

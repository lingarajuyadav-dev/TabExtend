using System.Buffers.Binary;

namespace TabExtend.Protocol;

public enum InputEventKind : byte
{
    MouseMove = 1,
    MouseButton = 2,
    MouseScroll = 3,
    TouchContact = 4,
    PenSample = 5,
    KeyEvent = 6,
    UnicodeText = 7
}

public enum PointerAction : byte
{
    Hover = 0,
    Down = 1,
    Move = 2,
    Up = 3,
    Cancel = 4
}

[Flags]
public enum MouseButtons : byte
{
    None = 0,
    Left = 1 << 0,
    Right = 1 << 1,
    Middle = 1 << 2,
    XButton1 = 1 << 3,
    XButton2 = 1 << 4
}

[Flags]
public enum PenFlags : byte
{
    None = 0,
    InRange = 1 << 0,
    InContact = 1 << 1,
    Barrel = 1 << 2,
    Eraser = 1 << 3
}

public readonly record struct NormalizedInputEvent(
    InputEventKind Kind,
    PointerAction Action,
    uint PointerId,
    float NormalizedX,
    float NormalizedY,
    float Pressure,
    float TiltX,
    float TiltY,
    float DeltaX,
    float DeltaY,
    MouseButtons Buttons,
    PenFlags PenFlags,
    ushort VirtualKey,
    bool IsKeyDown,
    uint UnicodeCodePoint)
{
    public const int BinarySize = 32;

    public void WriteTo(Span<byte> dest)
    {
        if (dest.Length < BinarySize)
            throw new ArgumentException("Buffer too small for NormalizedInputEvent.");

        dest[0] = (byte)Kind;
        dest[1] = (byte)Action;
        dest[2] = (byte)Buttons;
        dest[3] = (byte)PenFlags;
        BinaryPrimitives.WriteUInt32LittleEndian(dest[4..8], PointerId);
        BinaryPrimitives.WriteSingleLittleEndian(dest[8..12], NormalizedX);
        BinaryPrimitives.WriteSingleLittleEndian(dest[12..16], NormalizedY);
        BinaryPrimitives.WriteSingleLittleEndian(dest[16..20], Pressure);
        BinaryPrimitives.WriteSingleLittleEndian(dest[20..24], TiltX);
        BinaryPrimitives.WriteSingleLittleEndian(dest[24..28], TiltY);
        if (Kind is InputEventKind.KeyEvent or InputEventKind.UnicodeText)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dest[28..30], VirtualKey);
            dest[30] = IsKeyDown ? (byte)1 : (byte)0;
            dest[31] = 0;
            // Store UnicodeCodePoint in Pressure/TiltX slots for UnicodeText? Even simpler:
            // reuse bytes [8..12] as uint32 UnicodeCodePoint when Kind == UnicodeText!
            if (Kind == InputEventKind.UnicodeText)
                BinaryPrimitives.WriteUInt32LittleEndian(dest[8..12], UnicodeCodePoint);
        }
        else
        {
            // Compact fixed-point scroll/wheel delta in bytes [28..32] (scaled * 120)
            short dx = (short)Math.Clamp((int)MathF.Round(DeltaX * 120f), short.MinValue, short.MaxValue);
            short dy = (short)Math.Clamp((int)MathF.Round(DeltaY * 120f), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(dest[28..30], dx);
            BinaryPrimitives.WriteInt16LittleEndian(dest[30..32], dy);
        }
    }

    public static NormalizedInputEvent ReadFrom(ReadOnlySpan<byte> src)
    {
        if (src.Length < BinarySize)
            throw new ArgumentException("Buffer too small for NormalizedInputEvent.");

        var kind = (InputEventKind)src[0];
        var action = (PointerAction)src[1];
        var buttons = (MouseButtons)src[2];
        var penFlags = (PenFlags)src[3];
        uint pointerId = BinaryPrimitives.ReadUInt32LittleEndian(src[4..8]);
        float nx = BinaryPrimitives.ReadSingleLittleEndian(src[8..12]);
        float ny = BinaryPrimitives.ReadSingleLittleEndian(src[12..16]);
        float pressure = BinaryPrimitives.ReadSingleLittleEndian(src[16..20]);
        float tiltX = BinaryPrimitives.ReadSingleLittleEndian(src[20..24]);
        float tiltY = BinaryPrimitives.ReadSingleLittleEndian(src[24..28]);

        ushort vk = 0;
        bool isKeyDown = false;
        uint codePoint = 0;
        float deltaX = 0;
        float deltaY = 0;

        if (kind is InputEventKind.KeyEvent or InputEventKind.UnicodeText)
        {
            vk = BinaryPrimitives.ReadUInt16LittleEndian(src[28..30]);
            isKeyDown = src[30] != 0;
            if (kind == InputEventKind.UnicodeText)
            {
                codePoint = BinaryPrimitives.ReadUInt32LittleEndian(src[8..12]);
                nx = 0;
            }
        }
        else
        {
            deltaX = BinaryPrimitives.ReadInt16LittleEndian(src[28..30]) / 120f;
            deltaY = BinaryPrimitives.ReadInt16LittleEndian(src[30..32]) / 120f;
        }

        return new NormalizedInputEvent(
            kind, action, pointerId, nx, ny, pressure, tiltX, tiltY,
            deltaX, deltaY, buttons, penFlags, vk, isKeyDown, codePoint);
    }

    public static byte[] SerializeBatch(ReadOnlySpan<NormalizedInputEvent> events)
    {
        byte[] buffer = new byte[2 + events.Length * BinarySize];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, 2), (ushort)events.Length);
        for (int i = 0; i < events.Length; i++)
        {
            events[i].WriteTo(buffer.AsSpan(2 + i * BinarySize, BinarySize));
        }
        return buffer;
    }

    public static NormalizedInputEvent[] DeserializeBatch(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2)
            return [];
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data[0..2]);
        if (data.Length < 2 + count * BinarySize)
            throw new InvalidDataException("Truncated input event batch.");

        var result = new NormalizedInputEvent[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = ReadFrom(data.Slice(2 + i * BinarySize, BinarySize));
        }
        return result;
    }
}

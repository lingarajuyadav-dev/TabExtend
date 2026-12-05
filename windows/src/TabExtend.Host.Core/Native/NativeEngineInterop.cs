using System.Runtime.InteropServices;
using TabExtend.Protocol;

namespace TabExtend.Host.Core.Native;

public static unsafe class NativeEngineInterop
{
    private const string DllName = "TabExtend.NativeEngine.dll";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct TeSessionConfig
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string TargetMonitorDeviceName;
        public int Width;
        public int Height;
        public int TargetFps;
        public int BitrateBps;
        public int Codec;
        public byte PreferHardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TeEncodedFrame
    {
        public IntPtr Data;
        public int Size;
        public ulong TimestampUs;
        public byte IsKeyframe;
        public byte IsCodecConfig;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct TeEncoderCapabilities
    {
        public byte HasHardwareH264;
        public byte HasHardwareHevc;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string H264EncoderName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string HevcEncoderName;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct TeInputEvent
    {
        public byte Kind;
        public byte Action;
        public byte Buttons;
        public byte PenFlags;
        public uint PointerId;
        public float NormalizedX;
        public float NormalizedY;
        public float Pressure;
        public float TiltX;
        public float TiltY;
        public short DeltaXScaled;
        public short DeltaYScaled;

        public static TeInputEvent FromProtocol(in NormalizedInputEvent ev)
        {
            short dx;
            short dy;
            float nx = ev.NormalizedX;
            if (ev.Kind is InputEventKind.KeyEvent or InputEventKind.UnicodeText)
            {
                dx = unchecked((short)ev.VirtualKey);
                dy = (short)(ev.IsKeyDown ? 1 : 0);
                if (ev.Kind == InputEventKind.UnicodeText)
                {
                    uint cp = ev.UnicodeCodePoint;
                    nx = *(float*)&cp;
                }
            }
            else
            {
                dx = (short)Math.Clamp((int)MathF.Round(ev.DeltaX * 120f), short.MinValue, short.MaxValue);
                dy = (short)Math.Clamp((int)MathF.Round(ev.DeltaY * 120f), short.MinValue, short.MaxValue);
            }

            return new TeInputEvent
            {
                Kind = (byte)ev.Kind,
                Action = (byte)ev.Action,
                Buttons = (byte)ev.Buttons,
                PenFlags = (byte)ev.PenFlags,
                PointerId = ev.PointerId,
                NormalizedX = nx,
                NormalizedY = ev.NormalizedY,
                Pressure = ev.Pressure,
                TiltX = ev.TiltX,
                TiltY = ev.TiltY,
                DeltaXScaled = dx,
                DeltaYScaled = dy
            };
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void TeEncodedFrameCallback(IntPtr userContext, TeEncodedFrame* frame);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int TabExtend_QueryEncoderCapabilities(out TeEncoderCapabilities outCaps);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern IntPtr TabExtend_CreateCaptureEncodeSession(in TeSessionConfig config);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern void TabExtend_DestroyCaptureEncodeSession(IntPtr session);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int TabExtend_StepCaptureAndEncode(IntPtr session, uint timeoutMs, TeEncodedFrameCallback callback, IntPtr userContext);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern void TabExtend_RequestIdr(IntPtr session);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int TabExtend_UpdateBitrate(IntPtr session, int newBitrateBps);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    public static extern int TabExtend_GetEncoderName(IntPtr session, char[] buffer, int bufferChars);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern IntPtr TabExtend_CreateInputInjector();

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern void TabExtend_DestroyInputInjector(IntPtr injector);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int TabExtend_InjectInputEvents(
        IntPtr injector,
        int monitorLeft,
        int monitorTop,
        int monitorWidth,
        int monitorHeight,
        TeInputEvent* events,
        int count);

    public static bool IsNativeDllAvailable()
    {
        try
        {
            return TabExtend_QueryEncoderCapabilities(out _) >= 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
    }
}

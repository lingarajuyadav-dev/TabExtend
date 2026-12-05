using System.Runtime.InteropServices;

namespace TabExtend.Host.Core.Display;

public sealed record MonitorBounds(
    string DeviceName,
    string FriendlyName,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsPrimary,
    bool IsTabExtendVirtual);

public sealed class VirtualDisplayController
{
    private static readonly Guid DevInterfaceGuid = new("7d7a2a15-8c6e-4c48-b1e9-85a6d01b9901");

    private const uint IoctlPlugMonitor = (0x00000022 << 16) | (0 << 14) | (0x801 << 2) | 0;
    private const uint IoctlUnplugMonitor = (0x00000022 << 16) | (0 << 14) | (0x802 << 2) | 0;
    private const uint IoctlSetMode = (0x00000022 << 16) | (0 << 14) | (0x803 << 2) | 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayModeRequestNative
    {
        public uint Width;
        public uint Height;
        public uint RefreshHz;
    }

    public bool IsDriverInstalled() => FindDeviceInterfacePath() is not null;

    public bool PlugVirtualMonitor(int width, int height, int refreshHz) =>
        SendModeIoctl(IoctlPlugMonitor, width, height, refreshHz);

    public bool SetVirtualMonitorMode(int width, int height, int refreshHz) =>
        SendModeIoctl(IoctlSetMode, width, height, refreshHz);

    public bool UnplugVirtualMonitor()
    {
        string? path = FindDeviceInterfacePath();
        if (path is null)
            return false;

        using var handle = CreateFileW(
            path,
            0xC0000000, // GENERIC_READ | GENERIC_WRITE
            3,          // FILE_SHARE_READ | FILE_SHARE_WRITE
            IntPtr.Zero,
            3,          // OPEN_EXISTING
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return false;

        return DeviceIoControl(
            handle.DangerousGetHandle(),
            IoctlUnplugMonitor,
            IntPtr.Zero,
            0,
            IntPtr.Zero,
            0,
            out _,
            IntPtr.Zero);
    }

    public static IReadOnlyList<MonitorBounds> EnumerateMonitors()
    {
        var results = new List<MonitorBounds>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMonitor, IntPtr _, ref NativeRect _, IntPtr _) =>
        {
            var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
            if (GetMonitorInfoW(hMonitor, ref info))
            {
                string devName = info.DeviceName;
                string friendly = GetAdapterFriendlyName(devName);
                bool isVirtual = friendly.Contains("TabExtend", StringComparison.OrdinalIgnoreCase);
                results.Add(new MonitorBounds(
                    devName,
                    friendly,
                    info.Monitor.Left,
                    info.Monitor.Top,
                    info.Monitor.Right - info.Monitor.Left,
                    info.Monitor.Bottom - info.Monitor.Top,
                    (info.Flags & 1) != 0,
                    isVirtual));
            }
            return true;
        }, IntPtr.Zero);

        return results;
    }

    public static MonitorBounds? FindVirtualOrTargetMonitor(string? preferredDeviceName = null)
    {
        var monitors = EnumerateMonitors();
        if (!string.IsNullOrWhiteSpace(preferredDeviceName))
        {
            var match = monitors.FirstOrDefault(m => m.DeviceName.Equals(preferredDeviceName, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return monitors.FirstOrDefault(m => m.IsTabExtendVirtual)
            ?? monitors.FirstOrDefault(m => !m.IsPrimary)
            ?? monitors.FirstOrDefault();
    }

    private static string GetAdapterFriendlyName(string displayDeviceName)
    {
        var dd = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
        if (EnumDisplayDevicesW(displayDeviceName, 0, ref dd, 0))
            return dd.DeviceString;

        var adapter = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
        if (EnumDisplayDevicesW(null, 0, ref adapter, 0))
            return adapter.DeviceString;

        return displayDeviceName;
    }

    private static bool SendModeIoctl(uint ioctlCode, int width, int height, int refreshHz)
    {
        string? path = FindDeviceInterfacePath();
        if (path is null)
            return false;

        using var handle = CreateFileW(
            path,
            0xC0000000,
            3,
            IntPtr.Zero,
            3,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return false;

        var payload = new DisplayModeRequestNative
        {
            Width = (uint)width,
            Height = (uint)height,
            RefreshHz = (uint)refreshHz
        };

        int size = Marshal.SizeOf<DisplayModeRequestNative>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(payload, ptr, false);
            return DeviceIoControl(handle.DangerousGetHandle(), ioctlCode, ptr, (uint)size, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static unsafe string? FindDeviceInterfacePath()
    {
        Guid guid = DevInterfaceGuid;
        IntPtr devInfo = SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero, 0x12); // DIGCF_PRESENT | DIGCF_DEVICEINTERFACE
        if (devInfo == new IntPtr(-1))
            return null;

        try
        {
            var ifaceData = new SpDeviceInterfaceData { Size = Marshal.SizeOf<SpDeviceInterfaceData>() };
            if (!SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref guid, 0, ref ifaceData))
                return null;

            SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifaceData, IntPtr.Zero, 0, out int requiredSize, IntPtr.Zero);
            if (requiredSize <= 4)
                return null;

            IntPtr detailBuf = Marshal.AllocHGlobal(requiredSize);
            try
            {
                // cbSize is 8 on x64 for SP_DEVICE_INTERFACE_DETAIL_DATA_W
                Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                if (!SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifaceData, detailBuf, requiredSize, out _, IntPtr.Zero))
                    return null;

                return Marshal.PtrToStringUni(detailBuf + 4);
            }
            finally
            {
                Marshal.FreeHGlobal(detailBuf);
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref NativeRect lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public int Size;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfoEx lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DisplayDevice lpDisplayDevice, uint dwFlags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll")]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr detailData, int detailDataSize, out int requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint ioControlCode, IntPtr inBuffer, uint nInBufferSize, IntPtr outBuffer, uint nOutBufferSize, out uint bytesReturned, IntPtr overlapped);
}

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TabExtend.Protocol;

namespace TabExtend.Host.Core.Networking;

public sealed class HostIdentity
{
    public string HostId { get; }
    public string HostName { get; }

    public HostIdentity(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        string idPath = Path.Combine(dataDirectory, "host_id.txt");
        if (File.Exists(idPath))
        {
            HostId = File.ReadAllText(idPath).Trim();
        }
        else
        {
            HostId = Guid.NewGuid().ToString("N");
            File.WriteAllText(idPath, HostId);
        }
        HostName = Environment.MachineName;
    }
}

public sealed class DiscoveryResponder : IAsyncDisposable
{
    private readonly Func<DiscoveryAnnouncement> _announcementFactory;
    private readonly int _udpPort;
    private UdpClient? _udpListener;
    private UdpClient? _mdnsListener;
    private CancellationTokenSource? _cts;
    private Task? _udpTask;
    private Task? _mdnsTask;

    public DiscoveryResponder(Func<DiscoveryAnnouncement> announcementFactory, int udpPort = ProtocolConstants.DiscoveryUdpPort)
    {
        _announcementFactory = announcementFactory;
        _udpPort = udpPort;
    }

    public int BoundUdpPort { get; private set; }

    public void Start()
    {
        if (_cts is not null)
            return;

        _cts = new CancellationTokenSource();

        _udpListener = new UdpClient(AddressFamily.InterNetwork);
        _udpListener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udpListener.EnableBroadcast = true;
        _udpListener.Client.Bind(new IPEndPoint(IPAddress.Any, _udpPort));
        BoundUdpPort = ((IPEndPoint)_udpListener.Client.LocalEndPoint!).Port;
        _udpTask = RunUdpLoopAsync(_udpListener, _cts.Token);

        // Best-effort mDNS responder on 224.0.0.251:5353 for Android NsdManager discovery.
        try
        {
            var mdns = new UdpClient(AddressFamily.InterNetwork);
            mdns.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            mdns.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
            mdns.JoinMulticastGroup(IPAddress.Parse("224.0.0.251"));
            _mdnsListener = mdns;
            _mdnsTask = RunMdnsLoopAsync(mdns, _cts.Token);
        }
        catch
        {
            // Port 5353 multicast may be unavailable in restricted sandboxes; UDP broadcast still works.
        }
    }

    public static string[] GetLocalIPv4Addresses()
    {
        var addresses = new List<string>();
        foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up)
                continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;

            var props = ni.GetIPProperties();
            foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(ua.Address))
                {
                    addresses.Add(ua.Address.ToString());
                }
            }
        }
        return [.. addresses];
    }

    private async Task RunUdpLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                if (!IsValidProbe(result.Buffer))
                    continue;

                byte[] reply = BuildAnnouncementPacket(_announcementFactory());
                await udp.SendAsync(reply, result.RemoteEndPoint, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep discovery alive across transient socket errors.
            }
        }
    }

    public static byte[] BuildProbePacket(string clientId, string nonce)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            new DiscoveryProbe(ProtocolConstants.ProtocolVersion, clientId, nonce),
            ControlFraming.JsonOptions);
        byte[] packet = new byte[4 + json.Length];
        BitConverter.TryWriteBytes(packet.AsSpan(0, 4), ProtocolConstants.DiscoveryMagic);
        json.CopyTo(packet, 4);
        return packet;
    }

    public static bool IsValidProbe(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length < 4)
            return false;
        uint magic = BitConverter.ToUInt32(datagram[..4]);
        return magic == ProtocolConstants.DiscoveryMagic;
    }

    public static byte[] BuildAnnouncementPacket(DiscoveryAnnouncement announcement)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(announcement, ControlFraming.JsonOptions);
        byte[] packet = new byte[4 + json.Length];
        BitConverter.TryWriteBytes(packet.AsSpan(0, 4), ProtocolConstants.DiscoveryMagic);
        json.CopyTo(packet, 4);
        return packet;
    }

    public static bool TryParseAnnouncement(ReadOnlySpan<byte> datagram, out DiscoveryAnnouncement? announcement)
    {
        announcement = null;
        if (datagram.Length <= 4 || BitConverter.ToUInt32(datagram[..4]) != ProtocolConstants.DiscoveryMagic)
            return false;
        try
        {
            announcement = JsonSerializer.Deserialize<DiscoveryAnnouncement>(datagram[4..], ControlFraming.JsonOptions);
            return announcement is not null;
        }
        catch
        {
            return false;
        }
    }

    private async Task RunMdnsLoopAsync(UdpClient mdns, CancellationToken ct)
    {
        var mdnsEndpoint = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await mdns.ReceiveAsync(ct).ConfigureAwait(false);
                if (!ContainsTabExtendMdnsQuery(result.Buffer))
                    continue;

                var announcement = _announcementFactory();
                byte[] response = BuildMdnsResponsePacket(announcement);
                await mdns.SendAsync(response, mdnsEndpoint, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore malformed packets.
            }
        }
    }

    private static bool ContainsTabExtendMdnsQuery(byte[] dnsPacket)
    {
        if (dnsPacket.Length < 12) return false;
        // Flags byte 2 bit 7 == 0 indicates a DNS query.
        if ((dnsPacket[2] & 0x80) != 0) return false;
        string ascii = Encoding.ASCII.GetString(dnsPacket);
        return ascii.Contains("_tabextend", StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] BuildMdnsResponsePacket(DiscoveryAnnouncement info)
    {
        // Minimal DNS-SD response answering PTR (_tabextend._tcp.local -> <host>._tabextend._tcp.local),
        // SRV, TXT, and A records so Android NsdManager resolves host + port cleanly.
        using var ms = new MemoryStream(512);
        // Header: ID=0, Flags=0x8400 (Response + Authoritative), QD=0, AN=4, NS=0, AR=0
        WriteUInt16BE(ms, 0);
        WriteUInt16BE(ms, 0x8400);
        WriteUInt16BE(ms, 0);
        WriteUInt16BE(ms, 4);
        WriteUInt16BE(ms, 0);
        WriteUInt16BE(ms, 0);

        string serviceName = $"{ProtocolConstants.MdnsServiceType}.local";
        string instanceName = $"{SanitizeLabel(info.HostName)}.{serviceName}";
        string hostTarget = $"{SanitizeLabel(info.HostName)}.local";

        // 1. PTR record (Type 12)
        WriteDnsName(ms, serviceName);
        WriteUInt16BE(ms, 12);
        WriteUInt16BE(ms, 1);
        WriteUInt32BE(ms, 120);
        byte[] ptrRdata = EncodeDnsName(instanceName);
        WriteUInt16BE(ms, (ushort)ptrRdata.Length);
        ms.Write(ptrRdata);

        // 2. SRV record (Type 33)
        WriteDnsName(ms, instanceName);
        WriteUInt16BE(ms, 33);
        WriteUInt16BE(ms, 0x8001);
        WriteUInt32BE(ms, 120);
        byte[] targetBytes = EncodeDnsName(hostTarget);
        WriteUInt16BE(ms, (ushort)(6 + targetBytes.Length));
        WriteUInt16BE(ms, 0); // priority
        WriteUInt16BE(ms, 0); // weight
        WriteUInt16BE(ms, (ushort)info.ControlPort);
        ms.Write(targetBytes);

        // 3. TXT record (Type 16)
        WriteDnsName(ms, instanceName);
        WriteUInt16BE(ms, 16);
        WriteUInt16BE(ms, 0x8001);
        WriteUInt32BE(ms, 120);
        byte[] txt1 = Encoding.UTF8.GetBytes($"id={info.HostId}");
        byte[] txt2 = Encoding.UTF8.GetBytes($"fp={info.TlsFingerprintSha256[..Math.Min(16, info.TlsFingerprintSha256.Length)]}");
        WriteUInt16BE(ms, (ushort)(2 + txt1.Length + txt2.Length));
        ms.WriteByte((byte)txt1.Length); ms.Write(txt1);
        ms.WriteByte((byte)txt2.Length); ms.Write(txt2);

        // 4. A record (Type 1)
        IPAddress ip = info.LocalAddresses
            .Select(s => IPAddress.TryParse(s, out var addr) ? addr : null)
            .FirstOrDefault(a => a is not null) ?? IPAddress.Loopback;
        WriteDnsName(ms, hostTarget);
        WriteUInt16BE(ms, 1);
        WriteUInt16BE(ms, 0x8001);
        WriteUInt32BE(ms, 120);
        WriteUInt16BE(ms, 4);
        ms.Write(ip.GetAddressBytes());

        return ms.ToArray();
    }

    private static string SanitizeLabel(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
                sb.Append(c);
        }
        return sb.Length == 0 ? "TabExtendHost" : sb.ToString();
    }

    private static byte[] EncodeDnsName(string name)
    {
        using var ms = new MemoryStream();
        WriteDnsName(ms, name);
        return ms.ToArray();
    }

    private static void WriteDnsName(Stream s, string name)
    {
        foreach (string label in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            byte[] bytes = Encoding.UTF8.GetBytes(label);
            int len = Math.Min(bytes.Length, 63);
            s.WriteByte((byte)len);
            s.Write(bytes, 0, len);
        }
        s.WriteByte(0);
    }

    private static void WriteUInt16BE(Stream s, ushort value)
    {
        s.WriteByte((byte)(value >> 8));
        s.WriteByte((byte)value);
    }

    private static void WriteUInt32BE(Stream s, uint value)
    {
        s.WriteByte((byte)(value >> 24));
        s.WriteByte((byte)(value >> 16));
        s.WriteByte((byte)(value >> 8));
        s.WriteByte((byte)value);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _udpListener?.Dispose();
            _mdnsListener?.Dispose();
            if (_udpTask is not null) await _udpTask.ConfigureAwait(false);
            if (_mdnsTask is not null) await _mdnsTask.ConfigureAwait(false);
            _cts.Dispose();
            _cts = null;
        }
    }
}

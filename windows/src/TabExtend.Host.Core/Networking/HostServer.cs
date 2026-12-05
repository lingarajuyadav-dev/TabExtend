using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using TabExtend.Host.Core.Security;
using TabExtend.Protocol;

namespace TabExtend.Host.Core.Networking;

public sealed record PairingPromptContext(
    string PairingSessionId,
    string DeviceId,
    string DeviceName,
    string DeviceModel,
    string SixDigitCode,
    string RemoteAddress);

public interface IPairingApprover
{
    Task<bool> RequestApprovalAsync(PairingPromptContext context, CancellationToken ct);
}

public sealed class AutoApprovePairingApprover : IPairingApprover
{
    public Task<bool> RequestApprovalAsync(PairingPromptContext context, CancellationToken ct) =>
        Task.FromResult(true);
}

public sealed class HostSessionInfo
{
    public required string SessionId { get; init; }
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public required string DeviceModel { get; init; }
    public required string RemoteAddress { get; init; }
    public required TransportMode TransportMode { get; init; }
    public bool IsAuthenticated { get; internal set; }
    public bool IsStreaming { get; internal set; }
    public int Width { get; internal set; }
    public int Height { get; internal set; }
    public int TargetFps { get; internal set; }
    public VideoCodecType Codec { get; internal set; }
    public int BitrateBps { get; internal set; }
}

public interface IStreamSessionHandler
{
    Task<StreamAckMessage> OnStreamStartAsync(ClientSession session, StreamStartRequest request, CancellationToken ct);
    Task OnStreamStopAsync(ClientSession session, CancellationToken ct);
    Task OnStreamConfigUpdateAsync(ClientSession session, StreamConfigUpdateMessage update, CancellationToken ct);
    void OnRequestIdr(ClientSession session);
    void OnStatsReport(ClientSession session, StatsReportMessage stats);
    void OnInputEvents(ClientSession session, ReadOnlySpan<NormalizedInputEvent> events);
}

public sealed class ClientSession : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly TrustedDeviceStore _trustedStore;
    private readonly IPairingApprover _pairingApprover;
    private readonly IStreamSessionHandler? _streamHandler;
    private readonly HostServer _server;

    public string SessionId { get; } = Guid.NewGuid().ToString("N")[..12];
    public IPEndPoint RemoteEndPoint { get; }
    public HostSessionInfo? Info { get; private set; }
    public bool IsAuthenticated { get; private set; }

    internal ClientSession(
        TcpClient tcp,
        Stream stream,
        TrustedDeviceStore trustedStore,
        IPairingApprover pairingApprover,
        IStreamSessionHandler? streamHandler,
        HostServer server)
    {
        _tcp = tcp;
        _stream = stream;
        _trustedStore = trustedStore;
        _pairingApprover = pairingApprover;
        _streamHandler = streamHandler;
        _server = server;
        RemoteEndPoint = (IPEndPoint)tcp.Client.RemoteEndPoint!;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            var helloFrame = await ControlFraming.ReadFrameAsync(_stream, ct).ConfigureAwait(false);
            if (helloFrame is null || helloFrame.Type != ControlMessageType.ClientHello)
                return;

            var hello = ControlFraming.DeserializeJson<ClientHelloMessage>(helloFrame.Payload);
            Info = new HostSessionInfo
            {
                SessionId = SessionId,
                DeviceId = hello.DeviceId,
                DeviceName = hello.DeviceName,
                DeviceModel = hello.DeviceModel,
                RemoteAddress = RemoteEndPoint.Address.ToString(),
                TransportMode = hello.TransportMode
            };

            bool hasTrusted = _trustedStore.TryGet(hello.DeviceId, out _);
            string? challengeNonce = hasTrusted
                ? Convert.ToBase64String(CryptoHelper.GenerateRandomBytes(24))
                : null;

            await SendJsonAsync(
                ControlMessageType.ServerHello,
                new ServerHelloMessage(
                    ProtocolConstants.ProtocolVersion,
                    _server.HostIdentity.HostId,
                    _server.HostIdentity.HostName,
                    PairingRequired: !hasTrusted,
                    Authenticated: false,
                    VirtualDisplayReady: _server.IsVirtualDisplayReady,
                    SupportsHevc: _server.SupportsHevc,
                    EncoderName: _server.EncoderName,
                    AuthChallengeNonce: challengeNonce),
                ct).ConfigureAwait(false);

            if (hasTrusted && challengeNonce is not null)
            {
                var authFrame = await ControlFraming.ReadFrameAsync(_stream, ct).ConfigureAwait(false);
                if (authFrame is null) return;

                if (authFrame.Type == ControlMessageType.AuthTokenResponse)
                {
                    var authResp = ControlFraming.DeserializeJson<AuthTokenResponseMessage>(authFrame.Payload);
                    if (_trustedStore.VerifyAuthResponse(authResp.DeviceId, challengeNonce, authResp.HmacBase64))
                    {
                        IsAuthenticated = true;
                        Info.IsAuthenticated = true;
                        await SendJsonAsync(
                            ControlMessageType.PairApprove,
                            new PairApproveMessage("existing", string.Empty),
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await SendJsonAsync(
                            ControlMessageType.PairReject,
                            new PairRejectMessage("Invalid device authentication token."),
                            ct).ConfigureAwait(false);
                        return;
                    }
                }
                else if (authFrame.Type == ControlMessageType.PairRequest)
                {
                    if (!await HandlePairingAsync(authFrame, ct).ConfigureAwait(false))
                        return;
                }
                else
                {
                    return;
                }
            }
            else
            {
                var pairFrame = await ControlFraming.ReadFrameAsync(_stream, ct).ConfigureAwait(false);
                if (pairFrame is null || pairFrame.Type != ControlMessageType.PairRequest)
                    return;

                if (!await HandlePairingAsync(pairFrame, ct).ConfigureAwait(false))
                    return;
            }

            _server.NotifySessionAuthenticated(this);

            while (!ct.IsCancellationRequested)
            {
                var frame = await ControlFraming.ReadFrameAsync(_stream, ct).ConfigureAwait(false);
                if (frame is null)
                    break;

                await DispatchAuthenticatedFrameAsync(frame, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            if (Info?.IsStreaming == true && _streamHandler is not null)
            {
                try
                {
                    await _streamHandler.OnStreamStopAsync(this, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            _server.RemoveSession(this);
        }
    }

    private async Task<bool> HandlePairingAsync(ControlFrame pairFrame, CancellationToken ct)
    {
        var req = ControlFraming.DeserializeJson<PairRequestMessage>(pairFrame.Payload);
        string pairingSessionId = Guid.NewGuid().ToString("N")[..8];
        string sixDigitCode = CryptoHelper.GenerateSixDigitCode();

        await SendJsonAsync(
            ControlMessageType.PairCodePrompt,
            new PairCodePromptMessage(pairingSessionId, sixDigitCode),
            ct).ConfigureAwait(false);

        bool approved = await _pairingApprover.RequestApprovalAsync(
            new PairingPromptContext(
                pairingSessionId,
                req.DeviceId,
                req.DeviceName,
                req.DeviceModel,
                sixDigitCode,
                RemoteEndPoint.Address.ToString()),
            ct).ConfigureAwait(false);

        if (!approved)
        {
            await SendJsonAsync(
                ControlMessageType.PairReject,
                new PairRejectMessage("Pairing declined by host user."),
                ct).ConfigureAwait(false);
            return false;
        }

        var record = _trustedStore.AddOrUpdate(req.DeviceId, req.DeviceName, req.DeviceModel);
        IsAuthenticated = true;
        if (Info is not null)
            Info.IsAuthenticated = true;

        await SendJsonAsync(
            ControlMessageType.PairApprove,
            new PairApproveMessage(pairingSessionId, record.AuthToken),
            ct).ConfigureAwait(false);
        return true;
    }

    private async Task DispatchAuthenticatedFrameAsync(ControlFrame frame, CancellationToken ct)
    {
        switch (frame.Type)
        {
            case ControlMessageType.Ping:
            {
                var ping = ControlFraming.DeserializeJson<PingMessage>(frame.Payload);
                await SendJsonAsync(
                    ControlMessageType.Pong,
                    new PongMessage(ping.TimestampUtcTicks, DateTimeOffset.UtcNow.UtcTicks, ping.Sequence),
                    ct).ConfigureAwait(false);
                break;
            }

            case ControlMessageType.StreamStart:
            {
                var req = ControlFraming.DeserializeJson<StreamStartRequest>(frame.Payload);
                if (_streamHandler is null)
                {
                    await SendJsonAsync(
                        ControlMessageType.StreamAck,
                        new StreamAckMessage(false, req.Width, req.Height, req.TargetFps, req.Codec, null, null, "No stream handler attached."),
                        ct).ConfigureAwait(false);
                    break;
                }

                var ack = await _streamHandler.OnStreamStartAsync(this, req, ct).ConfigureAwait(false);
                if (Info is not null && ack.Accepted)
                {
                    Info.IsStreaming = true;
                    Info.Width = ack.Width;
                    Info.Height = ack.Height;
                    Info.TargetFps = ack.ActualFps;
                    Info.Codec = ack.Codec;
                    Info.BitrateBps = req.InitialBitrateBps;
                }
                await SendJsonAsync(ControlMessageType.StreamAck, ack, ct).ConfigureAwait(false);
                break;
            }

            case ControlMessageType.StreamStop:
            {
                if (Info is not null)
                    Info.IsStreaming = false;
                if (_streamHandler is not null)
                    await _streamHandler.OnStreamStopAsync(this, ct).ConfigureAwait(false);
                break;
            }

            case ControlMessageType.StreamConfigUpdate:
            {
                var update = ControlFraming.DeserializeJson<StreamConfigUpdateMessage>(frame.Payload);
                if (Info is not null)
                {
                    if (update.Width is int w) Info.Width = w;
                    if (update.Height is int h) Info.Height = h;
                    if (update.TargetFps is int fps) Info.TargetFps = fps;
                    if (update.BitrateBps is int br) Info.BitrateBps = br;
                    if (update.Codec is VideoCodecType c) Info.Codec = c;
                }
                if (_streamHandler is not null)
                    await _streamHandler.OnStreamConfigUpdateAsync(this, update, ct).ConfigureAwait(false);
                break;
            }

            case ControlMessageType.RequestIdr:
            {
                _streamHandler?.OnRequestIdr(this);
                break;
            }

            case ControlMessageType.StatsReport:
            {
                var stats = ControlFraming.DeserializeJson<StatsReportMessage>(frame.Payload);
                _streamHandler?.OnStatsReport(this, stats);
                break;
            }

            case ControlMessageType.InputEventBatch:
            {
                var events = NormalizedInputEvent.DeserializeBatch(frame.Payload);
                _streamHandler?.OnInputEvents(this, events);
                break;
            }
        }
    }

    public async ValueTask SendJsonAsync<T>(ControlMessageType type, T payload, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ControlFraming.WriteJsonAsync(_stream, type, payload, ControlFrameFlags.None, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask SendBinaryFrameAsync(ControlMessageType type, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ControlFraming.WriteFrameAsync(_stream, type, payload, ControlFrameFlags.None, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stream.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
        _writeLock.Dispose();
    }
}

public sealed class HostServer : IAsyncDisposable
{
    private readonly X509Certificate2 _certificate;
    private readonly TrustedDeviceStore _trustedStore;
    private readonly IPairingApprover _pairingApprover;
    private readonly IStreamSessionHandler? _streamHandler;
    private readonly int _controlPort;
    private readonly ConcurrentDictionary<string, ClientSession> _sessions = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    public HostIdentity HostIdentity { get; }
    public string CertificateFingerprint { get; }
    public bool IsVirtualDisplayReady { get; set; }
    public bool SupportsHevc { get; set; }
    public string EncoderName { get; set; } = "Software/Uninitialized";

    public int BoundControlPort { get; private set; }
    public IReadOnlyCollection<ClientSession> Sessions => _sessions.Values.ToArray();

    public event Action<ClientSession>? SessionAuthenticated;
    public event Action<ClientSession>? SessionDisconnected;

    public HostServer(
        HostIdentity hostIdentity,
        X509Certificate2 certificate,
        TrustedDeviceStore trustedStore,
        IPairingApprover pairingApprover,
        IStreamSessionHandler? streamHandler = null,
        int controlPort = ProtocolConstants.ControlTcpPort)
    {
        HostIdentity = hostIdentity;
        _certificate = certificate;
        CertificateFingerprint = CertificateManager.GetSha256Fingerprint(certificate);
        _trustedStore = trustedStore;
        _pairingApprover = pairingApprover;
        _streamHandler = streamHandler;
        _controlPort = controlPort;
    }

    public void Start()
    {
        if (_cts is not null)
            return;

        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, _controlPort);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        BoundControlPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = AcceptLoopAsync(_listener, _cts.Token);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                _ = HandleClientAsync(client, ct);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch
            {
                client?.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        SslStream? ssl = null;
        ClientSession? session = null;
        try
        {
            ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            var options = new SslServerAuthenticationOptions
            {
                ServerCertificate = _certificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            };
            await ssl.AuthenticateAsServerAsync(options, ct).ConfigureAwait(false);

            session = new ClientSession(tcp, ssl, _trustedStore, _pairingApprover, _streamHandler, this);
            _sessions[session.SessionId] = session;
            await session.RunAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            if (session is null)
            {
                if (ssl is not null) await ssl.DisposeAsync().ConfigureAwait(false);
                tcp.Dispose();
            }
        }
        finally
        {
            if (session is not null)
                await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal void NotifySessionAuthenticated(ClientSession session) =>
        SessionAuthenticated?.Invoke(session);

    internal void RemoveSession(ClientSession session)
    {
        if (_sessions.TryRemove(session.SessionId, out _))
            SessionDisconnected?.Invoke(session);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _listener?.Stop();
            if (_acceptTask is not null)
                await _acceptTask.ConfigureAwait(false);

            foreach (var session in _sessions.Values)
                await session.DisposeAsync().ConfigureAwait(false);
            _sessions.Clear();

            _cts.Dispose();
            _cts = null;
        }
    }
}

using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TabExtend.Host.Core.Display;
using TabExtend.Host.Core.Native;
using TabExtend.Host.Core.Networking;
using TabExtend.Protocol;

namespace TabExtend.Host.Core.Streaming;

public sealed record StreamTelemetrySnapshot(
    bool IsStreaming,
    string EncoderName,
    int Width,
    int Height,
    int TargetFps,
    float ActualSendFps,
    int CurrentBitrateBps,
    float ClientFps,
    float ClientDecodeLatencyMs,
    float PacketLossRate,
    long FramesSent);

public sealed class StreamCoordinator : IStreamSessionHandler, IAsyncDisposable
{
    private readonly VirtualDisplayController _virtualDisplay = new();
    private readonly Lock _stateLock = new();

    private IntPtr _inputInjector = IntPtr.Zero;
    private IntPtr _captureSession = IntPtr.Zero;
    private MonitorBounds? _activeMonitor;
    private ClientSession? _activeClient;
    private AdaptiveBitrateController? _abr;
    private AesGcm? _videoAes;
    private byte[]? _sessionSalt;
    private UdpClient? _udpSender;
    private IPEndPoint? _udpTarget;
    private TransportMode _transportMode;
    private VideoCodecType _codec;
    private int _width;
    private int _height;
    private int _targetFps;
    private bool _adaptiveBitrate;
    private string _encoderName = "Not initialized";
    private uint _frameCounter;
    private long _totalFramesSent;
    private float _actualSendFps;
    private StatsReportMessage? _lastStats;

    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;

    public event Action<StreamTelemetrySnapshot>? TelemetryUpdated;
    public event Action<string>? StatusChanged;

    public StreamCoordinator()
    {
        if (NativeEngineInterop.IsNativeDllAvailable())
        {
            _inputInjector = NativeEngineInterop.TabExtend_CreateInputInjector();
        }
    }

    public StreamTelemetrySnapshot GetTelemetry() => new(
        IsStreaming: _streamTask is not null && !_streamTask.IsCompleted,
        EncoderName: _encoderName,
        Width: _width,
        Height: _height,
        TargetFps: _targetFps,
        ActualSendFps: _actualSendFps,
        CurrentBitrateBps: _abr?.CurrentBitrateBps ?? 0,
        ClientFps: _lastStats?.ClientFps ?? 0f,
        ClientDecodeLatencyMs: _lastStats?.DecodeLatencyMs ?? 0f,
        PacketLossRate: _lastStats?.PacketLossRate ?? 0f,
        FramesSent: Interlocked.Read(ref _totalFramesSent));

    public async Task<StreamAckMessage> OnStreamStartAsync(ClientSession session, StreamStartRequest request, CancellationToken ct)
    {
        await StopActiveStreamAsync().ConfigureAwait(false);

        int fps = request.TargetFps is 30 or 45 or 60 ? request.TargetFps : 60;
        int width = Math.Clamp(request.Width, 640, 3840);
        int height = Math.Clamp(request.Height, 480, 2880);

        // Phase 2: Ensure virtual extended display is plugged in at requested dimensions.
        bool driverPlugged = _virtualDisplay.PlugVirtualMonitor(width, height, fps);
        if (!driverPlugged)
        {
            StatusChanged?.Invoke("Virtual display driver not detected; falling back to existing secondary display.");
        }
        else
        {
            // Give DWM a moment to attach the new virtual display output.
            await Task.Delay(250, ct).ConfigureAwait(false);
        }

        _activeMonitor = VirtualDisplayController.FindVirtualOrTargetMonitor();
        if (_activeMonitor is null)
        {
            return new StreamAckMessage(false, width, height, fps, request.Codec, null, null,
                "No target or virtual extended monitor found. Ensure TabExtend Virtual Display Driver is installed.");
        }

        if (!NativeEngineInterop.IsNativeDllAvailable())
        {
            return new StreamAckMessage(false, width, height, fps, request.Codec, null, null,
                "TabExtend.NativeEngine.dll was not found alongside the host executable.");
        }

        var nativeCfg = new NativeEngineInterop.TeSessionConfig
        {
            TargetMonitorDeviceName = _activeMonitor.DeviceName,
            Width = width,
            Height = height,
            TargetFps = fps,
            BitrateBps = request.InitialBitrateBps,
            Codec = (int)request.Codec,
            PreferHardware = 1
        };

        IntPtr nativeSession = NativeEngineInterop.TabExtend_CreateCaptureEncodeSession(in nativeCfg);
        if (nativeSession == IntPtr.Zero)
        {
            return new StreamAckMessage(false, width, height, fps, request.Codec, null, null,
                "Failed to initialize DXGI Desktop Duplication / Hardware Encoder for target display.");
        }

        char[] nameBuf = new char[128];
        NativeEngineInterop.TabExtend_GetEncoderName(nativeSession, nameBuf, nameBuf.Length);
        _encoderName = new string(nameBuf).TrimEnd('\0');

        byte[] sessionKey = CryptoHelper.GenerateRandomBytes(ProtocolConstants.Aes128KeySize);
        byte[] sessionSalt = CryptoHelper.GenerateRandomBytes(ProtocolConstants.SessionSaltSize);

        lock (_stateLock)
        {
            _captureSession = nativeSession;
            _activeClient = session;
            _width = width;
            _height = height;
            _targetFps = fps;
            _codec = request.Codec;
            _transportMode = request.TransportMode;
            _adaptiveBitrate = request.AdaptiveBitrate;
            _abr = new AdaptiveBitrateController(request.InitialBitrateBps);
            _videoAes = new AesGcm(sessionKey, ProtocolConstants.AesGcmTagSize);
            _sessionSalt = sessionSalt;
            _frameCounter = 0;
            _totalFramesSent = 0;

            if (request.TransportMode == TransportMode.WiFiUdp)
            {
                _udpSender = new UdpClient();
                _udpSender.Client.SendBufferSize = 2 * 1024 * 1024;
                _udpTarget = new IPEndPoint(session.RemoteEndPoint.Address, request.ClientVideoUdpPort);
            }
        }

        _streamCts = new CancellationTokenSource();
        _streamTask = Task.Factory.StartNew(
            () => CaptureEncodeLoop(_streamCts.Token),
            _streamCts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        StatusChanged?.Invoke($"Streaming {width}x{height}@{fps} ({request.Codec}) via {_encoderName}");

        return new StreamAckMessage(
            Accepted: true,
            Width: width,
            Height: height,
            ActualFps: fps,
            Codec: request.Codec,
            SessionKeyBase64: Convert.ToBase64String(sessionKey),
            SessionSaltBase64: Convert.ToBase64String(sessionSalt),
            ErrorMessage: null);
    }

    public Task OnStreamStopAsync(ClientSession session, CancellationToken ct) =>
        StopActiveStreamAsync();

    public Task OnStreamConfigUpdateAsync(ClientSession session, StreamConfigUpdateMessage update, CancellationToken ct)
    {
        if (update.BitrateBps is int bitrate && _captureSession != IntPtr.Zero)
        {
            NativeEngineInterop.TabExtend_UpdateBitrate(_captureSession, bitrate);
        }
        if (update.Width is int w && update.Height is int h)
        {
            _virtualDisplay.SetVirtualMonitorMode(w, h, update.TargetFps ?? _targetFps);
        }
        return Task.CompletedTask;
    }

    public void OnRequestIdr(ClientSession session)
    {
        if (_captureSession != IntPtr.Zero)
            NativeEngineInterop.TabExtend_RequestIdr(_captureSession);
    }

    public void OnStatsReport(ClientSession session, StatsReportMessage stats)
    {
        _lastStats = stats;
        if (_abr is null || _captureSession == IntPtr.Zero)
            return;

        int prev = _abr.CurrentBitrateBps;
        int next = _abr.Evaluate(stats, _adaptiveBitrate);
        if (next != prev)
        {
            NativeEngineInterop.TabExtend_UpdateBitrate(_captureSession, next);
        }
        TelemetryUpdated?.Invoke(GetTelemetry());
    }

    public unsafe void OnInputEvents(ClientSession session, ReadOnlySpan<NormalizedInputEvent> events)
    {
        if (_inputInjector == IntPtr.Zero || _activeMonitor is null || events.IsEmpty)
            return;

        var nativeEvents = ArrayPool<NativeEngineInterop.TeInputEvent>.Shared.Rent(events.Length);
        try
        {
            for (int i = 0; i < events.Length; i++)
                nativeEvents[i] = NativeEngineInterop.TeInputEvent.FromProtocol(in events[i]);

            fixed (NativeEngineInterop.TeInputEvent* ptr = nativeEvents)
            {
                NativeEngineInterop.TabExtend_InjectInputEvents(
                    _inputInjector,
                    _activeMonitor.Left,
                    _activeMonitor.Top,
                    _activeMonitor.Width,
                    _activeMonitor.Height,
                    ptr,
                    events.Length);
            }
        }
        finally
        {
            ArrayPool<NativeEngineInterop.TeInputEvent>.Shared.Return(nativeEvents);
        }
    }

    private unsafe void CaptureEncodeLoop(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long framePeriodTicks = Stopwatch.Frequency / Math.Max(1, _targetFps);
        long nextTick = sw.ElapsedTicks;
        long fpsWindowStart = sw.ElapsedMilliseconds;
        int fpsWindowFrames = 0;

        GCHandle selfHandle = GCHandle.Alloc(this);
        NativeEngineInterop.TeEncodedFrameCallback cb = OnNativeEncodedFrame;

        try
        {
            while (!ct.IsCancellationRequested && _captureSession != IntPtr.Zero)
            {
                int hr = NativeEngineInterop.TabExtend_StepCaptureAndEncode(
                    _captureSession,
                    timeoutMs: 16,
                    cb,
                    GCHandle.ToIntPtr(selfHandle));

                if (hr == 0)
                {
                    fpsWindowFrames++;
                }

                long nowMs = sw.ElapsedMilliseconds;
                if (nowMs - fpsWindowStart >= 1000)
                {
                    _actualSendFps = fpsWindowFrames * 1000f / Math.Max(1, nowMs - fpsWindowStart);
                    fpsWindowFrames = 0;
                    fpsWindowStart = nowMs;
                    TelemetryUpdated?.Invoke(GetTelemetry());
                }

                nextTick += framePeriodTicks;
                long remainingTicks = nextTick - sw.ElapsedTicks;
                if (remainingTicks > 0)
                {
                    int sleepMs = (int)(remainingTicks * 1000 / Stopwatch.Frequency);
                    if (sleepMs > 1)
                        Thread.Sleep(sleepMs - 1);
                }
                else
                {
                    nextTick = sw.ElapsedTicks;
                }
            }
        }
        finally
        {
            selfHandle.Free();
        }
    }

    private static unsafe void OnNativeEncodedFrame(IntPtr userContext, NativeEngineInterop.TeEncodedFrame* frame)
    {
        var self = (StreamCoordinator)GCHandle.FromIntPtr(userContext).Target!;
        self.TransmitEncodedFrame(
            new ReadOnlySpan<byte>(frame->Data.ToPointer(), frame->Size),
            frame->TimestampUs,
            frame->IsKeyframe != 0,
            frame->IsCodecConfig != 0);
    }

    private void TransmitEncodedFrame(
        ReadOnlySpan<byte> nalData,
        ulong timestampUs,
        bool isKeyframe,
        bool isCodecConfig)
    {
        if (nalData.IsEmpty)
            return;

        uint frameId = ++_frameCounter;
        Interlocked.Increment(ref _totalFramesSent);

        int maxPayload = ProtocolConstants.MaxVideoPayloadPerDatagram;
        int packetCount = (nalData.Length + maxPayload - 1) / maxPayload;
        if (packetCount == 0) packetCount = 1;

        var baseFlags = VideoPacketFlags.None;
        if (isKeyframe) baseFlags |= VideoPacketFlags.Keyframe;
        if (isCodecConfig) baseFlags |= VideoPacketFlags.CodecConfig;

        if (_transportMode == TransportMode.WiFiUdp && _udpSender is not null && _udpTarget is not null && _videoAes is not null && _sessionSalt is not null)
        {
            byte[] datagramBuf = ArrayPool<byte>.Shared.Rent(
                ProtocolConstants.VideoHeaderSize + maxPayload + ProtocolConstants.AesGcmTagSize);
            try
            {
                for (int i = 0; i < packetCount; i++)
                {
                    int offset = i * maxPayload;
                    int sliceLen = Math.Min(maxPayload, nalData.Length - offset);
                    var flags = baseFlags | (i == packetCount - 1 ? VideoPacketFlags.EndOfFrame : VideoPacketFlags.None);

                    var header = new VideoPacketHeader(
                        flags, _codec, frameId, (ushort)i, (ushort)packetCount, timestampUs, (ushort)sliceLen);

                    int totalBytes = CryptoHelper.EncryptVideoPacket(
                        _videoAes,
                        _sessionSalt,
                        header,
                        nalData.Slice(offset, sliceLen),
                        datagramBuf);

                    _udpSender.Send(datagramBuf, totalBytes, _udpTarget);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(datagramBuf);
            }
        }
        else if (_activeClient is not null)
        {
            // USB TCP / USB AOA transport: send frame directly over the control/multiplexed stream.
            byte[] packet = new byte[ProtocolConstants.VideoHeaderSize + nalData.Length];
            var header = new VideoPacketHeader(
                baseFlags | VideoPacketFlags.EndOfFrame,
                _codec,
                frameId,
                PacketIndex: 0,
                PacketCount: 1,
                timestampUs,
                PayloadLength: (ushort)Math.Min(nalData.Length, ushort.MaxValue));
            header.WriteTo(packet.AsSpan(0, ProtocolConstants.VideoHeaderSize));
            nalData.CopyTo(packet.AsSpan(ProtocolConstants.VideoHeaderSize));

            _activeClient.SendBinaryFrameAsync(ControlMessageType.VideoStreamFrame, packet).AsTask().GetAwaiter().GetResult();
        }
    }

    public async Task StopActiveStreamAsync()
    {
        if (_streamCts is not null)
        {
            await _streamCts.CancelAsync().ConfigureAwait(false);
            if (_streamTask is not null)
            {
                try { await _streamTask.ConfigureAwait(false); } catch { }
            }
            _streamCts.Dispose();
            _streamCts = null;
            _streamTask = null;
        }

        lock (_stateLock)
        {
            if (_captureSession != IntPtr.Zero)
            {
                NativeEngineInterop.TabExtend_DestroyCaptureEncodeSession(_captureSession);
                _captureSession = IntPtr.Zero;
            }
            _videoAes?.Dispose();
            _videoAes = null;
            _udpSender?.Dispose();
            _udpSender = null;
            _activeClient = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopActiveStreamAsync().ConfigureAwait(false);
        if (_inputInjector != IntPtr.Zero)
        {
            NativeEngineInterop.TabExtend_DestroyInputInjector(_inputInjector);
            _inputInjector = IntPtr.Zero;
        }
    }
}

package com.tabextend.client.network

import android.os.Build
import android.util.Base64
import com.tabextend.client.data.ClientSettings
import com.tabextend.client.data.SettingsRepository
import com.tabextend.client.protocol.ControlFraming
import com.tabextend.client.protocol.ControlMessageType
import com.tabextend.client.protocol.CryptoUtil
import com.tabextend.client.protocol.DiscoveredHost
import com.tabextend.client.protocol.FrameReassembler
import com.tabextend.client.protocol.NormalizedInputEvent
import com.tabextend.client.protocol.ProtocolConstants
import com.tabextend.client.protocol.ReassembledFrame
import com.tabextend.client.protocol.TransportMode
import com.tabextend.client.protocol.VideoCodecType
import com.tabextend.client.protocol.VideoPacketHeader
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import org.json.JSONObject
import java.io.InputStream
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.security.MessageDigest
import java.security.cert.X509Certificate
import java.util.concurrent.atomic.AtomicInteger
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager

sealed class SessionState {
    data object Disconnected : SessionState()
    data class Connecting(val hostName: String, val attempt: Int = 1) : SessionState()
    data class PairingPrompt(val hostName: String, val sixDigitCode: String) : SessionState()
    data class Streaming(
        val hostName: String,
        val width: Int,
        val height: Int,
        val fps: Int,
        val codec: VideoCodecType,
        val rttMs: Int,
        val transportMode: TransportMode
    ) : SessionState()
    data class Error(val message: String) : SessionState()
}

class TabExtendSessionClient(
    private val settingsRepo: SettingsRepository,
    private val onVideoFrame: (ReassembledFrame) -> Unit,
    private val getDecoderStats: () -> Pair<Float, Float> // (fps, decodeLatencyMs)
) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    private val _state = MutableStateFlow<SessionState>(SessionState.Disconnected)
    val state: StateFlow<SessionState> = _state

    private var connectionJob: Job? = null
    private var activeOutput: OutputStream? = null
    private val writeLock = Any()
    private val pingSeq = AtomicInteger(0)

    @Volatile private var userRequestedDisconnect = false
    @Volatile private var currentHost: DiscoveredHost? = null
    @Volatile private var sessionKey: ByteArray? = null
    @Volatile private var sessionSalt: ByteArray? = null
    @Volatile private var lastRttMs: Int = 0
    @Volatile private var lastPongTimeMs: Long = 0L

    private val reassembler = FrameReassembler(
        onPacketLossDetected = { requestIdr() }
    )

    fun connect(host: DiscoveredHost, settingsProvider: () -> ClientSettings) {
        userRequestedDisconnect = false
        currentHost = host
        connectionJob?.cancel()
        connectionJob = scope.launch {
            var attempt = 1
            while (isActive && !userRequestedDisconnect) {
                val settings = settingsProvider()
                try {
                    _state.value = SessionState.Connecting(host.hostName, attempt)
                    runSingleSession(host, settings)
                } catch (ex: Exception) {
                    if (userRequestedDisconnect) break
                    _state.value = SessionState.Error(ex.message ?: "Connection lost")
                }

                if (userRequestedDisconnect || !settings.autoReconnect) {
                    break
                }
                val backoffMs = (1000L * attempt).coerceAtMost(8000L)
                delay(backoffMs)
                attempt++
            }
            if (userRequestedDisconnect) {
                _state.value = SessionState.Disconnected
            }
        }
    }

    fun disconnect() {
        userRequestedDisconnect = true
        runCatching {
            activeOutput?.let { out ->
                synchronized(writeLock) {
                    ControlFraming.writeJson(out, ControlMessageType.STREAM_STOP, JSONObject())
                }
            }
        }
        connectionJob?.cancel()
        connectionJob = null
        activeOutput = null
        _state.value = SessionState.Disconnected
    }

    fun sendInputBatch(events: List<NormalizedInputEvent>) {
        if (events.isEmpty()) return
        val out = activeOutput ?: return
        val payload = NormalizedInputEvent.serializeBatch(events)
        scope.launch {
            runCatching {
                synchronized(writeLock) {
                    ControlFraming.writeFrame(out, ControlMessageType.INPUT_EVENT_BATCH, payload)
                }
            }
        }
    }

    fun requestIdr() {
        val out = activeOutput ?: return
        scope.launch {
            runCatching {
                synchronized(writeLock) {
                    ControlFraming.writeJson(out, ControlMessageType.REQUEST_IDR, JSONObject())
                }
            }
        }
    }

    private suspend fun runSingleSession(host: DiscoveredHost, settings: ClientSettings) {
        val deviceId = settingsRepo.getOrCreateDeviceId()
        val transportMode = if (host.isUsb || host.address == "127.0.0.1") {
            TransportMode.USB_ADB_TCP
        } else {
            TransportMode.WIFI_UDP
        }

        val pinnedFp = settingsRepo.getPinnedFingerprint(host.hostId)
        var negotiatedServerFp = host.tlsFingerprintSha256

        val trustManager = arrayOf<TrustManager>(object : X509TrustManager {
            override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) {}
            override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
                val cert = chain.firstOrNull() ?: throw SecurityException("No server certificate")
                val digest = MessageDigest.getInstance("SHA-256").digest(cert.encoded)
                val fp = digest.joinToString("") { "%02X".format(it) }
                negotiatedServerFp = fp
                if (!pinnedFp.isNullOrBlank() && !pinnedFp.equals(fp, ignoreCase = true)) {
                    throw SecurityException("Host TLS fingerprint mismatch!")
                }
            }
            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
        })

        val sslCtx = SSLContext.getInstance("TLSv1.3").apply { init(null, trustManager, null) }
        val socket = sslCtx.socketFactory.createSocket() as SSLSocket
        socket.use { tlsSocket ->
            tlsSocket.connect(InetSocketAddress(host.address, host.controlPort), 4000)
            tlsSocket.tcpNoDelay = true
            tlsSocket.startHandshake()

            val input: InputStream = tlsSocket.inputStream
            val output: OutputStream = tlsSocket.outputStream
            activeOutput = output

            val existingToken = settingsRepo.getHostAuthToken(host.hostId)
            val helloJson = JSONObject().apply {
                put("protocolVersion", ProtocolConstants.PROTOCOL_VERSION)
                put("deviceId", deviceId)
                put("deviceName", Build.MODEL ?: "Galaxy Tab S7+")
                put("deviceModel", "${Build.MANUFACTURER} ${Build.MODEL}")
                put("nativeWidth", 2800)
                put("nativeHeight", 1752)
                put("supportsHevc", true)
                put("supportsStylus", true)
                put("transportMode", transportMode.wireName)
                if (existingToken != null) put("existingAuthToken", existingToken)
            }
            ControlFraming.writeJson(output, ControlMessageType.CLIENT_HELLO, helloJson)

            val serverHelloFrame = ControlFraming.readFrame(input)
                ?: throw IllegalStateException("Server closed connection during handshake")
            val serverHello = JSONObject(String(serverHelloFrame.payload, Charsets.UTF_8))
            val realHostId = serverHello.optString("hostId", host.hostId)
            val hostName = serverHello.optString("hostName", host.hostName)
            val pairingRequired = serverHello.optBoolean("pairingRequired", true)
            val challengeNonce = serverHello.optString("authChallengeNonce", "")

            val savedToken = settingsRepo.getHostAuthToken(realHostId) ?: existingToken
            if (!pairingRequired && savedToken != null && challengeNonce.isNotBlank()) {
                val hmac = CryptoUtil.computeHmacSha256Base64(savedToken, challengeNonce)
                ControlFraming.writeJson(
                    output,
                    ControlMessageType.AUTH_TOKEN_RESPONSE,
                    JSONObject().apply {
                        put("deviceId", deviceId)
                        put("hmacBase64", hmac)
                    }
                )
            } else {
                ControlFraming.writeJson(
                    output,
                    ControlMessageType.PAIR_REQUEST,
                    JSONObject().apply {
                        put("deviceId", deviceId)
                        put("deviceName", "Galaxy Tab S7+")
                        put("deviceModel", Build.MODEL ?: "SM-T970")
                    }
                )
                val promptFrame = ControlFraming.readFrame(input)
                    ?: throw IllegalStateException("Disconnected during pairing prompt")
                if (promptFrame.type == ControlMessageType.PAIR_CODE_PROMPT) {
                    val code = JSONObject(String(promptFrame.payload, Charsets.UTF_8)).optString("sixDigitCode", "------")
                    _state.value = SessionState.PairingPrompt(hostName, code)
                }
            }

            val authOutcome = ControlFraming.readFrame(input)
                ?: throw IllegalStateException("Disconnected waiting for pairing approval")
            if (authOutcome.type == ControlMessageType.PAIR_REJECT) {
                val reason = JSONObject(String(authOutcome.payload, Charsets.UTF_8)).optString("reason", "Rejected")
                throw SecurityException(reason)
            }
            if (authOutcome.type != ControlMessageType.PAIR_APPROVE) {
                throw IllegalStateException("Unexpected auth frame: ${authOutcome.type}")
            }
            val issuedToken = JSONObject(String(authOutcome.payload, Charsets.UTF_8)).optString("authToken", "")
            if (issuedToken.isNotBlank()) {
                settingsRepo.saveHostTrust(realHostId, issuedToken, negotiatedServerFp)
            }

            // Open UDP video socket if Wi-Fi mode
            val udpSocket: DatagramSocket? = if (transportMode == TransportMode.WIFI_UDP) {
                DatagramSocket(0).apply {
                    receiveBufferSize = 2 * 1024 * 1024
                    soTimeout = 1000
                }
            } else null

            try {
                val reqWidth = settings.resolution.width
                val reqHeight = settings.resolution.height
                val startReq = JSONObject().apply {
                    put("width", reqWidth)
                    put("height", reqHeight)
                    put("targetFps", settings.targetFps)
                    put("codec", settings.codec.name.lowercase())
                    put("initialBitrateBps", settings.bitrateMbps * 1_000_000)
                    put("adaptiveBitrate", settings.adaptiveBitrate)
                    put("transportMode", transportMode.wireName)
                    put("clientVideoUdpPort", udpSocket?.localPort ?: 0)
                }
                ControlFraming.writeJson(output, ControlMessageType.STREAM_START, startReq)

                val ackFrame = ControlFraming.readFrame(input)
                    ?: throw IllegalStateException("No STREAM_ACK from host")
                val ack = JSONObject(String(ackFrame.payload, Charsets.UTF_8))
                if (!ack.optBoolean("accepted", false)) {
                    throw IllegalStateException(ack.optString("errorMessage", "Stream rejected"))
                }

                val keyB64 = ack.optString("sessionKeyBase64", "")
                val saltB64 = ack.optString("sessionSaltBase64", "")
                if (keyB64.isNotBlank() && saltB64.isNotBlank()) {
                    sessionKey = Base64.decode(keyB64, Base64.DEFAULT)
                    sessionSalt = Base64.decode(saltB64, Base64.DEFAULT)
                }

                val actualW = ack.optInt("width", reqWidth)
                val actualH = ack.optInt("height", reqHeight)
                val actualFps = ack.optInt("actualFps", settings.targetFps)
                lastPongTimeMs = System.currentTimeMillis()

                _state.value = SessionState.Streaming(
                    hostName, actualW, actualH, actualFps, settings.codec, lastRttMs, transportMode
                )

                val udpJob = udpSocket?.let { sock ->
                    scope.launch { receiveUdpVideoLoop(sock) }
                }

                val heartbeatJob = scope.launch {
                    while (isActive && !tlsSocket.isClosed) {
                        delay(1000)
                        if (System.currentTimeMillis() - lastPongTimeMs > 5000L) {
                            runCatching { tlsSocket.close() }
                            break
                        }
                        val seq = pingSeq.incrementAndGet()
                        val ping = JSONObject().apply {
                            put("timestampUtcTicks", System.currentTimeMillis())
                            put("sequence", seq)
                        }
                        val (decFps, decLatency) = getDecoderStats()
                        val stats = JSONObject().apply {
                            put("lastFrameId", 0)
                            put("clientFps", decFps)
                            put("decodeLatencyMs", decLatency)
                            put("packetLossRate", reassembler.consumePacketLossRate())
                            put("jitterMs", 0f)
                        }
                        runCatching {
                            synchronized(writeLock) {
                                ControlFraming.writeJson(output, ControlMessageType.PING, ping)
                                ControlFraming.writeJson(output, ControlMessageType.STATS_REPORT, stats)
                            }
                        }
                    }
                }

                try {
                    while (!tlsSocket.isClosed && !userRequestedDisconnect) {
                        val frame = ControlFraming.readFrame(input) ?: break
                        when (frame.type) {
                            ControlMessageType.PONG -> {
                                val pong = JSONObject(String(frame.payload, Charsets.UTF_8))
                                val sentMs = pong.optLong("clientTimestampUtcTicks", 0L)
                                lastPongTimeMs = System.currentTimeMillis()
                                if (sentMs > 0) {
                                    lastRttMs = (lastPongTimeMs - sentMs).toInt().coerceAtLeast(0)
                                    val cur = _state.value
                                    if (cur is SessionState.Streaming) {
                                        _state.value = cur.copy(rttMs = lastRttMs)
                                    }
                                }
                            }
                            ControlMessageType.VIDEO_STREAM_FRAME -> {
                                // Multiplexed USB frame
                                val hdr = VideoPacketHeader.tryRead(frame.payload)
                                if (hdr != null && frame.payload.size >= ProtocolConstants.VIDEO_HEADER_SIZE + hdr.payloadLength) {
                                    val nal = frame.payload.copyOfRange(
                                        ProtocolConstants.VIDEO_HEADER_SIZE,
                                        frame.payload.size
                                    )
                                    onVideoFrame(
                                        ReassembledFrame(
                                            hdr.frameId, hdr.codec, hdr.timestampUs,
                                            hdr.isKeyframe, hdr.isCodecConfig, nal
                                        )
                                    )
                                }
                            }
                            else -> {}
                        }
                    }
                } finally {
                    heartbeatJob.cancel()
                    udpJob?.cancel()
                }
            } finally {
                udpSocket?.close()
            }
        }
    }

    private fun receiveUdpVideoLoop(sock: DatagramSocket) {
        val buf = ByteArray(2048)
        val pkt = DatagramPacket(buf, buf.size)
        while (!sock.isClosed && !userRequestedDisconnect) {
            try {
                sock.receive(pkt)
                val hdr = VideoPacketHeader.tryRead(pkt.data, pkt.length) ?: continue
                val key = sessionKey
                val salt = sessionSalt
                val payload = if (hdr.isEncrypted && key != null && salt != null) {
                    CryptoUtil.decryptVideoPacket(key, salt, pkt.data, pkt.length, hdr) ?: continue
                } else {
                    pkt.data.copyOfRange(ProtocolConstants.VIDEO_HEADER_SIZE, pkt.length)
                }
                val assembled = reassembler.pushPacket(hdr, payload)
                if (assembled != null) {
                    onVideoFrame(assembled)
                }
            } catch (_: Exception) {
                // Socket timeout or transient receive error
            }
        }
    }
}

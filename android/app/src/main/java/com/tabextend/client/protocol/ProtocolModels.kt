package com.tabextend.client.protocol

import org.json.JSONArray
import org.json.JSONObject
import java.io.DataInputStream
import java.io.EOFException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

object ProtocolConstants {
    const val PROTOCOL_VERSION = 1
    const val DISCOVERY_UDP_PORT = 38600
    const val CONTROL_TCP_PORT = 38601
    const val VIDEO_UDP_PORT = 38602
    const val MDNS_SERVICE_TYPE = "_tabextend._tcp."

    const val CONTROL_MAGIC: Short = 0x5854 // 'T', 'X' LE
    const val VIDEO_MAGIC: Short = 0x5654   // 'T', 'V' LE
    const val DISCOVERY_MAGIC: Int = 0x50445854 // "TXDP" LE

    const val CONTROL_HEADER_SIZE = 8
    const val MAX_CONTROL_PAYLOAD = 1024 * 1024
    const val VIDEO_HEADER_SIZE = 24
    const val AES_GCM_TAG_SIZE = 16
}

enum class ControlMessageType(val code: Int) {
    CLIENT_HELLO(0x01),
    SERVER_HELLO(0x02),
    PAIR_REQUEST(0x03),
    PAIR_CODE_PROMPT(0x04),
    PAIR_APPROVE(0x05),
    PAIR_REJECT(0x06),
    AUTH_TOKEN_CHALLENGE(0x07),
    AUTH_TOKEN_RESPONSE(0x08),
    STREAM_START(0x10),
    STREAM_STOP(0x11),
    STREAM_CONFIG_UPDATE(0x12),
    REQUEST_IDR(0x13),
    STATS_REPORT(0x14),
    STREAM_ACK(0x15),
    INPUT_EVENT_BATCH(0x20),
    VIDEO_STREAM_FRAME(0x21),
    PING(0x30),
    PONG(0x31),
    ERROR(0x7F);

    companion object {
        fun fromCode(code: Int): ControlMessageType? = entries.firstOrNull { it.code == code }
    }
}

enum class VideoCodecType(val code: Int, val mimeType: String) {
    H264(1, "video/avc"),
    HEVC(2, "video/hevc");

    companion object {
        fun fromCode(code: Int): VideoCodecType = entries.firstOrNull { it.code == code } ?: H264
    }
}

enum class TransportMode(val code: Int, val wireName: String) {
    WIFI_UDP(1, "wiFiUdp"),
    USB_ADB_TCP(2, "usbAdbTcp"),
    USB_ACCESSORY(3, "usbAccessory")
}

data class ControlFrame(val type: ControlMessageType, val flags: Int, val payload: ByteArray)

object ControlFraming {
    fun writeFrame(out: OutputStream, type: ControlMessageType, payload: ByteArray, flags: Int = 0) {
        val header = ByteBuffer.allocate(ProtocolConstants.CONTROL_HEADER_SIZE)
            .order(ByteOrder.LITTLE_ENDIAN)
            .putShort(ProtocolConstants.CONTROL_MAGIC)
            .put(type.code.toByte())
            .put(flags.toByte())
            .putInt(payload.size)
            .array()
        out.write(header)
        if (payload.isNotEmpty()) {
            out.write(payload)
        }
        out.flush()
    }

    fun writeJson(out: OutputStream, type: ControlMessageType, json: JSONObject) {
        writeFrame(out, type, json.toString().toByteArray(Charsets.UTF_8))
    }

    fun readFrame(input: InputStream): ControlFrame? {
        val dis = DataInputStream(input)
        val headerBytes = ByteArray(ProtocolConstants.CONTROL_HEADER_SIZE)
        try {
            dis.readFully(headerBytes)
        } catch (_: EOFException) {
            return null
        }

        val bb = ByteBuffer.wrap(headerBytes).order(ByteOrder.LITTLE_ENDIAN)
        val magic = bb.short
        if (magic != ProtocolConstants.CONTROL_MAGIC) {
            throw IllegalStateException("Invalid TabExtend control frame magic: $magic")
        }
        val typeCode = bb.get().toInt() and 0xFF
        val flags = bb.get().toInt() and 0xFF
        val length = bb.int
        if (length < 0 || length > ProtocolConstants.MAX_CONTROL_PAYLOAD) {
            throw IllegalStateException("Invalid control payload length: $length")
        }
        val payload = ByteArray(length)
        if (length > 0) {
            dis.readFully(payload)
        }
        val type = ControlMessageType.fromCode(typeCode)
            ?: throw IllegalStateException("Unknown ControlMessageType: $typeCode")
        return ControlFrame(type, flags, payload)
    }
}

data class DiscoveredHost(
    val hostId: String,
    val hostName: String,
    val address: String,
    val controlPort: Int,
    val videoPort: Int,
    val tlsFingerprintSha256: String,
    val virtualDisplayAvailable: Boolean,
    val supportsHevc: Boolean,
    val isUsb: Boolean = false
) {
    companion object {
        fun fromAnnouncementBytes(datagram: ByteArray, senderAddress: String): DiscoveredHost? {
            if (datagram.size <= 4) return null
            val magic = ByteBuffer.wrap(datagram, 0, 4).order(ByteOrder.LITTLE_ENDIAN).int
            if (magic != ProtocolConstants.DISCOVERY_MAGIC) return null

            return try {
                val json = JSONObject(String(datagram, 4, datagram.size - 4, Charsets.UTF_8))
                val addrs = json.optJSONArray("localAddresses") ?: JSONArray()
                val preferredIp = if (addrs.length() > 0) addrs.optString(0, senderAddress) else senderAddress
                DiscoveredHost(
                    hostId = json.getString("hostId"),
                    hostName = json.getString("hostName"),
                    address = senderAddress.ifBlank { preferredIp },
                    controlPort = json.optInt("controlPort", ProtocolConstants.CONTROL_TCP_PORT),
                    videoPort = json.optInt("videoPort", ProtocolConstants.VIDEO_UDP_PORT),
                    tlsFingerprintSha256 = json.optString("tlsFingerprintSha256", ""),
                    virtualDisplayAvailable = json.optBoolean("virtualDisplayAvailable", false),
                    supportsHevc = json.optBoolean("supportsHevc", false),
                    isUsb = false
                )
            } catch (_: Exception) {
                null
            }
        }
    }
}

data class VideoPacketHeader(
    val flags: Int,
    val codec: VideoCodecType,
    val frameId: Long,
    val packetIndex: Int,
    val packetCount: Int,
    val timestampUs: Long,
    val payloadLength: Int
) {
    val isKeyframe: Boolean get() = (flags and 0x01) != 0
    val isCodecConfig: Boolean get() = (flags and 0x02) != 0
    val isEndOfFrame: Boolean get() = (flags and 0x04) != 0
    val isEncrypted: Boolean get() = (flags and 0x08) != 0

    companion object {
        fun tryRead(buffer: ByteArray, length: Int = buffer.size): VideoPacketHeader? {
            if (length < ProtocolConstants.VIDEO_HEADER_SIZE) return null
            val bb = ByteBuffer.wrap(buffer, 0, ProtocolConstants.VIDEO_HEADER_SIZE).order(ByteOrder.LITTLE_ENDIAN)
            if (bb.short != ProtocolConstants.VIDEO_MAGIC) return null
            val flags = bb.get().toInt() and 0xFF
            val codec = VideoCodecType.fromCode(bb.get().toInt() and 0xFF)
            val frameId = bb.int.toLong() and 0xFFFFFFFFL
            val packetIndex = bb.short.toInt() and 0xFFFF
            val packetCount = bb.short.toInt() and 0xFFFF
            val timestampUs = bb.long
            val payloadLength = bb.short.toInt() and 0xFFFF
            return VideoPacketHeader(flags, codec, frameId, packetIndex, packetCount, timestampUs, payloadLength)
        }
    }
}

object CryptoUtil {
    fun computeHmacSha256Base64(secret: String, nonceBase64: String): String {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(secret.toByteArray(Charsets.UTF_8), "HmacSHA256"))
        val nonce = android.util.Base64.decode(nonceBase64, android.util.Base64.DEFAULT)
        return android.util.Base64.encodeToString(mac.doFinal(nonce), android.util.Base64.NO_WRAP)
    }

    fun decryptVideoPacket(
        sessionKey: ByteArray,
        sessionSalt4: ByteArray,
        datagram: ByteArray,
        datagramLength: Int,
        header: VideoPacketHeader
    ): ByteArray? {
        val payloadOffset = ProtocolConstants.VIDEO_HEADER_SIZE
        if (!header.isEncrypted) {
            if (datagramLength < payloadOffset + header.payloadLength) return null
            return datagram.copyOfRange(payloadOffset, payloadOffset + header.payloadLength)
        }

        val expectedLen = payloadOffset + header.payloadLength + ProtocolConstants.AES_GCM_TAG_SIZE
        if (datagramLength < expectedLen) return null

        val nonce = ByteArray(12)
        System.arraycopy(sessionSalt4, 0, nonce, 0, 4)
        ByteBuffer.wrap(nonce, 4, 8).order(ByteOrder.LITTLE_ENDIAN)
            .putInt(header.frameId.toInt())
            .putShort(header.packetIndex.toShort())
            .putShort(0)

        return try {
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(sessionKey, "AES"), GCMParameterSpec(128, nonce))
            cipher.updateAAD(datagram, 0, payloadOffset)
            cipher.doFinal(datagram, payloadOffset, header.payloadLength + ProtocolConstants.AES_GCM_TAG_SIZE)
        } catch (_: Exception) {
            null
        }
    }
}

data class NormalizedInputEvent(
    val kind: Int,
    val action: Int,
    val pointerId: Int,
    val normalizedX: Float,
    val normalizedY: Float,
    val pressure: Float = 0f,
    val tiltX: Float = 0f,
    val tiltY: Float = 0f,
    val deltaX: Float = 0f,
    val deltaY: Float = 0f,
    val buttons: Int = 0,
    val penFlags: Int = 0,
    val virtualKey: Int = 0,
    val isKeyDown: Boolean = false,
    val unicodeCodePoint: Int = 0
) {
    companion object {
        const val KIND_MOUSE_MOVE = 1
        const val KIND_MOUSE_BUTTON = 2
        const val KIND_MOUSE_SCROLL = 3
        const val KIND_TOUCH_CONTACT = 4
        const val KIND_PEN_SAMPLE = 5
        const val KIND_KEY_EVENT = 6
        const val KIND_UNICODE_TEXT = 7

        const val ACTION_HOVER = 0
        const val ACTION_DOWN = 1
        const val ACTION_MOVE = 2
        const val ACTION_UP = 3
        const val ACTION_CANCEL = 4

        const val BTN_LEFT = 1 shl 0
        const val BTN_RIGHT = 1 shl 1
        const val BTN_MIDDLE = 1 shl 2

        const val PEN_IN_RANGE = 1 shl 0
        const val PEN_IN_CONTACT = 1 shl 1
        const val PEN_BARREL = 1 shl 2
        const val PEN_ERASER = 1 shl 3

        fun serializeBatch(events: List<NormalizedInputEvent>): ByteArray {
            val bb = ByteBuffer.allocate(2 + events.size * 32).order(ByteOrder.LITTLE_ENDIAN)
            bb.putShort(events.size.toShort())
            for (ev in events) {
                bb.put(ev.kind.toByte())
                bb.put(ev.action.toByte())
                bb.put(ev.buttons.toByte())
                bb.put(ev.penFlags.toByte())
                bb.putInt(ev.pointerId)
                if (ev.kind == KIND_UNICODE_TEXT) {
                    bb.putInt(ev.unicodeCodePoint)
                } else {
                    bb.putFloat(ev.normalizedX)
                }
                bb.putFloat(ev.normalizedY)
                bb.putFloat(ev.pressure)
                bb.putFloat(ev.tiltX)
                bb.putFloat(ev.tiltY)
                if (ev.kind == KIND_KEY_EVENT || ev.kind == KIND_UNICODE_TEXT) {
                    bb.putShort(ev.virtualKey.toShort())
                    bb.put(if (ev.isKeyDown) 1.toByte() else 0.toByte())
                    bb.put(0.toByte())
                } else {
                    val dx = (ev.deltaX * 120f).toInt().coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
                    val dy = (ev.deltaY * 120f).toInt().coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
                    bb.putShort(dx.toShort())
                    bb.putShort(dy.toShort())
                }
            }
            return bb.array()
        }
    }
}

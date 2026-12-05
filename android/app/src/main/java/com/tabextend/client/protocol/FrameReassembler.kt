package com.tabextend.client.protocol

import java.io.ByteArrayOutputStream

data class ReassembledFrame(
    val frameId: Long,
    val codec: VideoCodecType,
    val timestampUs: Long,
    val isKeyframe: Boolean,
    val isCodecConfig: Boolean,
    val data: ByteArray
)

/**
 * Low-latency frame reassembler for UDP video packets.
 * Never stalls waiting indefinitely for lost packets: if a newer frame completes
 * or packet gaps exceed threshold, drops stale partial frames and requests an IDR.
 */
class FrameReassembler(
    private val onPacketLossDetected: () -> Unit
) {
    private class PendingFrame(
        val frameId: Long,
        val codec: VideoCodecType,
        val packetCount: Int,
        val timestampUs: Long,
        val isKeyframe: Boolean,
        val isCodecConfig: Boolean
    ) {
        val chunks = arrayOfNulls<ByteArray>(packetCount)
        var receivedCount = 0
    }

    private val pending = LinkedHashMap<Long, PendingFrame>(8)
    private var lastCompletedFrameId: Long = 0
    private var expectedTotalPackets: Long = 0
    private var receivedTotalPackets: Long = 0
    private var lastIdrRequestMs: Long = 0

    fun pushPacket(header: VideoPacketHeader, payload: ByteArray): ReassembledFrame? {
        if (header.packetCount <= 0 || header.packetIndex >= header.packetCount) return null
        if (header.frameId <= lastCompletedFrameId && lastCompletedFrameId > 0) return null

        // Single-packet fast path (most P-frames and codec config packets)
        if (header.packetCount == 1) {
            if (lastCompletedFrameId > 0 && header.frameId > lastCompletedFrameId + 1) {
                triggerLossRecovery(header.frameId - lastCompletedFrameId - 1)
            }
            lastCompletedFrameId = header.frameId
            expectedTotalPackets++
            receivedTotalPackets++
            pending.keys.removeAll { it <= header.frameId }
            return ReassembledFrame(
                header.frameId, header.codec, header.timestampUs,
                header.isKeyframe, header.isCodecConfig, payload
            )
        }

        val frame = pending.getOrPut(header.frameId) {
            expectedTotalPackets += header.packetCount
            PendingFrame(
                header.frameId, header.codec, header.packetCount,
                header.timestampUs, header.isKeyframe, header.isCodecConfig
            )
        }

        if (frame.chunks[header.packetIndex] == null) {
            frame.chunks[header.packetIndex] = payload
            frame.receivedCount++
            receivedTotalPackets++
        }

        if (frame.receivedCount == frame.packetCount) {
            val out = ByteArrayOutputStream(frame.packetCount * 1300)
            for (chunk in frame.chunks) {
                out.write(chunk!!)
            }
            lastCompletedFrameId = frame.frameId
            pending.keys.removeAll { it <= frame.frameId }
            return ReassembledFrame(
                frame.frameId, frame.codec, frame.timestampUs,
                frame.isKeyframe, frame.isCodecConfig, out.toByteArray()
            )
        }

        // Prune stale incomplete frames (> 2 frames behind) to avoid buffering lag.
        if (pending.size > 3) {
            val oldest = pending.keys.minOrNull()
            if (oldest != null && oldest < header.frameId - 2) {
                pending.remove(oldest)
                triggerLossRecovery(1)
            }
        }
        return null
    }

    fun consumePacketLossRate(): Float {
        if (expectedTotalPackets <= 0) return 0f
        val lost = (expectedTotalPackets - receivedTotalPackets).coerceAtLeast(0)
        val rate = lost.toFloat() / expectedTotalPackets.toFloat()
        expectedTotalPackets = 0
        receivedTotalPackets = 0
        return rate.coerceIn(0f, 1f)
    }

    private fun triggerLossRecovery(missingCount: Long) {
        if (missingCount <= 0) return
        val now = System.currentTimeMillis()
        if (now - lastIdrRequestMs > 350) {
            lastIdrRequestMs = now
            onPacketLossDetected()
        }
    }
}

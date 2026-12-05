package com.tabextend.client

import com.tabextend.client.protocol.FrameReassembler
import com.tabextend.client.protocol.NormalizedInputEvent
import com.tabextend.client.protocol.ProtocolConstants
import com.tabextend.client.protocol.VideoCodecType
import com.tabextend.client.protocol.VideoPacketHeader
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.nio.ByteBuffer
import java.nio.ByteOrder

class ProtocolAndReassemblerTest {
    @Test
    fun frameReassembler_handlesOutOfOrderFragments() {
        var idrRequests = 0
        val reassembler = FrameReassembler { idrRequests++ }

        val h0 = VideoPacketHeader(0x01, VideoCodecType.H264, 10, 0, 2, 1000L, 4)
        val h1 = VideoPacketHeader(0x05, VideoCodecType.H264, 10, 1, 2, 1000L, 3)

        assertNull(reassembler.pushPacket(h1, byteArrayOf(5, 6, 7)))
        val full = reassembler.pushPacket(h0, byteArrayOf(1, 2, 3, 4))
        assertNotNull(full)
        assertArrayEquals(byteArrayOf(1, 2, 3, 4, 5, 6, 7), full!!.data)
        assertTrue(full.isKeyframe)
        assertEquals(0, idrRequests)
    }

    @Test
    fun inputBatch_serializesExact32ByteRecords() {
        val batch = NormalizedInputEvent.serializeBatch(
            listOf(
                NormalizedInputEvent(
                    kind = NormalizedInputEvent.KIND_PEN_SAMPLE,
                    action = NormalizedInputEvent.ACTION_MOVE,
                    pointerId = 1,
                    normalizedX = 0.25f,
                    normalizedY = 0.75f,
                    pressure = 0.9f,
                    penFlags = NormalizedInputEvent.PEN_IN_RANGE or NormalizedInputEvent.PEN_IN_CONTACT
                )
            )
        )
        assertEquals(2 + 32, batch.size)
        val bb = ByteBuffer.wrap(batch).order(ByteOrder.LITTLE_ENDIAN)
        assertEquals(1, bb.short.toInt())
        assertEquals(NormalizedInputEvent.KIND_PEN_SAMPLE, bb.get().toInt())
        assertEquals(NormalizedInputEvent.ACTION_MOVE, bb.get().toInt())
    }

    @Test
    fun videoHeader_parsesLittleEndianMagic() {
        val buf = ByteBuffer.allocate(ProtocolConstants.VIDEO_HEADER_SIZE).order(ByteOrder.LITTLE_ENDIAN)
            .putShort(ProtocolConstants.VIDEO_MAGIC)
            .put(0x09.toByte())
            .put(VideoCodecType.HEVC.code.toByte())
            .putInt(77)
            .putShort(0)
            .putShort(1)
            .putLong(999999L)
            .putShort(512)
            .putShort(0)
            .array()

        val hdr = VideoPacketHeader.tryRead(buf)
        assertNotNull(hdr)
        assertEquals(77L, hdr!!.frameId)
        assertEquals(VideoCodecType.HEVC, hdr.codec)
        assertTrue(hdr.isEncrypted)
        assertTrue(hdr.isKeyframe)
    }
}

package com.tabextend.client.video

import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.view.Surface
import com.tabextend.client.protocol.ReassembledFrame
import com.tabextend.client.protocol.VideoCodecType
import java.nio.ByteBuffer
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit

/**
 * Hardware MediaCodec Surface decoder tuned for zero-queue low latency.
 * Decodes H.264 / HEVC directly into the SurfaceView's Surface.
 */
class LowLatencyVideoDecoder(
    private val onDecoderError: () -> Unit
) {
    private var codec: MediaCodec? = null
    private var surface: Surface? = null
    private var width: Int = 1920
    private var height: Int = 1200
    private var codecType: VideoCodecType = VideoCodecType.H264
    private var targetFps: Int = 60

    private val queue = LinkedBlockingQueue<ReassembledFrame>(4)
    @Volatile private var running = false
    private var workerThread: Thread? = null

    @Volatile var lastDecodeLatencyMs: Float = 0f
        private set
    @Volatile var measuredFps: Float = 0f
        private set

    fun start(surface: Surface, width: Int, height: Int, fps: Int, codecType: VideoCodecType) {
        stop()
        this.surface = surface
        this.width = width
        this.height = height
        this.targetFps = fps
        this.codecType = codecType

        val mediaCodec = MediaCodec.createDecoderByType(codecType.mimeType)
        val format = MediaFormat.createVideoFormat(codecType.mimeType, width, height).apply {
            setInteger(MediaFormat.KEY_FRAME_RATE, fps)
            setInteger(MediaFormat.KEY_OPERATING_RATE, fps)
            setInteger(MediaFormat.KEY_PRIORITY, 0) // Real-time priority
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
            }
        }

        mediaCodec.configure(format, surface, null, 0)
        mediaCodec.start()
        this.codec = mediaCodec

        running = true
        workerThread = Thread(::decodeLoop, "TabExtend-Decoder").apply {
            priority = Thread.MAX_PRIORITY
            start()
        }
    }

    fun submitFrame(frame: ReassembledFrame) {
        if (!running) return
        // Drop oldest queued frame if decoder stalls so display latency never accumulates.
        while (!queue.offer(frame)) {
            queue.poll()
        }
    }

    private fun decodeLoop() {
        val bufferInfo = MediaCodec.BufferInfo()
        var fpsWindowStart = System.currentTimeMillis()
        var fpsFrames = 0

        try {
            while (running) {
                val frame = queue.poll(10, TimeUnit.MILLISECONDS)
                val mc = codec ?: break

                if (frame != null) {
                    val inIdx = mc.dequeueInputBuffer(5_000)
                    if (inIdx >= 0) {
                        val inputBuf: ByteBuffer? = mc.getInputBuffer(inIdx)
                        inputBuf?.clear()
                        inputBuf?.put(frame.data)
                        var flags = 0
                        if (frame.isCodecConfig) flags = flags or MediaCodec.BUFFER_FLAG_CODEC_CONFIG
                        if (frame.isKeyframe) flags = flags or MediaCodec.BUFFER_FLAG_KEY_FRAME
                        val submitNs = System.nanoTime()
                        mc.queueInputBuffer(inIdx, 0, frame.data.size, submitNs / 1000L, flags)
                    }
                }

                while (running) {
                    val outIdx = mc.dequeueOutputBuffer(bufferInfo, 0)
                    if (outIdx >= 0) {
                        val nowUs = System.nanoTime() / 1000L
                        val latencyMs = ((nowUs - bufferInfo.presentationTimeUs).coerceAtLeast(0L)) / 1000f
                        lastDecodeLatencyMs = if (lastDecodeLatencyMs == 0f) latencyMs else (lastDecodeLatencyMs * 0.8f + latencyMs * 0.2f)
                        mc.releaseOutputBuffer(outIdx, true)
                        fpsFrames++
                    } else {
                        break
                    }
                }

                val nowMs = System.currentTimeMillis()
                if (nowMs - fpsWindowStart >= 1000L) {
                    measuredFps = fpsFrames * 1000f / (nowMs - fpsWindowStart).coerceAtLeast(1L)
                    fpsFrames = 0
                    fpsWindowStart = nowMs
                }
            }
        } catch (_: Exception) {
            if (running) onDecoderError()
        }
    }

    fun stop() {
        running = false
        workerThread?.join(500)
        workerThread = null
        queue.clear()
        runCatching {
            codec?.stop()
            codec?.release()
        }
        codec = null
    }
}

package com.projectlens.mobile.encoder

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build
import android.os.Bundle
import android.util.Log
import android.view.Surface
import java.nio.ByteBuffer

/**
 * Encoder H.264 por hardware (MediaCodec) com entrada por Surface.
 * Os quadros chegam direto da GPU (GlPipeline); a saida e Annex-B, enviada sem recodificacao.
 */
class VideoEncoder(
    val width: Int,
    val height: Int,
    val fps: Int,
    initialBitrate: Int,
    private val onOutput: (flags: Int, ptsUs: Long, data: ByteBuffer, size: Int) -> Unit
) {
    private val codec: MediaCodec
    val inputSurface: Surface
    val codecName: String
    @Volatile private var running = true
    private val drainThread: Thread

    @Volatile var bitrate = initialBitrate
        private set

    @Volatile var encodedFrames = 0L
        private set

    private fun buildFormat(bitrate: Int, bitrateMode: Int?, highProfile: Boolean): MediaFormat =
        MediaFormat.createVideoFormat(MIME, width, height).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_BIT_RATE, bitrate)
            setInteger(MediaFormat.KEY_FRAME_RATE, fps)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2)
            // Reenvia o ultimo quadro se a cena ficar parada (mantem o stream vivo, em microssegundos).
            setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 1_000_000L / fps * 3)
            setInteger(MediaFormat.KEY_PRIORITY, 0) // tempo real
            if (Build.VERSION.SDK_INT >= 29) {
                setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
                setInteger(MediaFormat.KEY_PREPEND_HEADER_TO_SYNC_FRAMES, 1)
            }
            if (Build.VERSION.SDK_INT >= 30) setInteger(MediaFormat.KEY_LATENCY, 1)
            if (bitrateMode != null) setInteger(MediaFormat.KEY_BITRATE_MODE, bitrateMode)
            if (highProfile) {
                setInteger(MediaFormat.KEY_PROFILE, MediaCodecInfo.CodecProfileLevel.AVCProfileHigh)
                setInteger(MediaFormat.KEY_LEVEL, MediaCodecInfo.CodecProfileLevel.AVCLevel42)
            }
        }

    init {
        val lookup = MediaFormat.createVideoFormat(MIME, width, height).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_FRAME_RATE, fps)
        }
        val name = MediaCodecList(MediaCodecList.REGULAR_CODECS).findEncoderForFormat(lookup)
            ?: throw IllegalStateException("Nenhum encoder H.264 suporta ${width}x$height@$fps")
        codec = MediaCodec.createByCodecName(name)
        codecName = name
        val caps = codec.codecInfo.getCapabilitiesForType(MIME)
        val enc = caps.encoderCapabilities
        val mode = when {
            enc.isBitrateModeSupported(MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR) -> MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR
            enc.isBitrateModeSupported(MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_VBR) -> MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_VBR
            else -> null
        }
        // Perfil High quando disponivel (melhor qualidade por bit; o decoder do PC suporta).
        val high = caps.profileLevels.any { it.profile == MediaCodecInfo.CodecProfileLevel.AVCProfileHigh }
        try {
            codec.configure(buildFormat(initialBitrate, mode, high), null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        } catch (e: Exception) {
            // Alguns encoders recusam perfil/nivel explicitos: tenta de novo sem eles.
            Log.w(TAG, "configure com perfil High falhou, tentando padrao", e)
            codec.reset()
            codec.configure(buildFormat(initialBitrate, mode, false), null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        }
        inputSurface = codec.createInputSurface()
        codec.start()
        drainThread = Thread({ drain() }, "lens-encoder").apply { start() }
        Log.i(TAG, "Encoder $name ${width}x$height@$fps ${initialBitrate / 1000} kbps")
    }

    private fun drain() {
        android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_DISPLAY)
        val info = MediaCodec.BufferInfo()
        while (running) {
            val idx = try {
                codec.dequeueOutputBuffer(info, 10_000)
            } catch (e: IllegalStateException) {
                break
            }
            if (idx < 0) continue
            val buf = codec.getOutputBuffer(idx)
            if (buf != null && info.size > 0) {
                buf.position(info.offset)
                buf.limit(info.offset + info.size)
                var flags = 0
                if (info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME != 0) flags = flags or 1
                if (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) flags = flags or 2
                if (flags and 2 == 0) encodedFrames++
                try {
                    onOutput(flags, info.presentationTimeUs, buf, info.size)
                } catch (e: Exception) {
                    Log.w(TAG, "Consumidor do encoder falhou", e)
                }
            }
            try { codec.releaseOutputBuffer(idx, false) } catch (_: IllegalStateException) { break }
            if (info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM != 0) break
        }
    }

    /** Ajuste de bitrate em tempo real (controle adaptativo). */
    fun setBitrate(bps: Int) {
        if (bps == bitrate) return
        bitrate = bps
        try {
            codec.setParameters(Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, bps) })
        } catch (e: IllegalStateException) {
            Log.w(TAG, "setBitrate falhou", e)
        }
    }

    fun requestKeyframe() {
        try {
            codec.setParameters(Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) })
        } catch (e: IllegalStateException) {
            Log.w(TAG, "requestKeyframe falhou", e)
        }
    }

    fun release() {
        running = false
        try { drainThread.join(500) } catch (_: InterruptedException) {}
        try { codec.stop() } catch (_: Exception) {}
        try { codec.release() } catch (_: Exception) {}
        try { inputSurface.release() } catch (_: Exception) {}
    }

    companion object {
        private const val TAG = "LensEncoder"
        const val MIME = MediaFormat.MIMETYPE_VIDEO_AVC

        /** Verifica se ha encoder para a resolucao/fps (usado para filtrar perfis 1440p/4K). */
        fun isSupported(w: Int, h: Int, fps: Int): Boolean {
            val f = MediaFormat.createVideoFormat(MIME, w, h).apply {
                setInteger(MediaFormat.KEY_FRAME_RATE, fps)
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            }
            return MediaCodecList(MediaCodecList.REGULAR_CODECS).findEncoderForFormat(f) != null
        }
    }
}

package com.projectlens.mobile.streaming

import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * Cabecalhos dos frames de midia (dentro do envelope cifrado).
 *
 * Video: [u8 flags][i64 BE ptsUs][H.264 Annex-B]
 * Audio: [i64 BE ptsUs][u32 BE sampleRate][u8 canais][PCM s16le intercalado]
 */
object MediaPackets {
    const val VIDEO_HEADER = 9
    const val AUDIO_HEADER = 13

    fun video(flags: Int, ptsUs: Long, data: ByteBuffer, size: Int): ByteArray {
        val out = ByteArray(VIDEO_HEADER + size)
        val bb = ByteBuffer.wrap(out).order(ByteOrder.BIG_ENDIAN)
        bb.put(flags.toByte())
        bb.putLong(ptsUs)
        data.get(out, VIDEO_HEADER, size)
        return out
    }

    fun audio(ptsUs: Long, sampleRate: Int, channels: Int, pcm: ByteArray, size: Int): ByteArray {
        val out = ByteArray(AUDIO_HEADER + size)
        val bb = ByteBuffer.wrap(out).order(ByteOrder.BIG_ENDIAN)
        bb.putLong(ptsUs)
        bb.putInt(sampleRate)
        bb.put(channels.toByte())
        System.arraycopy(pcm, 0, out, AUDIO_HEADER, size)
        return out
    }
}

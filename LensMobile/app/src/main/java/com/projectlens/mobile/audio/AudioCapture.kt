package com.projectlens.mobile.audio

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.AudioTimestamp
import android.media.MediaRecorder
import android.media.audiofx.NoiseSuppressor
import android.os.SystemClock
import android.util.Log
import org.json.JSONObject

class AudioConfig(
    val enabled: Boolean = false,
    val source: String = "mic",
    val gain: Float = 1f,
    val sampleRate: Int = 48000,
    val noiseSuppression: Boolean = true
) {
    fun toJson(): JSONObject = JSONObject()
        .put("enabled", enabled).put("source", source).put("gain", gain.toDouble())
        .put("sampleRate", sampleRate).put("noiseSuppression", noiseSuppression)

    companion object {
        fun fromJson(o: JSONObject) = AudioConfig(
            enabled = o.optBoolean("enabled", false),
            source = o.optString("source", "mic"),
            gain = o.optDouble("gain", 1.0).toFloat().coerceIn(0f, 8f),
            sampleRate = o.optInt("sampleRate", 48000).let { if (it in SUPPORTED_RATES) it else 48000 },
            noiseSuppression = o.optBoolean("noiseSuppression", true)
        )

        val SUPPORTED_RATES = listOf(16000, 44100, 48000)

        /** Fontes expostas ao Lens Studio. */
        val SOURCES = listOf("mic", "camcorder", "voice_recognition", "voice_communication", "unprocessed")
    }
}

/**
 * Captura PCM 16 bits mono do microfone em blocos de 10 ms, aplica ganho,
 * mede o nivel (dBFS) e entrega com timestamp no relogio elapsedRealtime
 * (o mesmo usado nos quadros de video), permitindo sincronizar A/V no PC.
 */
class AudioCapture(
    private val config: AudioConfig,
    private val onChunk: (ptsUs: Long, pcm: ByteArray, size: Int) -> Unit
) {
    @Volatile private var running = false
    private var thread: Thread? = null
    private var record: AudioRecord? = null
    private var ns: NoiseSuppressor? = null

    /** Ultimo nivel RMS em dBFS (-90 = silencio). */
    @Volatile var levelDb = -90.0
        private set

    @SuppressLint("MissingPermission")
    fun start() {
        val src = when (config.source) {
            "camcorder" -> MediaRecorder.AudioSource.CAMCORDER
            "voice_recognition" -> MediaRecorder.AudioSource.VOICE_RECOGNITION
            "voice_communication" -> MediaRecorder.AudioSource.VOICE_COMMUNICATION
            "unprocessed" -> MediaRecorder.AudioSource.UNPROCESSED
            else -> MediaRecorder.AudioSource.MIC
        }
        val rate = config.sampleRate
        val minBuf = AudioRecord.getMinBufferSize(rate, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT)
        val rec = AudioRecord(src, rate, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT, Math.max(minBuf, rate / 5 * 2))
        if (rec.state != AudioRecord.STATE_INITIALIZED) {
            rec.release()
            throw IllegalStateException("Microfone indisponivel (fonte ${config.source})")
        }
        if (config.noiseSuppression && NoiseSuppressor.isAvailable()) {
            ns = NoiseSuppressor.create(rec.audioSessionId)?.also { it.enabled = true }
        }
        record = rec
        running = true
        rec.startRecording()
        thread = Thread({ loop(rec, rate) }, "lens-audio").apply {
            priority = Thread.MAX_PRIORITY
            start()
        }
        Log.i(TAG, "Audio iniciado: ${config.source} $rate Hz, NS=${ns != null}")
    }

    private fun loop(rec: AudioRecord, rate: Int) {
        android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_AUDIO)
        val samples = rate / 100 // 10 ms
        val buf = ShortArray(samples)
        val bytes = ByteArray(samples * 2)
        val ts = AudioTimestamp()
        var framesRead = 0L
        val gain = config.gain
        while (running) {
            val n = rec.read(buf, 0, samples)
            if (n <= 0) {
                if (n < 0) Log.w(TAG, "AudioRecord.read = $n")
                continue
            }
            // Timestamp do primeiro sample do bloco no relogio BOOTTIME (= elapsedRealtime).
            val ptsNs = if (rec.getTimestamp(ts, AudioTimestamp.TIMEBASE_BOOTTIME) == AudioRecord.SUCCESS) {
                ts.nanoTime + (framesRead - ts.framePosition) * 1_000_000_000L / rate
            } else {
                SystemClock.elapsedRealtimeNanos() - n * 1_000_000_000L / rate
            }
            framesRead += n
            var sumSq = 0.0
            for (i in 0 until n) {
                var v = (buf[i] * gain).toInt()
                if (v > 32767) v = 32767 else if (v < -32768) v = -32768
                sumSq += v.toDouble() * v
                bytes[2 * i] = (v and 0xFF).toByte()
                bytes[2 * i + 1] = ((v shr 8) and 0xFF).toByte()
            }
            val rms = Math.sqrt(sumSq / n) / 32768.0
            levelDb = if (rms > 0) Math.max(-90.0, 20 * Math.log10(rms)) else -90.0
            onChunk(ptsNs / 1000, bytes, n * 2)
        }
    }

    fun stop() {
        running = false
        try { thread?.join(300) } catch (_: InterruptedException) {}
        try { record?.stop() } catch (_: Exception) {}
        try { ns?.release() } catch (_: Exception) {}
        try { record?.release() } catch (_: Exception) {}
        record = null
        thread = null
    }

    companion object {
        private const val TAG = "LensAudio"
    }
}

package com.projectlens.mobile.streaming

import android.os.SystemClock
import android.util.Log
import org.json.JSONObject
import java.io.IOException
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.PriorityBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong

/**
 * Janela de pareamento: codigo de 8 digitos valido por 5 minutos.
 * Apos 3 tentativas erradas o codigo e trocado (limita ataques de forca bruta online).
 */
class PairingState(private val onChanged: () -> Unit) {
    @Volatile var code: String? = null
        private set
    @Volatile var expiresAt = 0L
        private set
    private var failures = 0

    @Synchronized
    fun open() {
        val n = LensCrypto.random.nextInt(100_000_000)
        code = String.format("%08d", n)
        expiresAt = SystemClock.elapsedRealtime() + 5 * 60_000
        failures = 0
        onChanged()
    }

    @Synchronized
    fun close() {
        code = null
        onChanged()
    }

    @Synchronized
    fun current(): String? {
        if (code != null && SystemClock.elapsedRealtime() > expiresAt) {
            code = null
            onChanged()
        }
        return code
    }

    @Synchronized
    fun onFailure() {
        if (code == null) return
        failures++
        if (failures >= 3) open()
    }
}

/** Sessao com um Lens Studio autenticado. Envio em thread propria com fila priorizada. */
class ClientSession(
    private val socket: Socket,
    val channel: SecureChannel,
    private val onEnded: (ClientSession, String) -> Unit
) {
    private class Out(val priority: Int, val seq: Long, val type: Int, val data: ByteArray, val video: Boolean) : Comparable<Out> {
        override fun compareTo(other: Out): Int =
            if (priority != other.priority) priority.compareTo(other.priority) else seq.compareTo(other.seq)
    }

    private val queue = PriorityBlockingQueue<Out>()
    private val seq = AtomicLong()
    private val queuedVideoBytes = AtomicLong()
    @Volatile private var closed = false
    @Volatile private var waitingKeyframe = false

    val bytesSent = AtomicLong()
    val droppedVideo = AtomicLong()
    val peerName get() = channel.peerName
    val peerAddress: String = socket.inetAddress?.hostAddress ?: "?"

    /** Limite de atraso de video na fila (bytes); recalculado pelo controle adaptativo. */
    @Volatile var maxVideoBacklog = 512 * 1024L

    /** Pedido de keyframe ao encoder depois de descartes. */
    var onNeedKeyframe: (() -> Unit)? = null
    var onControl: ((JSONObject) -> Unit)? = null

    private val sender = Thread({ sendLoop() }, "lens-send")
    private val receiver = Thread({ receiveLoop() }, "lens-recv")

    fun start() {
        sender.start()
        receiver.start()
    }

    fun queuedVideo() = queuedVideoBytes.get()

    fun sendControl(o: JSONObject) {
        enqueue(0, LensProtocol.FRAME_CONTROL, o.toString().toByteArray(Charsets.UTF_8), false)
    }

    fun sendAudio(payload: ByteArray) = enqueue(1, LensProtocol.FRAME_AUDIO, payload, false)

    /** @return false se o quadro foi descartado por congestionamento. */
    fun sendVideo(payload: ByteArray, keyframe: Boolean, config: Boolean): Boolean {
        if (config) { enqueue(2, LensProtocol.FRAME_VIDEO, payload, true); return true }
        if (waitingKeyframe && !keyframe) { droppedVideo.incrementAndGet(); return false }
        if (queuedVideoBytes.get() + payload.size > maxVideoBacklog && !keyframe) {
            droppedVideo.incrementAndGet()
            if (!waitingKeyframe) {
                waitingKeyframe = true
                onNeedKeyframe?.invoke()
            }
            return false
        }
        waitingKeyframe = false
        enqueue(2, LensProtocol.FRAME_VIDEO, payload, true)
        return true
    }

    private fun enqueue(priority: Int, type: Int, data: ByteArray, video: Boolean) {
        if (closed) return
        if (video) queuedVideoBytes.addAndGet(data.size.toLong())
        queue.add(Out(priority, seq.incrementAndGet(), type, data, video))
    }

    private fun sendLoop() {
        try { android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_DISPLAY) } catch (_: Throwable) {}
        try {
            while (!closed) {
                val o = queue.poll(200, TimeUnit.MILLISECONDS) ?: continue
                if (o.video) queuedVideoBytes.addAndGet(-o.data.size.toLong())
                channel.send(o.type, o.data)
                bytesSent.addAndGet(o.data.size + 21L)
            }
        } catch (e: Exception) {
            close("envio: ${e.message}")
        }
    }

    private fun receiveLoop() {
        try {
            while (!closed) {
                val f = channel.receive()
                if (f.type == LensProtocol.FRAME_CONTROL) {
                    val o = try { JSONObject(String(f.payload, Charsets.UTF_8)) } catch (e: Exception) { null } ?: continue
                    if (o.optString("type") == "bye") { close("PC desconectou"); return }
                    onControl?.invoke(o)
                }
            }
        } catch (e: IOException) {
            close("conexao perdida: ${e.message}")
        } catch (e: Exception) {
            close("erro: ${e.message}")
        }
    }

    fun close(reason: String) {
        synchronized(this) {
            if (closed) return
            closed = true
        }
        try { socket.close() } catch (_: Exception) {}
        queue.clear()
        Log.i("LensSession", "Sessao encerrada: $reason")
        onEnded(this, reason)
    }
}

/** Servidor TCP do Lens Mobile. Aceita uma sessao por vez; conexoes extras recebem "ocupado". */
class StreamServer(
    private val port: Int,
    private val identity: LocalIdentity,
    private val trust: TrustStore,
    private val pairing: PairingState,
    private val onSession: (ClientSession) -> Unit,
    private val onSessionEnded: (ClientSession, String) -> Unit,
    private val onHandshakeError: (String) -> Unit
) {
    private var server: ServerSocket? = null
    @Volatile private var running = false
    @Volatile var active: ClientSession? = null
        private set

    fun start() {
        val ss = ServerSocket()
        ss.reuseAddress = true
        ss.bind(InetSocketAddress(port))
        server = ss
        running = true
        Thread({ acceptLoop(ss) }, "lens-accept").apply { isDaemon = true; start() }
        Log.i(TAG, "Servidor escutando na porta $port")
    }

    private fun acceptLoop(ss: ServerSocket) {
        while (running) {
            val s = try { ss.accept() } catch (e: IOException) { if (running) Log.w(TAG, "accept", e); break }
            Thread({ handle(s) }, "lens-handshake").start()
        }
    }

    private fun handle(s: Socket) {
        try {
            s.tcpNoDelay = true
            s.keepAlive = true
            s.sendBufferSize = 256 * 1024
            s.soTimeout = 10_000
            if (active != null) {
                SecureChannel.rejectBusy(s.getInputStream(), s.getOutputStream())
                s.close()
                return
            }
            val ch = SecureChannel.serverHandshake(
                s.getInputStream(), s.getOutputStream(), identity, trust,
                pairingCode = { pairing.current() },
                onAuthFailure = { pairing.onFailure() }
            )
            s.soTimeout = 0
            if (ch.newlyPaired) pairing.close()
            val session = ClientSession(s, ch) { sess, reason ->
                if (active === sess) active = null
                onSessionEnded(sess, reason)
            }
            synchronized(this) {
                if (active != null) { s.close(); return }
                active = session
            }
            Log.i(TAG, "Sessao autenticada com ${ch.peerName} (${s.inetAddress.hostAddress})")
            onSession(session)
            session.start()
        } catch (e: HandshakeException) {
            Log.w(TAG, "Handshake recusado: ${e.message}")
            onHandshakeError(e.message ?: "Handshake recusado")
            try { s.close() } catch (_: Exception) {}
        } catch (e: Exception) {
            Log.w(TAG, "Handshake falhou", e)
            try { s.close() } catch (_: Exception) {}
        }
    }

    fun stop() {
        running = false
        try { server?.close() } catch (_: Exception) {}
        active?.close("servico parado")
        active = null
    }

    companion object {
        private const val TAG = "LensServer"
    }
}

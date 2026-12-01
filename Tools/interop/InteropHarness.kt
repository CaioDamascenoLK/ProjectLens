// Harness JVM para testar o nucleo de protocolo do Lens Mobile (os mesmos arquivos .kt do app)
// contra o nucleo C# do Lens Studio. Nao faz parte do APK.
//
// Uso:
//   java -jar interop.jar selftest
//   java -jar interop.jar server <porta> <codigo>
//   java -jar interop.jar client <host> <porta> <codigo>
import com.projectlens.mobile.streaming.*
import java.net.ServerSocket
import java.net.Socket
import java.nio.ByteBuffer
import java.util.concurrent.ConcurrentHashMap

class MemTrust : TrustStore {
    val keys = ConcurrentHashMap<String, ByteArray>()
    override fun keyFor(peerId: String): ByteArray? = keys[peerId]
    override fun save(peerId: String, peerName: String, key: ByteArray) { keys[peerId] = key }
}

fun hex(s: String): ByteArray = ByteArray(s.length / 2) { s.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
fun ByteArray.toHex(): String = joinToString("") { String.format("%02x", it) }

fun check(cond: Boolean, msg: String) { if (!cond) { println("FAIL: $msg"); System.exit(1) } else println("ok: $msg") }

fun selftest() {
    // RFC 5869, caso de teste 1
    val okm = LensCrypto.hkdf(hex("000102030405060708090a0b0c"), ByteArray(22) { 0x0b }, hex("f0f1f2f3f4f5f6f7f8f9"), 42)
    check(okm.toHex() == "3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865", "HKDF RFC5869 #1")
    val k = ByteArray(32) { it.toByte() }
    val a = LensCrypto.FrameCipher(k); val b = LensCrypto.FrameCipher(k)
    for (i in 0 until 3) {
        val msg = "frame $i".toByteArray()
        check(String(b.decrypt(a.encrypt(msg, 0, msg.size))) == "frame $i", "GCM roundtrip $i")
    }
    // Vetor fixo para comparar com C#: chave 00..1f, primeiro frame "lens"
    val c = LensCrypto.FrameCipher(k)
    println("GCMVEC " + c.encrypt("lens".toByteArray(), 0, 4).toHex())
    val keys = LensCrypto.deriveSessionKeys(ByteArray(32) { 1 }, LensCrypto.pairingPsk("1234 5678"), ByteArray(16) { 2 }, ByteArray(16) { 3 }, ByteArray(32) { 4 })
    println("KDFVEC " + keys.clientToServer.toHex() + keys.pairKey.toHex())
}

fun serve(port: Int, code: String) {
    val trust = MemTrust()
    val ss = ServerSocket(port)
    println("READY")
    System.out.flush()
    var failures = 0
    while (true) {
        val s = ss.accept()
        Thread {
            try {
                val ch = SecureChannel.serverHandshake(s.getInputStream(), s.getOutputStream(), LocalIdentity("phone-kt", "Kotlin Phone"), trust, { code }, { failures++ })
                println("HANDSHAKE ok peer=${ch.peerId} paired=${ch.newlyPaired}")
                // Envia um video e um audio sinteticos para validar os parsers do C#.
                val data = ByteBuffer.wrap(byteArrayOf(0, 0, 0, 1, 0x65, 1, 2, 3))
                ch.send(LensProtocol.FRAME_VIDEO, MediaPackets.video(LensProtocol.VIDEO_FLAG_KEYFRAME, 123456789L, data, 8))
                ch.send(LensProtocol.FRAME_AUDIO, MediaPackets.audio(987654321L, 48000, 1, byteArrayOf(1, 2, 3, 4), 4))
                while (true) {
                    val f = ch.receive()
                    ch.send(f.type, f.payload) // eco
                }
            } catch (e: Exception) {
                println("SESSION end: ${e.javaClass.simpleName}: ${e.message}")
            } finally { s.close() }
        }.start()
    }
}

fun client(host: String, port: Int, code: String) {
    val trust = MemTrust()
    Socket(host, port).use { s ->
        val ch = SecureChannel.clientHandshake(s.getInputStream(), s.getOutputStream(), LocalIdentity("studio-kt", "Kotlin Studio"), trust, null, code)
        println("CLIENT paired with ${ch.peerName}")
        ch.send(LensProtocol.FRAME_CONTROL, "{\"type\":\"ping\"}".toByteArray())
        val f = ch.receive()
        println("CLIENT got type=${f.type} ${String(f.payload)}")
    }
    // Retoma com a chave guardada
    Socket(host, port).use { s ->
        val ch = SecureChannel.clientHandshake(s.getInputStream(), s.getOutputStream(), LocalIdentity("studio-kt", "Kotlin Studio"), trust, trust.keys.keys.first(), null)
        ch.send(LensProtocol.FRAME_CONTROL, "{\"type\":\"resume\"}".toByteArray())
        println("CLIENT resumed got " + String(ch.receive().payload))
    }
}

fun main(args: Array<String>) {
    when (args.getOrNull(0)) {
        "selftest" -> selftest()
        "server" -> serve(args[1].toInt(), args[2])
        "client" -> client(args[1], args[2].toInt(), args[3])
        else -> println("uso: selftest | server <porta> <codigo> | client <host> <porta> <codigo>")
    }
}

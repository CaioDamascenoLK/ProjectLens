package com.projectlens.mobile.streaming

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.ConcurrentHashMap
import kotlin.concurrent.thread

/** Testes JVM do nucleo de protocolo (rodam com ./gradlew test, sem aparelho). */
class SecureChannelTest {
    class MemTrust : TrustStore {
        val keys = ConcurrentHashMap<String, ByteArray>()
        override fun keyFor(peerId: String) = keys[peerId]
        override fun save(peerId: String, peerName: String, key: ByteArray) { keys[peerId] = key }
    }

    private fun session(serverTrust: MemTrust, clientTrust: MemTrust, serverCode: String?, clientCode: String?, expected: String?): Pair<SecureChannel?, SecureChannel?> {
        val ss = ServerSocket(0)
        var server: SecureChannel? = null
        val t = thread {
            try {
                val s = ss.accept()
                server = SecureChannel.serverHandshake(s.getInputStream(), s.getOutputStream(), LocalIdentity("phone", "Phone"), serverTrust, { serverCode })
            } catch (e: Exception) { }
        }
        val c = Socket("127.0.0.1", ss.localPort)
        val client = try {
            SecureChannel.clientHandshake(c.getInputStream(), c.getOutputStream(), LocalIdentity("pc", "PC"), clientTrust, expected, clientCode)
        } catch (e: HandshakeException) { null }
        t.join(5000)
        ss.close()
        return server to client
    }

    @Test fun hkdfRfc5869() {
        fun hex(s: String) = ByteArray(s.length / 2) { s.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
        val okm = LensCrypto.hkdf(hex("000102030405060708090a0b0c"), ByteArray(22) { 0x0b }, hex("f0f1f2f3f4f5f6f7f8f9"), 42)
        assertArrayEquals(hex("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865"), okm)
    }

    @Test fun pairThenResume() {
        val st = MemTrust(); val ct = MemTrust()
        val (s1, c1) = session(st, ct, "12345678", "1234 5678", null)
        assertTrue(s1 != null && c1 != null && c1.newlyPaired)
        assertArrayEquals(st.keys["pc"], ct.keys["phone"])
        c1!!.send(LensProtocol.FRAME_CONTROL, "oi".toByteArray())
        assertEquals("oi", String(s1!!.receive().payload))
        val (s2, c2) = session(st, ct, null, null, "phone")
        assertTrue(s2 != null && c2 != null)
        assertFalse(c2!!.newlyPaired)
    }

    @Test fun wrongCodeRejected() {
        val (_, c) = session(MemTrust(), MemTrust(), "12345678", "87654321", null)
        if (c != null) fail("aceitou codigo errado")
    }
}

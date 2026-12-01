package com.projectlens.mobile.streaming

import java.security.KeyFactory
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.spec.ECGenParameterSpec
import java.security.spec.X509EncodedKeySpec
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/** Primitivas criptograficas do protocolo (somente JCA padrao). */
object LensCrypto {
    val random = SecureRandom()

    fun randomBytes(n: Int): ByteArray = ByteArray(n).also { random.nextBytes(it) }

    fun sha256(vararg parts: ByteArray): ByteArray {
        val md = MessageDigest.getInstance("SHA-256")
        for (p in parts) md.update(p)
        return md.digest()
    }

    fun hmac(key: ByteArray, vararg parts: ByteArray): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        for (p in parts) mac.update(p)
        return mac.doFinal()
    }

    /** HKDF-SHA256 (RFC 5869). */
    fun hkdf(salt: ByteArray, ikm: ByteArray, info: ByteArray, length: Int): ByteArray {
        val prk = hmac(salt, ikm)
        val out = ByteArray(length)
        var t = ByteArray(0)
        var pos = 0
        var counter = 1
        while (pos < length) {
            t = hmac(prk, t, info, byteArrayOf(counter.toByte()))
            val n = Math.min(t.size, length - pos)
            System.arraycopy(t, 0, out, pos, n)
            pos += n
            counter++
        }
        return out
    }

    fun constantTimeEquals(a: ByteArray, b: ByteArray): Boolean = MessageDigest.isEqual(a, b)

    fun generateEcdhKeyPair(): KeyPair {
        val kpg = KeyPairGenerator.getInstance("EC")
        kpg.initialize(ECGenParameterSpec("secp256r1"), random)
        return kpg.generateKeyPair()
    }

    /** Segredo ECDH bruto (coordenada X, 32 bytes) com a chave publica do par em SubjectPublicKeyInfo DER. */
    fun ecdh(own: KeyPair, peerSpki: ByteArray): ByteArray {
        val peer = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(peerSpki))
        val ka = KeyAgreement.getInstance("ECDH")
        ka.init(own.private)
        ka.doPhase(peer, true)
        return ka.generateSecret()
    }

    /** PSK derivada do codigo de pareamento (somente digitos). */
    fun pairingPsk(code: String): ByteArray {
        val digits = code.filter { it in '0'..'9' }
        return sha256(("lens-pair:" + digits).toByteArray(Charsets.UTF_8))
    }

    class SessionKeys(
        val clientToServer: ByteArray,
        val serverToClient: ByteArray,
        val clientMac: ByteArray,
        val serverMac: ByteArray,
        val pairKey: ByteArray
    )

    fun deriveSessionKeys(
        ecdhSecret: ByteArray,
        psk: ByteArray,
        clientNonce: ByteArray,
        serverNonce: ByteArray,
        transcriptHash: ByteArray
    ): SessionKeys {
        val salt = clientNonce + serverNonce
        val ikm = ecdhSecret + psk
        val info = "lens v1 keys".toByteArray(Charsets.UTF_8) + transcriptHash
        val okm = hkdf(salt, ikm, info, 160)
        return SessionKeys(
            okm.copyOfRange(0, 32),
            okm.copyOfRange(32, 64),
            okm.copyOfRange(64, 96),
            okm.copyOfRange(96, 128),
            okm.copyOfRange(128, 160)
        )
    }

    /**
     * AES-256-GCM com nonce de 12 bytes = 4 bytes zero + contador de 64 bits big-endian.
     * Cada direcao tem chave propria, entao o par (chave, nonce) nunca se repete.
     */
    class FrameCipher(key: ByteArray) {
        private val keySpec = SecretKeySpec(key, "AES")
        private var counter = 0L

        @Synchronized
        fun encrypt(plain: ByteArray, off: Int, len: Int): ByteArray {
            val c = Cipher.getInstance("AES/GCM/NoPadding")
            c.init(Cipher.ENCRYPT_MODE, keySpec, GCMParameterSpec(128, nextNonce()))
            return c.doFinal(plain, off, len)
        }

        @Synchronized
        fun decrypt(cipherText: ByteArray): ByteArray {
            val c = Cipher.getInstance("AES/GCM/NoPadding")
            c.init(Cipher.DECRYPT_MODE, keySpec, GCMParameterSpec(128, nextNonce()))
            return c.doFinal(cipherText)
        }

        private fun nextNonce(): ByteArray {
            val n = ByteArray(12)
            var v = counter++
            for (i in 11 downTo 4) {
                n[i] = (v and 0xFF).toByte()
                v = v ushr 8
            }
            return n
        }
    }
}

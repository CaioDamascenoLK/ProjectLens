package com.projectlens.mobile.streaming

import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream

/** Armazenamento das chaves de longo prazo dos pares confiaveis. */
interface TrustStore {
    fun keyFor(peerId: String): ByteArray?
    fun save(peerId: String, peerName: String, key: ByteArray)
}

class LocalIdentity(val id: String, val name: String)

class Frame(val type: Int, val payload: ByteArray)

/**
 * Canal autenticado e cifrado sobre um par de streams (TCP).
 *
 * Fio: [u32 BE tamanho][corpo]. Durante o handshake o corpo e texto puro;
 * depois, o corpo e AES-256-GCM( [u8 tipo][payload] ).
 */
class SecureChannel private constructor(
    private val input: DataInputStream,
    private val output: DataOutputStream,
    private val sendCipher: LensCrypto.FrameCipher,
    private val recvCipher: LensCrypto.FrameCipher,
    val peerId: String,
    val peerName: String,
    val newlyPaired: Boolean
) {
    private val sendLock = Any()

    @Throws(IOException::class)
    fun send(type: Int, payload: ByteArray, off: Int = 0, len: Int = payload.size) {
        val plain = ByteArray(1 + len)
        plain[0] = type.toByte()
        System.arraycopy(payload, off, plain, 1, len)
        val enc = sendCipher.encrypt(plain, 0, plain.size)
        synchronized(sendLock) {
            output.writeInt(enc.size)
            output.write(enc)
            output.flush()
        }
    }

    @Throws(IOException::class)
    fun receive(): Frame {
        val body = readRaw(input)
        val plain = try {
            recvCipher.decrypt(body)
        } catch (e: Exception) {
            throw IOException("Falha de autenticacao do frame", e)
        }
        if (plain.isEmpty()) throw IOException("Frame vazio")
        return Frame(plain[0].toInt() and 0xFF, plain.copyOfRange(1, plain.size))
    }

    class Hello(
        val version: Int,
        val mode: Int,
        val nonce: ByteArray,
        val publicKey: ByteArray,
        val id: String,
        val name: String
    ) {
        fun encode(): ByteArray {
            val bos = ByteArrayOutputStream()
            val out = DataOutputStream(bos)
            out.write(LensProtocol.MAGIC)
            out.writeByte(version)
            out.writeByte(mode)
            out.write(nonce)
            writeBlob(out, publicKey)
            writeBlob(out, id.toByteArray(Charsets.UTF_8))
            writeBlob(out, name.toByteArray(Charsets.UTF_8))
            out.flush()
            return bos.toByteArray()
        }

        companion object {
            fun decode(b: ByteArray): Hello {
                val inp = DataInputStream(b.inputStream())
                val magic = ByteArray(4)
                inp.readFully(magic)
                if (!magic.contentEquals(LensProtocol.MAGIC)) throw IOException("Magic invalido")
                val version = inp.readUnsignedByte()
                val mode = inp.readUnsignedByte()
                val nonce = ByteArray(16)
                inp.readFully(nonce)
                val pub = readBlob(inp)
                val id = String(readBlob(inp), Charsets.UTF_8)
                val name = String(readBlob(inp), Charsets.UTF_8)
                return Hello(version, mode, nonce, pub, id, name)
            }

            private fun writeBlob(out: DataOutputStream, b: ByteArray) {
                if (b.size > 0xFFFF) throw IOException("Campo grande demais")
                out.writeShort(b.size)
                out.write(b)
            }

            private fun readBlob(inp: DataInputStream): ByteArray {
                val n = inp.readUnsignedShort()
                val b = ByteArray(n)
                inp.readFully(b)
                return b
            }
        }
    }

    companion object {
        private val CLIENT_LABEL = "client".toByteArray(Charsets.UTF_8)
        private val SERVER_LABEL = "server".toByteArray(Charsets.UTF_8)

        @Throws(IOException::class)
        fun readRaw(input: DataInputStream): ByteArray {
            val len = try {
                input.readInt()
            } catch (e: EOFException) {
                throw IOException("Conexao encerrada", e)
            }
            if (len < 0 || len > LensProtocol.MAX_FRAME) throw IOException("Tamanho de frame invalido: $len")
            val b = ByteArray(len)
            input.readFully(b)
            return b
        }

        private fun writeRaw(output: DataOutputStream, b: ByteArray) {
            output.writeInt(b.size)
            output.write(b)
            output.flush()
        }

        private fun sendError(output: DataOutputStream, code: Int) {
            try {
                writeRaw(output, byteArrayOf(LensProtocol.ERROR_MARKER.toByte(), code.toByte()))
            } catch (ignored: IOException) {
            }
        }

        private fun readAuth(input: DataInputStream): ByteArray {
            val b = readRaw(input)
            if (b.size == 2 && (b[0].toInt() and 0xFF) == LensProtocol.ERROR_MARKER) {
                val code = b[1].toInt() and 0xFF
                throw HandshakeException(code, "Par recusou: " + LensProtocol.errorName(code))
            }
            if (b.size != 33 || (b[0].toInt() and 0xFF) != LensProtocol.AUTH_MARKER) throw IOException("Mensagem de auth invalida")
            return b.copyOfRange(1, 33)
        }

        private fun authMessage(mac: ByteArray): ByteArray {
            val b = ByteArray(33)
            b[0] = LensProtocol.AUTH_MARKER.toByte()
            System.arraycopy(mac, 0, b, 1, 32)
            return b
        }

        /** Le o hello do cliente e responde "ocupado" (ja existe uma sessao ativa). */
        fun rejectBusy(rawIn: InputStream, rawOut: OutputStream) {
            try {
                val input = DataInputStream(rawIn)
                readRaw(input)
                sendError(DataOutputStream(rawOut), LensProtocol.ERR_BUSY)
            } catch (ignored: IOException) {
            }
        }

        /**
         * Handshake do lado servidor (celular).
         * @param pairingCode codigo de pareamento ativo, ou null se a janela de pareamento estiver fechada.
         * @param onAuthFailure chamado quando um cliente erra a prova (para limitar tentativas).
         */
        @Throws(IOException::class)
        fun serverHandshake(
            rawIn: InputStream,
            rawOut: OutputStream,
            identity: LocalIdentity,
            trust: TrustStore,
            pairingCode: () -> String?,
            onAuthFailure: () -> Unit = {}
        ): SecureChannel {
            val input = DataInputStream(rawIn)
            val output = DataOutputStream(rawOut)

            val helloCBytes = readRaw(input)
            val helloC = Hello.decode(helloCBytes)
            if (helloC.version != LensProtocol.VERSION) {
                sendError(output, LensProtocol.ERR_VERSION); throw HandshakeException(LensProtocol.ERR_VERSION, "Versao incompativel")
            }
            val psk: ByteArray = when (helloC.mode) {
                LensProtocol.MODE_RESUME -> trust.keyFor(helloC.id) ?: run {
                    sendError(output, LensProtocol.ERR_UNKNOWN_PEER)
                    throw HandshakeException(LensProtocol.ERR_UNKNOWN_PEER, "Par desconhecido: ${helloC.id}")
                }
                LensProtocol.MODE_PAIR -> {
                    val code = pairingCode() ?: run {
                        sendError(output, LensProtocol.ERR_NOT_PAIRING)
                        throw HandshakeException(LensProtocol.ERR_NOT_PAIRING, "Pareamento nao esta ativo")
                    }
                    LensCrypto.pairingPsk(code)
                }
                else -> {
                    sendError(output, LensProtocol.ERR_VERSION); throw HandshakeException(LensProtocol.ERR_VERSION, "Modo invalido")
                }
            }

            val kp = LensCrypto.generateEcdhKeyPair()
            val helloS = Hello(LensProtocol.VERSION, helloC.mode, LensCrypto.randomBytes(16), kp.public.encoded, identity.id, identity.name)
            val helloSBytes = helloS.encode()
            writeRaw(output, helloSBytes)

            val secret = try {
                LensCrypto.ecdh(kp, helloC.publicKey)
            } catch (e: Exception) {
                throw IOException("Chave publica invalida", e)
            }
            val transcript = LensCrypto.sha256(helloCBytes, helloSBytes)
            val keys = LensCrypto.deriveSessionKeys(secret, psk, helloC.nonce, helloS.nonce, transcript)

            val clientMac = readAuth(input)
            if (!LensCrypto.constantTimeEquals(clientMac, LensCrypto.hmac(keys.clientMac, CLIENT_LABEL))) {
                onAuthFailure()
                sendError(output, LensProtocol.ERR_BAD_AUTH)
                throw HandshakeException(LensProtocol.ERR_BAD_AUTH, "Prova do cliente invalida")
            }
            writeRaw(output, authMessage(LensCrypto.hmac(keys.serverMac, SERVER_LABEL)))

            val paired = helloC.mode == LensProtocol.MODE_PAIR
            if (paired) trust.save(helloC.id, helloC.name, keys.pairKey)
            return SecureChannel(
                input, output,
                LensCrypto.FrameCipher(keys.serverToClient),
                LensCrypto.FrameCipher(keys.clientToServer),
                helloC.id, helloC.name, paired
            )
        }

        /**
         * Handshake do lado cliente. Usado nos testes de interoperabilidade
         * (o cliente de producao e o Lens Studio em C#).
         */
        @Throws(IOException::class)
        fun clientHandshake(
            rawIn: InputStream,
            rawOut: OutputStream,
            identity: LocalIdentity,
            trust: TrustStore,
            expectedPeerId: String?,
            pairingCode: String?
        ): SecureChannel {
            val input = DataInputStream(rawIn)
            val output = DataOutputStream(rawOut)
            val storedKey = if (pairingCode == null && expectedPeerId != null) trust.keyFor(expectedPeerId) else null
            val mode = if (pairingCode != null) LensProtocol.MODE_PAIR else LensProtocol.MODE_RESUME
            if (mode == LensProtocol.MODE_RESUME && storedKey == null) throw IOException("Sem chave para retomar sessao")

            val kp = LensCrypto.generateEcdhKeyPair()
            val helloC = Hello(LensProtocol.VERSION, mode, LensCrypto.randomBytes(16), kp.public.encoded, identity.id, identity.name)
            val helloCBytes = helloC.encode()
            writeRaw(output, helloCBytes)

            val helloSBytes = readRaw(input)
            if (helloSBytes.size == 2 && (helloSBytes[0].toInt() and 0xFF) == LensProtocol.ERROR_MARKER) {
                val code = helloSBytes[1].toInt() and 0xFF
                throw HandshakeException(code, "Par recusou: " + LensProtocol.errorName(code))
            }
            val helloS = Hello.decode(helloSBytes)
            if (expectedPeerId != null && helloS.id != expectedPeerId) throw IOException("Identidade do par inesperada")
            val psk = if (mode == LensProtocol.MODE_PAIR) LensCrypto.pairingPsk(pairingCode!!) else storedKey!!

            val secret = LensCrypto.ecdh(kp, helloS.publicKey)
            val transcript = LensCrypto.sha256(helloCBytes, helloSBytes)
            val keys = LensCrypto.deriveSessionKeys(secret, psk, helloC.nonce, helloS.nonce, transcript)
            writeRaw(output, authMessage(LensCrypto.hmac(keys.clientMac, CLIENT_LABEL)))
            val serverMac = readAuth(input)
            if (!LensCrypto.constantTimeEquals(serverMac, LensCrypto.hmac(keys.serverMac, SERVER_LABEL))) {
                throw HandshakeException(LensProtocol.ERR_BAD_AUTH, "Prova do servidor invalida")
            }
            if (mode == LensProtocol.MODE_PAIR) trust.save(helloS.id, helloS.name, keys.pairKey)
            return SecureChannel(
                input, output,
                LensCrypto.FrameCipher(keys.clientToServer),
                LensCrypto.FrameCipher(keys.serverToClient),
                helloS.id, helloS.name, mode == LensProtocol.MODE_PAIR
            )
        }
    }
}

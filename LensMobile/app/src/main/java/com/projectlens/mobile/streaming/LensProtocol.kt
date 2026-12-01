package com.projectlens.mobile.streaming

/**
 * Constantes do protocolo Lens v1. Este arquivo e o LensCrypto/SecureChannel
 * nao dependem de APIs Android: sao compilados e testados tambem na JVM pura
 * (ver Tools/interop) contra a implementacao C# do Lens Studio.
 *
 * Especificacao completa: Shared/Protocol/PROTOCOL.md
 */
object LensProtocol {
    const val VERSION = 1
    const val DISCOVERY_PORT = 47800
    const val STREAM_PORT = 47801

    /** Tamanho maximo de um frame no fio (bytes). */
    const val MAX_FRAME = 8 * 1024 * 1024

    // Modos do handshake
    const val MODE_PAIR = 1
    const val MODE_RESUME = 2

    // Marcadores do handshake
    const val AUTH_MARKER = 0xA1
    const val ERROR_MARKER = 0xEE

    // Codigos de erro do handshake
    const val ERR_UNKNOWN_PEER = 1
    const val ERR_NOT_PAIRING = 2
    const val ERR_BAD_AUTH = 3
    const val ERR_BUSY = 4
    const val ERR_VERSION = 5

    // Tipos de frame (apos o handshake, dentro do envelope cifrado)
    const val FRAME_CONTROL = 1
    const val FRAME_VIDEO = 2
    const val FRAME_AUDIO = 3

    // Flags do frame de video
    const val VIDEO_FLAG_KEYFRAME = 1
    const val VIDEO_FLAG_CONFIG = 2

    val MAGIC = byteArrayOf('L'.toByte(), 'E'.toByte(), 'N'.toByte(), 'S'.toByte())

    fun errorName(code: Int): String = when (code) {
        ERR_UNKNOWN_PEER -> "unknown_peer"
        ERR_NOT_PAIRING -> "not_pairing"
        ERR_BAD_AUTH -> "bad_auth"
        ERR_BUSY -> "busy"
        ERR_VERSION -> "version"
        else -> "error_$code"
    }
}

class HandshakeException(val code: Int, message: String) : Exception(message)

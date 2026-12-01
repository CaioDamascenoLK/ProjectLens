package com.projectlens.mobile.settings

import android.content.Context
import android.os.Build
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import com.projectlens.mobile.streaming.TrustStore
import org.json.JSONObject
import java.security.KeyStore
import java.util.UUID
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Configuracoes persistentes do Lens Mobile e armazenamento dos PCs confiaveis.
 * As chaves de pareamento sao cifradas com uma chave AES do Android Keystore.
 */
class LensSettings(context: Context) : TrustStore {
    private val prefs = context.getSharedPreferences("lens", Context.MODE_PRIVATE)

    val deviceId: String
        get() = prefs.getString("deviceId", null) ?: UUID.randomUUID().toString().also {
            prefs.edit().putString("deviceId", it).apply()
        }

    var deviceName: String
        get() = prefs.getString("deviceName", null) ?: "${Build.MANUFACTURER} ${Build.MODEL}".trim()
        set(v) = prefs.edit().putString("deviceName", v).apply()

    /** Ultima configuracao de stream (JSON da mensagem "configure"). */
    var lastConfig: String?
        get() = prefs.getString("lastConfig", null)
        set(v) = prefs.edit().putString("lastConfig", v).apply()

    var lastFilters: String?
        get() = prefs.getString("lastFilters", null)
        set(v) = prefs.edit().putString("lastFilters", v).apply()

    var lastControls: String?
        get() = prefs.getString("lastControls", null)
        set(v) = prefs.edit().putString("lastControls", v).apply()

    // ------------------------------------------------------------ PCs confiaveis

    class TrustedStudio(val id: String, val name: String, val pairedAt: Long)

    @Synchronized
    fun trustedStudios(): List<TrustedStudio> {
        val all = JSONObject(prefs.getString("trusted", "{}")!!)
        return all.keys().asSequence().map { id ->
            val o = all.getJSONObject(id)
            TrustedStudio(id, o.optString("name"), o.optLong("pairedAt"))
        }.sortedByDescending { it.pairedAt }.toList()
    }

    @Synchronized
    override fun keyFor(peerId: String): ByteArray? {
        val all = JSONObject(prefs.getString("trusted", "{}")!!)
        val o = all.optJSONObject(peerId) ?: return null
        return try {
            unwrap(Base64.decode(o.getString("key"), Base64.NO_WRAP))
        } catch (e: Exception) {
            null
        }
    }

    @Synchronized
    override fun save(peerId: String, peerName: String, key: ByteArray) {
        val all = JSONObject(prefs.getString("trusted", "{}")!!)
        all.put(peerId, JSONObject()
            .put("name", peerName)
            .put("pairedAt", System.currentTimeMillis())
            .put("key", Base64.encodeToString(wrap(key), Base64.NO_WRAP)))
        prefs.edit().putString("trusted", all.toString()).apply()
    }

    @Synchronized
    fun forget(peerId: String) {
        val all = JSONObject(prefs.getString("trusted", "{}")!!)
        all.remove(peerId)
        prefs.edit().putString("trusted", all.toString()).apply()
    }

    @Synchronized
    fun forgetAll() {
        prefs.edit().putString("trusted", "{}").apply()
    }

    // ------------------------------------------------------------ Keystore

    private fun keystoreKey(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getEntry(KEY_ALIAS, null) as? KeyStore.SecretKeyEntry)?.let { return it.secretKey }
        val gen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        gen.init(
            KeyGenParameterSpec.Builder(KEY_ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build()
        )
        return gen.generateKey()
    }

    private fun wrap(plain: ByteArray): ByteArray {
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.ENCRYPT_MODE, keystoreKey())
        val iv = c.iv
        return byteArrayOf(iv.size.toByte()) + iv + c.doFinal(plain)
    }

    private fun unwrap(blob: ByteArray): ByteArray {
        val ivLen = blob[0].toInt()
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.DECRYPT_MODE, keystoreKey(), GCMParameterSpec(128, blob, 1, ivLen))
        return c.doFinal(blob, 1 + ivLen, blob.size - 1 - ivLen)
    }

    companion object {
        private const val KEY_ALIAS = "lens_trust_wrap"
    }
}

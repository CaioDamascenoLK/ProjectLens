package com.projectlens.mobile.streaming

import android.util.Log
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface

/**
 * Anuncia o Lens Mobile na rede local enviando beacons UDP para o endereco de broadcast
 * de cada interface ativa (Wi-Fi, hotspot e a interface criada pelo USB Tethering).
 */
class BeaconSender(
    private val id: String,
    private val name: String,
    private val model: String,
    private val port: Int
) {
    @Volatile private var running = false
    private var thread: Thread? = null

    fun start() {
        if (running) return
        running = true
        thread = Thread({ loop() }, "lens-beacon").apply { isDaemon = true; start() }
    }

    fun stop() {
        running = false
        thread?.interrupt()
        thread = null
    }

    private fun loop() {
        while (running) {
            try {
                for (target in targets()) {
                    val msg = JSONObject()
                        .put("svc", "lens").put("v", LensProtocol.VERSION)
                        .put("id", id).put("name", name).put("model", model)
                        .put("port", port).put("link", target.link)
                        .toString().toByteArray(Charsets.UTF_8)
                    try {
                        DatagramSocket(null).use { s ->
                            s.reuseAddress = true
                            s.broadcast = true
                            s.bind(InetSocketAddress(target.local, 0))
                            s.send(DatagramPacket(msg, msg.size, target.broadcast, LensProtocol.DISCOVERY_PORT))
                        }
                    } catch (e: Exception) {
                        Log.d(TAG, "Beacon falhou em ${target.iface}: ${e.message}")
                    }
                }
                Thread.sleep(1000)
            } catch (e: InterruptedException) {
                break
            } catch (e: Exception) {
                Log.w(TAG, "Erro no beacon", e)
                try { Thread.sleep(2000) } catch (_: InterruptedException) { break }
            }
        }
    }

    class Target(val iface: String, val link: String, val local: InetAddress, val broadcast: InetAddress)

    companion object {
        private const val TAG = "LensBeacon"

        fun linkType(iface: String): String = when {
            iface.startsWith("rndis") || iface.startsWith("usb") || iface.startsWith("ncm") -> "usb"
            else -> "wifi"
        }

        fun targets(): List<Target> {
            val out = ArrayList<Target>()
            val ifaces = try { NetworkInterface.getNetworkInterfaces() } catch (e: Exception) { null } ?: return out
            for (ni in ifaces) {
                try {
                    if (!ni.isUp || ni.isLoopback) continue
                    // Ignora dados moveis: beacons so fazem sentido em redes locais.
                    if (ni.name.startsWith("rmnet") || ni.name.startsWith("ccmni") || ni.name.startsWith("dummy")) continue
                    for (ia in ni.interfaceAddresses) {
                        val addr = ia.address
                        val bc = ia.broadcast
                        if (addr is Inet4Address && bc != null) out.add(Target(ni.name, linkType(ni.name), addr, bc))
                    }
                } catch (_: Exception) {
                }
            }
            return out
        }

        /** Enderecos IPv4 locais para exibir na tela (conexao manual). */
        fun localAddresses(): List<String> = targets().map { "${it.local.hostAddress} (${if (it.link == "usb") "USB" else it.iface})" }
    }
}

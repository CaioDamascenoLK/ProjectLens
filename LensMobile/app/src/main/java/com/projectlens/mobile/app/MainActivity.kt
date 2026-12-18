package com.projectlens.mobile.app

import android.Manifest
import android.app.Activity
import android.app.AlertDialog
import android.content.ComponentName
import android.content.Intent
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.os.IBinder
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.View
import android.widget.Button
import android.widget.TextView
import com.projectlens.mobile.R
import com.projectlens.mobile.service.LensService

/**
 * Tela do Lens Mobile: preview, status, codigo de pareamento e estatisticas.
 * O consentimento do usuario e explicito: nada e transmitido antes de tocar em "Iniciar"
 * e de o PC estar pareado (ou o usuario abrir a janela de pareamento).
 */
class MainActivity : Activity(), SurfaceHolder.Callback {
    private lateinit var status: TextView
    private lateinit var stats: TextView
    private lateinit var info: TextView
    private lateinit var error: TextView
    private lateinit var pairCode: TextView
    private lateinit var btnStart: Button
    private lateinit var btnPair: Button
    private lateinit var preview: SurfaceView

    private var service: LensService? = null
    private var running = false
    private var surfaceHolder: SurfaceHolder? = null
    private var surfaceW = 0
    private var surfaceH = 0

    private val connection = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName?, binder: IBinder?) {
            val s = (binder as LensService.LocalBinder).service
            service = s
            s.uiListener = { render(it) }
            surfaceHolder?.let { s.setPreviewSurface(it.surface, surfaceW, surfaceH) }
        }

        override fun onServiceDisconnected(name: ComponentName?) {
            service = null
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        status = findViewById(R.id.status)
        stats = findViewById(R.id.stats)
        info = findViewById(R.id.info)
        error = findViewById(R.id.error)
        pairCode = findViewById(R.id.pairCode)
        btnStart = findViewById(R.id.btnStart)
        btnPair = findViewById(R.id.btnPair)
        preview = findViewById(R.id.preview)
        preview.holder.addCallback(this)

        btnStart.setOnClickListener { if (running) stopLens() else startLens() }
        btnPair.setOnClickListener { service?.togglePairing() }
        findViewById<Button>(R.id.btnSwitch).setOnClickListener { service?.switchCamera() }
        findViewById<Button>(R.id.btnDisconnect).setOnClickListener { service?.disconnectClient() }
        findViewById<Button>(R.id.btnForget).setOnClickListener {
            val n = service?.trustedStudios()?.size ?: 0
            AlertDialog.Builder(this)
                .setTitle("Esquecer PCs pareados")
                .setMessage("Remover a confianca em $n computador(es)? Sera preciso parear de novo.")
                .setPositiveButton("Esquecer") { _, _ -> service?.forgetAllStudios() }
                .setNegativeButton("Cancelar", null)
                .show()
        }
        render(LensService.UiState())
    }

    override fun onStart() {
        super.onStart()
        // Liga-se ao servico somente se ele ja estiver rodando (flag 0 = nao cria).
        bindService(Intent(this, LensService::class.java), connection, 0)
    }

    override fun onStop() {
        service?.uiListener = null
        service?.setPreviewSurface(null, 0, 0)
        try { unbindService(connection) } catch (_: Exception) {}
        service = null
        super.onStop()
    }

    /**
     * Pede (uma vez) para o Android nao economizar bateria no Lens Mobile. Sem isso, a
     * Samsung coloca o app "em suspensao" em segundo plano e o FPS cai.
     */
    private fun askBatteryExemption() {
        val pm = getSystemService(android.os.PowerManager::class.java)
        if (pm.isIgnoringBatteryOptimizations(packageName)) return
        val prefs = getSharedPreferences("lens", MODE_PRIVATE)
        if (prefs.getBoolean("askedBattery", false)) return
        prefs.edit().putBoolean("askedBattery", true).apply()
        AlertDialog.Builder(this)
            .setTitle("Manter o FPS em segundo plano")
            .setMessage("Para a camera nao perder FPS com o app minimizado ou a tela apagada, permita que o Lens Mobile rode sem restricao de bateria.")
            .setPositiveButton("Permitir") { _, _ ->
                try {
                    startActivity(Intent(android.provider.Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS)
                        .setData(android.net.Uri.parse("package:$packageName")))
                } catch (_: Exception) {
                    startActivity(Intent(android.provider.Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS))
                }
            }
            .setNegativeButton("Agora nao", null)
            .show()
    }

    private fun startLens() {
        val needed = mutableListOf(Manifest.permission.CAMERA, Manifest.permission.RECORD_AUDIO)
        if (Build.VERSION.SDK_INT >= 33) needed.add(Manifest.permission.POST_NOTIFICATIONS)
        val missing = needed.filter { checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED }
        if (missing.isNotEmpty()) {
            requestPermissions(missing.toTypedArray(), REQ_PERMS)
            return
        }
        startForegroundService(Intent(this, LensService::class.java))
        bindService(Intent(this, LensService::class.java), connection, 0)
        askBatteryExemption()
    }

    private fun stopLens() {
        service?.setPreviewSurface(null, 0, 0)
        service?.uiListener = null
        // Desfaz o bind antes de parar, para o servico poder ser destruido.
        try { unbindService(connection) } catch (_: Exception) {}
        service = null
        startService(Intent(this, LensService::class.java).setAction(LensService.ACTION_STOP))
        render(LensService.UiState())
        // Volta a observar caso o usuario inicie de novo.
        bindService(Intent(this, LensService::class.java), connection, 0)
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode != REQ_PERMS) return
        if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
            startForegroundService(Intent(this, LensService::class.java))
            bindService(Intent(this, LensService::class.java), connection, 0)
        } else {
            error.visibility = View.VISIBLE
            error.text = "A permissao de camera e obrigatoria."
        }
    }

    private fun render(s: LensService.UiState) {
        running = s.running
        btnStart.text = if (s.running) "Parar" else "Iniciar"
        btnPair.text = if (s.pairingCode != null) "Fechar pareamento" else "Parear"
        btnPair.isEnabled = s.running
        status.text = buildString {
            append(s.status)
            s.peer?.let { append(" - ").append(it) }
        }
        stats.text = s.stats
        info.text = buildString {
            if (s.camera.isNotEmpty()) append(s.camera)
            if (s.addresses.isNotEmpty()) {
                if (isNotEmpty()) append('\n')
                append("Enderecos: ").append(s.addresses.joinToString("  "))
            }
        }
        if (s.pairingCode != null) {
            pairCode.visibility = View.VISIBLE
            pairCode.text = "Codigo\n" + s.pairingCode.substring(0, 4) + " " + s.pairingCode.substring(4)
        } else {
            pairCode.visibility = View.GONE
        }
        error.visibility = if (s.error != null) View.VISIBLE else View.GONE
        error.text = s.error ?: ""
    }

    override fun surfaceCreated(holder: SurfaceHolder) {}

    override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) {
        surfaceHolder = holder
        surfaceW = width
        surfaceH = height
        service?.setPreviewSurface(holder.surface, width, height)
    }

    override fun surfaceDestroyed(holder: SurfaceHolder) {
        surfaceHolder = null
        service?.setPreviewSurface(null, 0, 0)
    }

    companion object {
        private const val REQ_PERMS = 10
    }
}

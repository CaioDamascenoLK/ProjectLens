package com.projectlens.mobile.service

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.net.wifi.WifiManager
import android.os.Binder
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.PowerManager
import android.os.SystemClock
import android.util.Log
import android.view.Surface
import com.projectlens.mobile.R
import com.projectlens.mobile.app.MainActivity
import com.projectlens.mobile.audio.AudioCapture
import com.projectlens.mobile.audio.AudioConfig
import com.projectlens.mobile.camera.CameraCapabilities
import com.projectlens.mobile.camera.CameraController
import com.projectlens.mobile.camera.CameraInfo
import com.projectlens.mobile.encoder.VideoEncoder
import com.projectlens.mobile.processing.FilterParams
import com.projectlens.mobile.processing.GlPipeline
import com.projectlens.mobile.settings.LensSettings
import com.projectlens.mobile.streaming.BeaconSender
import com.projectlens.mobile.streaming.ClientSession
import com.projectlens.mobile.streaming.LensProtocol
import com.projectlens.mobile.streaming.LocalIdentity
import com.projectlens.mobile.streaming.MediaPackets
import com.projectlens.mobile.streaming.PairingState
import com.projectlens.mobile.streaming.StreamServer
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject
import java.util.concurrent.Executors

/** Configuracao de captura/codificacao pedida pelo Lens Studio. */
data class StreamConfig(
    val cameraId: String = "0",
    val width: Int = 1920,
    val height: Int = 1080,
    val fps: Int = 30,
    val bitrate: Int = 8_000_000,
    val adaptive: Boolean = true
) {
    fun toJson(): JSONObject = JSONObject().put("cameraId", cameraId).put("width", width).put("height", height)
        .put("fps", fps).put("bitrate", bitrate).put("adaptive", adaptive).put("codec", "h264")

    companion object {
        fun fromJson(o: JSONObject, base: StreamConfig) = StreamConfig(
            cameraId = o.optString("cameraId", base.cameraId),
            width = o.optInt("width", base.width),
            height = o.optInt("height", base.height),
            fps = o.optInt("fps", base.fps).coerceIn(5, 240),
            bitrate = o.optInt("bitrate", base.bitrate).coerceIn(300_000, 80_000_000),
            adaptive = o.optBoolean("adaptive", base.adaptive)
        )
    }
}

/**
 * Servico em primeiro plano que orquestra camera, GPU, encoder, audio e rede.
 * Todas as mudancas de estado rodam em um dispatcher de thread unica (sem corridas).
 */
class LensService : Service() {

    data class UiState(
        val running: Boolean = false,
        val status: String = "Parado",
        val peer: String? = null,
        val pairingCode: String? = null,
        val streaming: Boolean = false,
        val stats: String = "",
        val camera: String = "",
        val addresses: List<String> = emptyList(),
        val error: String? = null
    )

    inner class LocalBinder : Binder() {
        val service: LensService get() = this@LensService
    }

    private val binder = LocalBinder()
    private val main = Handler(Looper.getMainLooper())
    private val dispatcher = Executors.newSingleThreadExecutor { Thread(it, "lens-control") }.asCoroutineDispatcher()
    private val scope = CoroutineScope(SupervisorJob() + dispatcher)

    private lateinit var settings: LensSettings
    private lateinit var pairing: PairingState
    private var cameras: List<CameraInfo> = emptyList()
    @Volatile private var gl: GlPipeline? = null
    @Volatile private var pendingPreview: Triple<Surface, Int, Int>? = null
    private var camera: CameraController? = null
    private var encoder: VideoEncoder? = null
    private var audio: AudioCapture? = null
    private var server: StreamServer? = null
    private var beacon: BeaconSender? = null
    @Volatile private var session: ClientSession? = null
    private var wakeLock: PowerManager.WakeLock? = null
    private var wifiLock: WifiManager.WifiLock? = null

    private var config = StreamConfig()
    private var filters = FilterParams()
    private var audioConfig = AudioConfig()
    @Volatile private var streaming = false
    @Volatile private var lastCodecConfig: ByteArray? = null
    private var currentBitrate = 0
    private var goodSeconds = 0
    private var started = false

    var uiListener: ((UiState) -> Unit)? = null
        set(v) { field = v; publishUi() }
    @Volatile private var ui = UiState()

    override fun onBind(intent: Intent?): IBinder = binder

    override fun onCreate() {
        super.onCreate()
        settings = LensSettings(this)
        pairing = PairingState { scope.launch { publishUi() } }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            stopSelf()
            return START_NOT_STICKY
        }
        goForeground()
        if (!started) {
            started = true
            scope.launch { initialize() }
        }
        return START_NOT_STICKY
    }

    // ------------------------------------------------------------------ inicializacao

    private fun goForeground() {
        val nm = getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(NotificationChannel(CHANNEL, "Lens Mobile", NotificationManager.IMPORTANCE_LOW))
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val stop = PendingIntent.getService(this, 1, Intent(this, LensService::class.java).setAction(ACTION_STOP), PendingIntent.FLAG_IMMUTABLE)
        val n = Notification.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_lens)
            .setContentTitle("Lens Mobile ativo")
            .setContentText(ui.status)
            .setContentIntent(open)
            .setOngoing(true)
            .addAction(Notification.Action.Builder(null, "Parar", stop).build())
            .build()
        if (Build.VERSION.SDK_INT >= 30) {
            var type = ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA
            if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) {
                type = type or ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
            }
            startForeground(NOTIF_ID, n, type)
        } else {
            startForeground(NOTIF_ID, n)
        }
    }

    private suspend fun initialize() {
        try {
            cameras = CameraCapabilities.query(this)
            if (cameras.isEmpty()) throw IllegalStateException("Nenhuma camera utilizavel encontrada")
            settings.lastConfig?.let { config = StreamConfig.fromJson(JSONObject(it), config) }
            settings.lastFilters?.let { filters = FilterParams.fromJson(JSONObject(it)) }
            if (cameras.none { it.id == config.cameraId }) config = config.copy(cameraId = (cameras.firstOrNull { it.facing == "back" } ?: cameras.first()).id)

            val pipeline = GlPipeline()
            pipeline.start()
            pipeline.params = filters
            pipeline.onGeometryChanged = {
                scope.launch {
                    if (streaming) startEncoder() else sendState()
                    val (w, h) = outputSize()
                    update(camera = "${cameraInfo().label} ${w}x$h@${config.fps}")
                }
            }
            gl = pipeline
            pendingPreview?.let { (surf, w, h) -> pipeline.setPreviewSurface(surf, w, h) }
            camera = CameraController(this).also { c ->
                settings.lastControls?.let { c.controls.merge(JSONObject(it)) }
                c.onError = { msg -> scope.launch { onCameraError(msg) } }
            }
            openCamera()

            val identity = LocalIdentity(settings.deviceId, settings.deviceName)
            server = StreamServer(
                LensProtocol.STREAM_PORT, identity, settings, pairing,
                onSession = { s -> scope.launch { onSessionStarted(s) } },
                onSessionEnded = { s, reason -> scope.launch { onSessionEnded(s, reason) } },
                onHandshakeError = { msg -> scope.launch { update(error = msg) } }
            ).also { it.start() }
            beacon = BeaconSender(identity.id, identity.name, Build.MODEL, LensProtocol.STREAM_PORT).also { it.start() }
            acquireLocks()
            update(status = "Aguardando o Lens Studio", error = null)
            scope.launch { statsLoop() }
            // Primeiro uso: abre a janela de pareamento automaticamente.
            if (settings.trustedStudios().isEmpty()) pairing.open()
        } catch (e: Exception) {
            Log.e(TAG, "Falha ao iniciar", e)
            update(status = "Erro", error = e.message)
        }
    }

    private fun acquireLocks() {
        val pm = getSystemService(Context.POWER_SERVICE) as PowerManager
        wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "lens:stream").apply { acquire() }
        val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
        @Suppress("DEPRECATION")
        val mode = if (Build.VERSION.SDK_INT >= 29) WifiManager.WIFI_MODE_FULL_LOW_LATENCY else WifiManager.WIFI_MODE_FULL_HIGH_PERF
        wifiLock = wm.createWifiLock(mode, "lens:wifi").apply { acquire() }
    }

    // ------------------------------------------------------------------ camera / encoder

    private fun cameraInfo(): CameraInfo = cameras.firstOrNull { it.id == config.cameraId } ?: cameras.first()

    private suspend fun openCamera() {
        val info = cameraInfo()
        val size = info.bestSize(config.width, config.height)
        config = config.copy(cameraId = info.id, width = size.width, height = size.height)
        val pipeline = gl ?: return
        pipeline.setCameraBufferSize(size.width, size.height)
        pipeline.timestampRealtime = info.timestampRealtime
        // Palpite inicial (corrigido no primeiro quadro pela matriz real da SurfaceTexture).
        pipeline.contentSwapped = info.sensorOrientation % 180 != 0
        camera?.open(info, pipeline.cameraSurface, config.fps)
        val (ow, oh) = outputSize()
        update(camera = "${info.label} ${ow}x$oh@${config.fps}")
    }

    /** Tamanho do video codificado: segue o giro do buffer da camera e o giro escolhido no Studio. */
    private fun outputSize(): Pair<Int, Int> {
        val swap = (filters.rotation == 90 || filters.rotation == 270) != (gl?.contentSwapped == true)
        return if (swap) config.height to config.width else config.width to config.height
    }

    private fun startEncoder() {
        stopEncoder()
        val (w, h) = outputSize()
        currentBitrate = config.bitrate
        val enc = VideoEncoder(w, h, config.fps, currentBitrate) { flags, pts, buf, size ->
            val packet = MediaPackets.video(flags, pts, buf, size)
            val isConfig = flags and LensProtocol.VIDEO_FLAG_CONFIG != 0
            if (isConfig) lastCodecConfig = packet
            session?.sendVideo(packet, flags and LensProtocol.VIDEO_FLAG_KEYFRAME != 0, isConfig)
        }
        encoder = enc
        gl?.setEncoderSurface(enc.inputSurface, w, h)
        streaming = true
        sendState()
    }

    private fun stopEncoder() {
        gl?.setEncoderSurface(null, 0, 0)
        encoder?.release()
        encoder = null
        lastCodecConfig = null
        streaming = false
    }

    private suspend fun reconfigure(newConfig: StreamConfig) {
        val wasStreaming = streaming
        val cameraChanged = newConfig.cameraId != config.cameraId || newConfig.width != config.width ||
            newConfig.height != config.height || newConfig.fps != config.fps
        if (cameraChanged) {
            stopEncoder()
            camera?.close()
            config = newConfig
            openCamera()
            if (wasStreaming) startEncoder()
        } else {
            config = newConfig
            if (config.bitrate != currentBitrate) {
                currentBitrate = config.bitrate
                encoder?.setBitrate(currentBitrate)
            }
        }
        settings.lastConfig = config.toJson().toString()
        sendState()
    }

    private suspend fun onCameraError(msg: String) {
        update(error = msg)
        session?.sendControl(JSONObject().put("type", "error").put("message", msg))
        delay(2000)
        try {
            val wasStreaming = streaming
            stopEncoder()
            openCamera()
            if (wasStreaming) startEncoder()
        } catch (e: Exception) {
            update(error = "Nao foi possivel reabrir a camera: ${e.message}")
        }
    }

    // ------------------------------------------------------------------ audio

    private fun applyAudio() {
        audio?.stop()
        audio = null
        val s = session ?: return
        if (!audioConfig.enabled) return
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
            s.sendControl(JSONObject().put("type", "error").put("message", "Permissao de microfone negada no celular"))
            return
        }
        try {
            val cfg = audioConfig
            audio = AudioCapture(cfg) { pts, pcm, size ->
                session?.sendAudio(MediaPackets.audio(pts, cfg.sampleRate, 1, pcm, size))
            }.also { it.start() }
        } catch (e: Exception) {
            s.sendControl(JSONObject().put("type", "error").put("message", "Audio: ${e.message}"))
        }
    }

    // ------------------------------------------------------------------ sessao

    private fun onSessionStarted(s: ClientSession) {
        session = s
        s.onNeedKeyframe = { encoder?.requestKeyframe() }
        s.onControl = { msg -> scope.launch { handleControl(s, msg) } }
        update(status = "Conectado", peer = "${s.peerName} (${s.peerAddress})", error = null)
        sendCaps(s)
        sendState()
    }

    private fun onSessionEnded(s: ClientSession, reason: String) {
        if (session !== s) return
        session = null
        stopEncoder()
        audio?.stop(); audio = null
        update(status = "Aguardando o Lens Studio", peer = null, error = if (reason.startsWith("PC")) null else reason)
    }

    private suspend fun handleControl(s: ClientSession, m: JSONObject) {
        try {
            when (m.optString("type")) {
                "ping" -> s.sendControl(JSONObject().put("type", "pong").put("t", m.optLong("t")).put("phoneUs", SystemClock.elapsedRealtimeNanos() / 1000))
                "getCaps" -> sendCaps(s)
                "configure" -> reconfigure(StreamConfig.fromJson(m, config))
                "start" -> { if (!streaming) startEncoder(); lastCodecConfig?.let { s.sendVideo(it, false, true) }; encoder?.requestKeyframe() }
                "stop" -> { stopEncoder(); sendState() }
                "keyframe" -> encoder?.requestKeyframe()
                "control" -> {
                    val cam = camera ?: return
                    val values = m.optJSONObject("values") ?: return
                    cam.controls.merge(values)
                    cam.applyControls()
                    if (values.optBoolean("triggerAf", false)) cam.triggerAutoFocus()
                    settings.lastControls = cam.controls.toJson().toString()
                    sendState()
                }
                "filters" -> {
                    val old = filters
                    filters = FilterParams.fromJson(m)
                    gl?.params = filters
                    settings.lastFilters = m.toString()
                    // Rotacao de 90/270 troca largura e altura do video: recria o encoder.
                    val dimsChanged = (old.rotation % 180) != (filters.rotation % 180)
                    if (dimsChanged && streaming) startEncoder() else sendState()
                }
                "audio" -> {
                    audioConfig = AudioConfig.fromJson(m)
                    applyAudio()
                    sendState()
                }
                else -> Log.d(TAG, "Mensagem ignorada: ${m.optString("type")}")
            }
        } catch (e: Exception) {
            Log.e(TAG, "Erro ao tratar ${m.optString("type")}", e)
            s.sendControl(JSONObject().put("type", "error").put("message", "${m.optString("type")}: ${e.message}"))
        }
    }

    private fun sendCaps(s: ClientSession) {
        val cams = JSONArray()
        for (c in cameras) {
            val j = c.toJson()
            // Perfis padrao que a camera E o encoder suportam de fato.
            val profiles = JSONArray()
            for ((w, h) in STANDARD_SIZES) {
                if (c.sizes.none { it.width == w && it.height == h }) continue
                val fpsList = JSONArray()
                for (f in intArrayOf(24, 30, 60)) {
                    if (c.supportsFps(f) && VideoEncoder.isSupported(w, h, f)) fpsList.put(f)
                }
                if (fpsList.length() > 0) profiles.put(JSONObject().put("width", w).put("height", h).put("fps", fpsList))
            }
            j.put("profiles", profiles)
            cams.put(j)
        }
        s.sendControl(JSONObject()
            .put("type", "caps")
            .put("device", JSONObject()
                .put("name", settings.deviceName).put("model", Build.MODEL).put("manufacturer", Build.MANUFACTURER)
                .put("android", Build.VERSION.RELEASE).put("sdk", Build.VERSION.SDK_INT))
            .put("cameras", cams)
            .put("codecs", JSONArray().put("h264"))
            .put("audioSources", JSONArray(AudioConfig.SOURCES))
            .put("sampleRates", JSONArray(AudioConfig.SUPPORTED_RATES)))
    }

    private fun sendState() {
        val s = session ?: return
        val (w, h) = outputSize()
        s.sendControl(JSONObject()
            .put("type", "state")
            .put("streaming", streaming)
            .put("config", config.toJson().put("outputWidth", w).put("outputHeight", h).put("encoder", encoder?.codecName ?: JSONObject.NULL))
            .put("controls", camera?.controls?.toJson() ?: JSONObject())
            .put("filters", filters.raw)
            .put("audio", audioConfig.toJson()))
    }

    // ------------------------------------------------------------------ estatisticas e bitrate adaptativo

    private suspend fun statsLoop() {
        var lastBytes = 0L
        var lastFrames = 0L
        var lastDropped = 0L
        var lastSession: ClientSession? = null
        while (scope.isActive) {
            delay(1000)
            val s = session
            if (s !== lastSession) { lastSession = s; lastBytes = 0; lastDropped = 0 }
            val enc = encoder
            val frames = enc?.encodedFrames ?: 0L
            val bytes = s?.bytesSent?.get() ?: 0L
            val dropped = s?.droppedVideo?.get() ?: 0L
            val fps = if (frames >= lastFrames) frames - lastFrames else frames
            val bps = (bytes - lastBytes) * 8
            val droppedNow = dropped - lastDropped
            lastBytes = bytes; lastFrames = frames; lastDropped = dropped

            if (s != null && enc != null) {
                // Controle adaptativo: reduz rapido quando ha descarte/fila, sobe devagar quando estavel.
                if (config.adaptive) {
                    val congested = droppedNow > 0 || s.queuedVideo() > s.maxVideoBacklog / 2
                    if (congested) {
                        goodSeconds = 0
                        currentBitrate = Math.max(MIN_BITRATE, (currentBitrate * 0.7).toInt())
                        enc.setBitrate(currentBitrate)
                    } else if (++goodSeconds >= 4 && currentBitrate < config.bitrate) {
                        currentBitrate = Math.min(config.bitrate, (currentBitrate * 1.15).toInt())
                        enc.setBitrate(currentBitrate)
                    }
                }
                s.maxVideoBacklog = Math.max(256 * 1024L, currentBitrate / 8L * 35 / 100)
            }

            val pm = getSystemService(Context.POWER_SERVICE) as PowerManager
            val thermal = if (Build.VERSION.SDK_INT >= 29) pm.currentThermalStatus else -1
            if (s != null) s.sendControl(JSONObject()
                .put("type", "stats")
                .put("fps", fps)
                .put("bitrate", bps)
                .put("targetBitrate", config.bitrate)
                .put("currentBitrate", currentBitrate)
                .put("dropped", droppedNow)
                .put("queueBytes", s.queuedVideo())
                .put("audioLevel", audio?.levelDb ?: JSONObject.NULL)
                .put("thermal", thermal))
            val (w, h) = outputSize()
            update(
                stats = if (streaming) "${w}x$h  $fps fps  ${bps / 1000} kbps  alvo ${currentBitrate / 1000} kbps  descartes $droppedNow"
                else "Preview ativo, sem transmissao",
                addresses = BeaconSender.localAddresses()
            )
        }
    }

    // ------------------------------------------------------------------ API para a Activity

    /** Sincrono: a superficie precisa ser solta antes de surfaceDestroyed retornar. */
    fun setPreviewSurface(surface: Surface?, w: Int, h: Int) {
        pendingPreview = if (surface != null) Triple(surface, w, h) else null
        try { gl?.setPreviewSurface(surface, w, h) } catch (e: Exception) { Log.w(TAG, "preview", e) }
    }

    fun togglePairing() {
        if (pairing.current() == null) pairing.open() else pairing.close()
    }

    fun switchCamera() = scope.launch {
        if (cameras.size < 2) return@launch
        val idx = cameras.indexOfFirst { it.id == config.cameraId }
        reconfigure(config.copy(cameraId = cameras[(idx + 1) % cameras.size].id))
    }

    fun disconnectClient() {
        session?.close("Encerrado no celular")
    }

    fun trustedStudios() = settings.trustedStudios()

    fun forgetAllStudios() {
        settings.forgetAll()
        session?.close("Confianca revogada")
    }

    private fun update(
        status: String? = null, peer: String? = ui.peer, stats: String? = null, camera: String? = null,
        addresses: List<String>? = null, error: String? = ui.error
    ) {
        ui = ui.copy(
            running = true,
            status = status ?: ui.status,
            peer = peer,
            pairingCode = pairing.current(),
            streaming = streaming,
            stats = stats ?: ui.stats,
            camera = camera ?: ui.camera,
            addresses = addresses ?: ui.addresses,
            error = error
        )
        publishUi()
    }

    private fun publishUi() {
        val state = ui.copy(pairingCode = if (::pairing.isInitialized) pairing.current() else null)
        val l = uiListener ?: return
        main.post { l(state) }
    }

    override fun onDestroy() {
        val job = scope.launch {
            beacon?.stop()
            server?.stop()
            audio?.stop()
            stopEncoder()
            camera?.release()
            gl?.release()
        }
        // Aguarda a liberacao ordenada (camera antes da SurfaceTexture) por ate 2 s.
        val deadline = SystemClock.elapsedRealtime() + 2000
        while (!job.isCompleted && SystemClock.elapsedRealtime() < deadline) Thread.sleep(10)
        scope.cancel()
        dispatcher.close()
        try { wakeLock?.release() } catch (_: Exception) {}
        try { wifiLock?.release() } catch (_: Exception) {}
        ui = UiState()
        publishUi()
        super.onDestroy()
    }

    companion object {
        private const val TAG = "LensService"
        private const val CHANNEL = "lens"
        private const val NOTIF_ID = 1
        private const val MIN_BITRATE = 500_000
        const val ACTION_STOP = "com.projectlens.mobile.STOP"
        val STANDARD_SIZES = listOf(640 to 480, 1280 to 720, 1920 to 1080, 2560 to 1440, 3840 to 2160)
    }
}

package com.projectlens.mobile.camera

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Rect
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CameraMetadata
import android.hardware.camera2.CaptureRequest
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.util.Log
import android.util.Range
import android.view.Surface
import kotlinx.coroutines.suspendCancellableCoroutine
import org.json.JSONObject
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

/** Controles manuais/automaticos aplicados ao CaptureRequest. */
data class CameraControls(
    var zoom: Float = 1f,
    var afMode: String = "continuous",   // continuous | auto | manual
    var focusDistance: Float = 0f,       // dioptrias (0 = infinito)
    var aeMode: String = "auto",         // auto | manual
    var iso: Int = 100,
    var exposureNs: Long = 16_666_666L,
    var evIndex: Int = 0,
    var awbMode: String = "auto",
    var stabilization: Boolean = false,
    var ois: Boolean = true,
    var torch: Boolean = false,
    var noiseReduction: String = "fast"
) {
    fun toJson(): JSONObject = JSONObject()
        .put("zoom", zoom.toDouble())
        .put("afMode", afMode)
        .put("focusDistance", focusDistance.toDouble())
        .put("aeMode", aeMode)
        .put("iso", iso)
        .put("exposureNs", exposureNs)
        .put("evIndex", evIndex)
        .put("awbMode", awbMode)
        .put("stabilization", stabilization)
        .put("ois", ois)
        .put("torch", torch)
        .put("noiseReduction", noiseReduction)

    /** Aplica somente as chaves presentes em [o] (atualizacao parcial). */
    fun merge(o: JSONObject) {
        if (o.has("zoom")) zoom = o.getDouble("zoom").toFloat()
        if (o.has("afMode")) afMode = o.getString("afMode")
        if (o.has("focusDistance")) focusDistance = o.getDouble("focusDistance").toFloat()
        if (o.has("aeMode")) aeMode = o.getString("aeMode")
        if (o.has("iso")) iso = o.getInt("iso")
        if (o.has("exposureNs")) exposureNs = o.getLong("exposureNs")
        if (o.has("evIndex")) evIndex = o.getInt("evIndex")
        if (o.has("awbMode")) awbMode = o.getString("awbMode")
        if (o.has("stabilization")) stabilization = o.getBoolean("stabilization")
        if (o.has("ois")) ois = o.getBoolean("ois")
        if (o.has("torch")) torch = o.getBoolean("torch")
        if (o.has("noiseReduction")) noiseReduction = o.getString("noiseReduction")
    }

    /** Ajusta os valores aos limites reais da camera. */
    fun clampTo(info: CameraInfo) {
        zoom = zoom.coerceIn(info.zoomRange.lower, info.zoomRange.upper)
        if (afMode !in info.afModes) afMode = info.afModes.firstOrNull() ?: "manual"
        if (info.minFocusDistance <= 0f) afMode = if ("continuous" in info.afModes) "continuous" else afMode
        focusDistance = focusDistance.coerceIn(0f, Math.max(0f, info.minFocusDistance))
        if (!info.manualSensor) aeMode = "auto"
        info.isoRange?.let { iso = iso.coerceIn(it.lower, it.upper) }
        info.exposureRange?.let { exposureNs = exposureNs.coerceIn(it.lower, it.upper) }
        evIndex = evIndex.coerceIn(info.evRange.lower, info.evRange.upper)
        if (awbMode !in info.awbModes) awbMode = "auto"
        if (!info.videoStabilization) stabilization = false
        if (!info.ois) ois = false
        if (!info.flash) torch = false
        if (noiseReduction !in info.noiseReductionModes) noiseReduction = info.noiseReductionModes.firstOrNull() ?: "off"
    }
}

/**
 * Wrapper da Camera2: abre a camera, cria a sessao com a Surface de entrada do
 * pipeline GL e aplica controles no repeating request.
 */
class CameraController(context: Context) {
    private val manager = context.getSystemService(Context.CAMERA_SERVICE) as CameraManager
    private val thread = HandlerThread("lens-camera", android.os.Process.THREAD_PRIORITY_DISPLAY).apply { start() }
    private val handler = Handler(thread.looper)

    private var device: CameraDevice? = null
    private var session: CameraCaptureSession? = null
    private var builder: CaptureRequest.Builder? = null

    var info: CameraInfo? = null
        private set
    var fpsRange: Range<Int> = Range(30, 30)
        private set
    val controls = CameraControls()

    /** Chamado quando a camera e desconectada ou falha (ex.: outro app tomou a camera). */
    var onError: ((String) -> Unit)? = null

    @SuppressLint("MissingPermission")
    suspend fun open(cameraInfo: CameraInfo, target: Surface, fps: Int) {
        close()
        info = cameraInfo
        fpsRange = cameraInfo.bestFpsRange(fps)
        val dev = suspendCancellableCoroutine<CameraDevice> { cont ->
            manager.openCamera(cameraInfo.id, object : CameraDevice.StateCallback() {
                override fun onOpened(camera: CameraDevice) {
                    if (cont.isActive) cont.resume(camera) else camera.close()
                }

                override fun onDisconnected(camera: CameraDevice) {
                    camera.close()
                    if (cont.isActive) cont.resumeWithException(IllegalStateException("Camera desconectada"))
                    else onError?.invoke("Camera desconectada (outro app pode estar usando)")
                }

                override fun onError(camera: CameraDevice, error: Int) {
                    camera.close()
                    val msg = "Erro da camera ($error)"
                    if (cont.isActive) cont.resumeWithException(IllegalStateException(msg)) else onError?.invoke(msg)
                }
            }, handler)
        }
        device = dev

        @Suppress("DEPRECATION")
        val sess = suspendCancellableCoroutine<CameraCaptureSession> { cont ->
            dev.createCaptureSession(listOf(target), object : CameraCaptureSession.StateCallback() {
                override fun onConfigured(s: CameraCaptureSession) {
                    if (cont.isActive) cont.resume(s)
                }

                override fun onConfigureFailed(s: CameraCaptureSession) {
                    if (cont.isActive) cont.resumeWithException(IllegalStateException("Falha ao configurar sessao da camera"))
                }
            }, handler)
        }
        session = sess
        builder = dev.createCaptureRequest(CameraDevice.TEMPLATE_RECORD).apply { addTarget(target) }
        controls.clampTo(cameraInfo)
        applyControls()
    }

    /** Reaplica [controls] no repeating request. */
    fun applyControls() {
        val b = builder ?: return
        val s = session ?: return
        val ci = info ?: return
        controls.clampTo(ci)
        val c = controls

        b.set(CaptureRequest.CONTROL_MODE, CameraMetadata.CONTROL_MODE_AUTO)
        b.set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, fpsRange)

        // Zoom
        if (ci.usesZoomRatio && Build.VERSION.SDK_INT >= 30) {
            b.set(CaptureRequest.CONTROL_ZOOM_RATIO, c.zoom)
        } else {
            ci.activeArray?.let { a ->
                val w = (a.width() / c.zoom).toInt()
                val h = (a.height() / c.zoom).toInt()
                val l = a.left + (a.width() - w) / 2
                val t = a.top + (a.height() - h) / 2
                b.set(CaptureRequest.SCALER_CROP_REGION, Rect(l, t, l + w, t + h))
            }
        }

        // Foco
        when (c.afMode) {
            "manual" -> {
                b.set(CaptureRequest.CONTROL_AF_MODE, CameraMetadata.CONTROL_AF_MODE_OFF)
                b.set(CaptureRequest.LENS_FOCUS_DISTANCE, c.focusDistance)
            }
            "auto" -> b.set(CaptureRequest.CONTROL_AF_MODE, CameraMetadata.CONTROL_AF_MODE_AUTO)
            else -> b.set(CaptureRequest.CONTROL_AF_MODE, CameraMetadata.CONTROL_AF_MODE_CONTINUOUS_VIDEO)
        }

        // Exposicao
        if (c.aeMode == "manual" && ci.manualSensor) {
            val frameNs = 1_000_000_000L / Math.max(1, fpsRange.upper)
            b.set(CaptureRequest.CONTROL_AE_MODE, CameraMetadata.CONTROL_AE_MODE_OFF)
            b.set(CaptureRequest.SENSOR_SENSITIVITY, c.iso)
            b.set(CaptureRequest.SENSOR_EXPOSURE_TIME, Math.min(c.exposureNs, frameNs))
            b.set(CaptureRequest.SENSOR_FRAME_DURATION, frameNs)
        } else {
            b.set(CaptureRequest.CONTROL_AE_MODE, CameraMetadata.CONTROL_AE_MODE_ON)
            b.set(CaptureRequest.CONTROL_AE_EXPOSURE_COMPENSATION, c.evIndex)
        }

        // Balanco de branco
        b.set(CaptureRequest.CONTROL_AWB_MODE, CameraCapabilities.awbMode(c.awbMode))

        // Estabilizacao
        if (ci.videoStabilization) {
            b.set(
                CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE,
                if (c.stabilization) CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON else CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_OFF
            )
        }
        if (ci.ois) {
            b.set(
                CaptureRequest.LENS_OPTICAL_STABILIZATION_MODE,
                if (c.ois) CameraMetadata.LENS_OPTICAL_STABILIZATION_MODE_ON else CameraMetadata.LENS_OPTICAL_STABILIZATION_MODE_OFF
            )
        }

        // Lanterna (requer AE ligado; em AE manual o flash em modo torch ainda funciona na maioria dos HALs)
        if (ci.flash) {
            b.set(CaptureRequest.FLASH_MODE, if (c.torch) CameraMetadata.FLASH_MODE_TORCH else CameraMetadata.FLASH_MODE_OFF)
        }

        // Reducao de ruido do ISP
        if (ci.noiseReductionModes.isNotEmpty()) {
            b.set(CaptureRequest.NOISE_REDUCTION_MODE, when (c.noiseReduction) {
                "off" -> CameraMetadata.NOISE_REDUCTION_MODE_OFF
                "high_quality" -> CameraMetadata.NOISE_REDUCTION_MODE_HIGH_QUALITY
                else -> CameraMetadata.NOISE_REDUCTION_MODE_FAST
            })
        }

        try {
            s.setRepeatingRequest(b.build(), null, handler)
        } catch (e: Exception) {
            Log.e(TAG, "Falha ao aplicar controles", e)
            onError?.invoke("Falha ao aplicar controles: ${e.message}")
        }
    }

    /** Dispara um ciclo de autofoco (modo "auto"). */
    fun triggerAutoFocus() {
        val b = builder ?: return
        val s = session ?: return
        try {
            b.set(CaptureRequest.CONTROL_AF_TRIGGER, CameraMetadata.CONTROL_AF_TRIGGER_START)
            s.capture(b.build(), null, handler)
            b.set(CaptureRequest.CONTROL_AF_TRIGGER, CameraMetadata.CONTROL_AF_TRIGGER_IDLE)
        } catch (e: Exception) {
            Log.w(TAG, "Trigger de AF falhou", e)
        }
    }

    fun close() {
        try { session?.close() } catch (_: Exception) {}
        try { device?.close() } catch (_: Exception) {}
        session = null
        device = null
        builder = null
    }

    fun release() {
        close()
        thread.quitSafely()
    }

    companion object {
        private const val TAG = "LensCamera"
    }
}

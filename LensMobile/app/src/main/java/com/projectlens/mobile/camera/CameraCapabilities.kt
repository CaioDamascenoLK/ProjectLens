package com.projectlens.mobile.camera

import android.content.Context
import android.graphics.Rect
import android.graphics.SurfaceTexture
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CameraMetadata
import android.os.Build
import android.util.Range
import android.util.Size
import org.json.JSONArray
import org.json.JSONObject

/**
 * Capacidades REAIS de uma camera, lidas do CameraCharacteristics.
 * Nada aqui e simulado: se o hardware nao expoe um controle, o campo fica nulo/falso
 * e o Lens Studio desabilita o controle correspondente.
 */
class CameraInfo(
    val id: String,
    val facing: String,
    val sensorOrientation: Int,
    val hardwareLevel: String,
    val sizes: List<Size>,
    val fpsRanges: List<Range<Int>>,
    val zoomRange: Range<Float>,
    val usesZoomRatio: Boolean,
    val activeArray: Rect?,
    val afModes: List<String>,
    val minFocusDistance: Float,
    val manualSensor: Boolean,
    val isoRange: Range<Int>?,
    val exposureRange: Range<Long>?,
    val evRange: Range<Int>,
    val evStep: Double,
    val awbModes: List<String>,
    val videoStabilization: Boolean,
    val ois: Boolean,
    val flash: Boolean,
    val noiseReductionModes: List<String>,
    val timestampRealtime: Boolean
) {
    val label: String
        get() = when (facing) {
            "front" -> "Frontal"
            "back" -> "Traseira"
            else -> "Externa"
        } + " ($id)"

    /** Maior FPS suportado para o tamanho pedido considerando as faixas do AE. */
    fun supportsFps(fps: Int) = fpsRanges.any { it.upper >= fps }

    /** Faixa de FPS fixa preferida (ex.: 30-30), ou a melhor que contenha o alvo. */
    fun bestFpsRange(fps: Int): Range<Int> {
        fpsRanges.firstOrNull { it.lower == fps && it.upper == fps }?.let { return it }
        return fpsRanges.filter { it.upper >= fps }.minByOrNull { (it.upper - fps) * 100 + (it.upper - it.lower) }
            ?: fpsRanges.maxByOrNull { it.upper }!!
    }

    /** Tamanho igual ao pedido, ou o mais proximo com a mesma proporcao, ou o mais proximo em area. */
    fun bestSize(w: Int, h: Int): Size {
        sizes.firstOrNull { it.width == w && it.height == h }?.let { return it }
        val aspect = w.toDouble() / h
        val sameAspect = sizes.filter { Math.abs(it.width.toDouble() / it.height - aspect) < 0.01 }
        val pool = if (sameAspect.isNotEmpty()) sameAspect else sizes
        return pool.minByOrNull { Math.abs(it.width * it.height - w * h) }!!
    }

    fun toJson(): JSONObject = JSONObject().apply {
        put("id", id)
        put("facing", facing)
        put("label", label)
        put("sensorOrientation", sensorOrientation)
        put("hardwareLevel", hardwareLevel)
        put("sizes", JSONArray().apply { sizes.forEach { put(JSONArray().put(it.width).put(it.height)) } })
        put("fpsRanges", JSONArray().apply { fpsRanges.forEach { put(JSONArray().put(it.lower).put(it.upper)) } })
        put("zoomRange", JSONArray().put(zoomRange.lower.toDouble()).put(zoomRange.upper.toDouble()))
        put("afModes", JSONArray(afModes))
        put("minFocusDistance", minFocusDistance.toDouble())
        put("manualSensor", manualSensor)
        put("isoRange", isoRange?.let { JSONArray().put(it.lower).put(it.upper) } ?: JSONObject.NULL)
        put("exposureRange", exposureRange?.let { JSONArray().put(it.lower).put(it.upper) } ?: JSONObject.NULL)
        put("evRange", JSONArray().put(evRange.lower).put(evRange.upper))
        put("evStep", evStep)
        put("awbModes", JSONArray(awbModes))
        put("videoStabilization", videoStabilization)
        put("ois", ois)
        put("flash", flash)
        put("noiseReductionModes", JSONArray(noiseReductionModes))
        put("timestampSource", if (timestampRealtime) "realtime" else "unknown")
    }
}

object CameraCapabilities {
    private const val MAX_W = 3840
    private const val MAX_H = 2160

    fun query(context: Context): List<CameraInfo> {
        val mgr = context.getSystemService(Context.CAMERA_SERVICE) as CameraManager
        return mgr.cameraIdList.mapNotNull { id ->
            try {
                read(id, mgr.getCameraCharacteristics(id))
            } catch (e: Exception) {
                null
            }
        }
    }

    private fun read(id: String, c: CameraCharacteristics): CameraInfo? {
        val map = c.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP) ?: return null
        val sizes = (map.getOutputSizes(SurfaceTexture::class.java) ?: return null)
            .filter { it.width <= MAX_W && it.height <= MAX_H && it.width >= 320 && it.width % 16 == 0 && it.height % 8 == 0 }
            .sortedByDescending { it.width * it.height }
        if (sizes.isEmpty()) return null

        val caps = c.get(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES)?.toList() ?: emptyList()
        val manual = caps.contains(CameraMetadata.REQUEST_AVAILABLE_CAPABILITIES_MANUAL_SENSOR)

        var usesRatio = false
        val zoom: Range<Float> = if (Build.VERSION.SDK_INT >= 30 && c.get(CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE) != null) {
            usesRatio = true
            c.get(CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE)!!
        } else {
            Range(1f, c.get(CameraCharacteristics.SCALER_AVAILABLE_MAX_DIGITAL_ZOOM) ?: 1f)
        }

        val afModes = (c.get(CameraCharacteristics.CONTROL_AF_AVAILABLE_MODES) ?: intArrayOf()).toList().mapNotNull {
            when (it) {
                CameraMetadata.CONTROL_AF_MODE_CONTINUOUS_VIDEO -> "continuous"
                CameraMetadata.CONTROL_AF_MODE_AUTO -> "auto"
                CameraMetadata.CONTROL_AF_MODE_OFF -> "manual"
                else -> null
            }
        }.distinct()
        val minFocus = c.get(CameraCharacteristics.LENS_INFO_MINIMUM_FOCUS_DISTANCE) ?: 0f

        val awb = (c.get(CameraCharacteristics.CONTROL_AWB_AVAILABLE_MODES) ?: intArrayOf()).toList().mapNotNull { awbName(it) }
        val stab = c.get(CameraCharacteristics.CONTROL_AVAILABLE_VIDEO_STABILIZATION_MODES)?.contains(CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON) == true
        val ois = c.get(CameraCharacteristics.LENS_INFO_AVAILABLE_OPTICAL_STABILIZATION)?.contains(CameraMetadata.LENS_OPTICAL_STABILIZATION_MODE_ON) == true
        val nr = (c.get(CameraCharacteristics.NOISE_REDUCTION_AVAILABLE_NOISE_REDUCTION_MODES) ?: intArrayOf()).toList().mapNotNull {
            when (it) {
                CameraMetadata.NOISE_REDUCTION_MODE_OFF -> "off"
                CameraMetadata.NOISE_REDUCTION_MODE_FAST -> "fast"
                CameraMetadata.NOISE_REDUCTION_MODE_HIGH_QUALITY -> "high_quality"
                else -> null
            }
        }
        val step = c.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_STEP)
        val level = when (c.get(CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL)) {
            CameraMetadata.INFO_SUPPORTED_HARDWARE_LEVEL_LEGACY -> "legacy"
            CameraMetadata.INFO_SUPPORTED_HARDWARE_LEVEL_LIMITED -> "limited"
            CameraMetadata.INFO_SUPPORTED_HARDWARE_LEVEL_FULL -> "full"
            CameraMetadata.INFO_SUPPORTED_HARDWARE_LEVEL_3 -> "level3"
            else -> "external"
        }

        return CameraInfo(
            id = id,
            facing = when (c.get(CameraCharacteristics.LENS_FACING)) {
                CameraMetadata.LENS_FACING_FRONT -> "front"
                CameraMetadata.LENS_FACING_BACK -> "back"
                else -> "external"
            },
            sensorOrientation = c.get(CameraCharacteristics.SENSOR_ORIENTATION) ?: 0,
            hardwareLevel = level,
            sizes = sizes,
            fpsRanges = (c.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES) ?: arrayOf(Range(30, 30))).toList(),
            zoomRange = zoom,
            usesZoomRatio = usesRatio,
            activeArray = c.get(CameraCharacteristics.SENSOR_INFO_ACTIVE_ARRAY_SIZE),
            afModes = afModes,
            minFocusDistance = minFocus,
            manualSensor = manual,
            isoRange = if (manual) c.get(CameraCharacteristics.SENSOR_INFO_SENSITIVITY_RANGE) else null,
            exposureRange = if (manual) c.get(CameraCharacteristics.SENSOR_INFO_EXPOSURE_TIME_RANGE) else null,
            evRange = c.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_RANGE) ?: Range(0, 0),
            evStep = step?.toDouble() ?: 0.0,
            awbModes = awb,
            videoStabilization = stab,
            ois = ois,
            flash = c.get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true,
            noiseReductionModes = nr,
            timestampRealtime = c.get(CameraCharacteristics.SENSOR_INFO_TIMESTAMP_SOURCE) == CameraMetadata.SENSOR_INFO_TIMESTAMP_SOURCE_REALTIME
        )
    }

    fun awbName(mode: Int): String? = when (mode) {
        CameraMetadata.CONTROL_AWB_MODE_AUTO -> "auto"
        CameraMetadata.CONTROL_AWB_MODE_INCANDESCENT -> "incandescent"
        CameraMetadata.CONTROL_AWB_MODE_FLUORESCENT -> "fluorescent"
        CameraMetadata.CONTROL_AWB_MODE_WARM_FLUORESCENT -> "warm_fluorescent"
        CameraMetadata.CONTROL_AWB_MODE_DAYLIGHT -> "daylight"
        CameraMetadata.CONTROL_AWB_MODE_CLOUDY_DAYLIGHT -> "cloudy"
        CameraMetadata.CONTROL_AWB_MODE_TWILIGHT -> "twilight"
        CameraMetadata.CONTROL_AWB_MODE_SHADE -> "shade"
        else -> null
    }

    fun awbMode(name: String): Int = when (name) {
        "incandescent" -> CameraMetadata.CONTROL_AWB_MODE_INCANDESCENT
        "fluorescent" -> CameraMetadata.CONTROL_AWB_MODE_FLUORESCENT
        "warm_fluorescent" -> CameraMetadata.CONTROL_AWB_MODE_WARM_FLUORESCENT
        "daylight" -> CameraMetadata.CONTROL_AWB_MODE_DAYLIGHT
        "cloudy" -> CameraMetadata.CONTROL_AWB_MODE_CLOUDY_DAYLIGHT
        "twilight" -> CameraMetadata.CONTROL_AWB_MODE_TWILIGHT
        "shade" -> CameraMetadata.CONTROL_AWB_MODE_SHADE
        else -> CameraMetadata.CONTROL_AWB_MODE_AUTO
    }
}

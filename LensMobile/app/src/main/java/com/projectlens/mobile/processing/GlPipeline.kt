package com.projectlens.mobile.processing

import android.graphics.SurfaceTexture
import android.opengl.EGL14
import android.opengl.EGLConfig
import android.opengl.EGLContext
import android.opengl.EGLDisplay
import android.opengl.EGLExt
import android.opengl.EGLSurface
import android.opengl.GLES11Ext
import android.opengl.GLES20
import android.opengl.Matrix
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import android.util.Log
import android.view.Surface
import org.json.JSONObject
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.FloatBuffer
import java.util.concurrent.CountDownLatch

/**
 * Parametros do pipeline de imagem. Cada filtro tem "on" + "value"; desligado = valor neutro.
 * Os nomes e faixas sao os mesmos de ImageProfile.Spec no Lens Studio.
 */
class FilterParams {
    var brightness = 0f
    var contrast = 1f
    var saturation = 1f
    var sharpness = 0f
    var temperature = 0f
    var tint = 0f
    var exposure = 0f
    var gamma = 1f
    var denoise = 0f
    var mirror = false
    var rotation = 0
    var raw: JSONObject = JSONObject()

    companion object {
        private val NEUTRAL = mapOf(
            "brightness" to 0f, "contrast" to 1f, "saturation" to 1f, "sharpness" to 0f, "temperature" to 0f,
            "tint" to 0f, "exposure" to 0f, "gamma" to 1f, "denoise" to 0f
        )
        private val RANGE = mapOf(
            "brightness" to (-0.5f to 0.5f), "contrast" to (0.5f to 1.8f), "saturation" to (0f to 2f),
            "sharpness" to (0f to 1.5f), "temperature" to (-1f to 1f), "tint" to (-1f to 1f),
            "exposure" to (-2f to 2f), "gamma" to (0.5f to 2f), "denoise" to (0f to 1f)
        )

        fun fromJson(o: JSONObject): FilterParams {
            val p = FilterParams()
            p.raw = o
            val f = o.optJSONObject("filters") ?: JSONObject()
            fun v(name: String): Float {
                val e = f.optJSONObject(name) ?: return NEUTRAL[name]!!
                if (!e.optBoolean("on", false)) return NEUTRAL[name]!!
                val r = RANGE[name]!!
                return e.optDouble("value", NEUTRAL[name]!!.toDouble()).toFloat().coerceIn(r.first, r.second)
            }
            p.brightness = v("brightness"); p.contrast = v("contrast"); p.saturation = v("saturation")
            p.sharpness = v("sharpness"); p.temperature = v("temperature"); p.tint = v("tint")
            p.exposure = v("exposure"); p.gamma = v("gamma"); p.denoise = v("denoise")
            p.mirror = o.optBoolean("mirror", false)
            p.rotation = ((o.optInt("rotation", 0) % 360 + 360) % 360 / 90) * 90
            return p
        }
    }
}

/**
 * Pipeline de GPU: Camera -> SurfaceTexture (textura OES) -> shader de ajustes ->
 * (a) Surface de entrada do MediaCodec (sem copias para a CPU, sem Bitmap) e
 * (b) Surface de preview da tela do celular.
 */
class GlPipeline {
    // Prioridade de display: em segundo plano o Android rebaixa threads comuns e o FPS cai.
    private val thread = HandlerThread("lens-gl", android.os.Process.THREAD_PRIORITY_URGENT_DISPLAY).apply { start() }
    private val handler = Handler(thread.looper)

    private var display: EGLDisplay = EGL14.EGL_NO_DISPLAY
    private var context: EGLContext = EGL14.EGL_NO_CONTEXT
    private var config: EGLConfig? = null
    private var pbuffer: EGLSurface = EGL14.EGL_NO_SURFACE

    private var program = 0
    private var oesTex = 0
    private lateinit var surfaceTexture: SurfaceTexture
    lateinit var cameraSurface: Surface
        private set

    private var camW = 1920
    private var camH = 1080

    private var encSurface: EGLSurface = EGL14.EGL_NO_SURFACE
    private var encW = 0
    private var encH = 0
    private var prevSurface: EGLSurface = EGL14.EGL_NO_SURFACE
    private var prevW = 0
    private var prevH = 0

    @Volatile var params = FilterParams()
    /** true se o timestamp da camera ja estiver em elapsedRealtime (SENSOR_INFO_TIMESTAMP_SOURCE_REALTIME). */
    @Volatile var timestampRealtime = true
    /**
     * true quando a matriz da SurfaceTexture gira a imagem 90/270 graus. A Camera2 aplica a
     * orientacao do sensor no buffer (no A54, a traseira tem 90 graus), entao o conteudo
     * "natural" fica em retrato mesmo com o buffer em 1920x1080. O tamanho do video de saida
     * precisa seguir isso, senao a imagem fica achatada.
     */
    @Volatile var contentSwapped = false
    /** Chamado (na thread GL) quando contentSwapped muda: o encoder precisa trocar largura/altura. */
    var onGeometryChanged: (() -> Unit)? = null
    /** Chamado na thread GL a cada frame entregue ao encoder. */
    var onEncoderFrame: (() -> Unit)? = null
    @Volatile var renderedFrames = 0L
        private set

    private val stMatrix = FloatArray(16)
    private val orient = FloatArray(16)
    private val quad: FloatBuffer = ByteBuffer.allocateDirect(4 * 16).order(ByteOrder.nativeOrder()).asFloatBuffer().apply {
        // x, y, u, v
        put(floatArrayOf(-1f, -1f, 0f, 0f, 1f, -1f, 1f, 0f, -1f, 1f, 0f, 1f, 1f, 1f, 1f, 1f))
        position(0)
    }

    private var uST = 0; private var uOrient = 0; private var uTexel = 0
    private var uBrightness = 0; private var uContrast = 0; private var uSaturation = 0; private var uSharpness = 0
    private var uTemp = 0; private var uTint = 0; private var uExposure = 0; private var uGamma = 0; private var uDenoise = 0
    private var aPos = 0; private var aTex = 0

    fun start() = runSync {
        display = EGL14.eglGetDisplay(EGL14.EGL_DEFAULT_DISPLAY)
        val ver = IntArray(2)
        check(EGL14.eglInitialize(display, ver, 0, ver, 1)) { "eglInitialize falhou" }
        val attribs = intArrayOf(
            EGL14.EGL_RED_SIZE, 8, EGL14.EGL_GREEN_SIZE, 8, EGL14.EGL_BLUE_SIZE, 8,
            EGL14.EGL_RENDERABLE_TYPE, EGL14.EGL_OPENGL_ES2_BIT,
            EGL_RECORDABLE_ANDROID, 1,
            EGL14.EGL_SURFACE_TYPE, EGL14.EGL_WINDOW_BIT or EGL14.EGL_PBUFFER_BIT,
            EGL14.EGL_NONE
        )
        val configs = arrayOfNulls<EGLConfig>(1)
        val num = IntArray(1)
        check(EGL14.eglChooseConfig(display, attribs, 0, configs, 0, 1, num, 0) && num[0] > 0) { "Nenhum EGLConfig gravavel" }
        config = configs[0]
        context = EGL14.eglCreateContext(display, config, EGL14.EGL_NO_CONTEXT, intArrayOf(EGL14.EGL_CONTEXT_CLIENT_VERSION, 2, EGL14.EGL_NONE), 0)
        check(context != EGL14.EGL_NO_CONTEXT) { "eglCreateContext falhou" }
        pbuffer = EGL14.eglCreatePbufferSurface(display, config, intArrayOf(EGL14.EGL_WIDTH, 1, EGL14.EGL_HEIGHT, 1, EGL14.EGL_NONE), 0)
        EGL14.eglMakeCurrent(display, pbuffer, pbuffer, context)

        program = buildProgram(VERTEX, FRAGMENT)
        aPos = GLES20.glGetAttribLocation(program, "aPos")
        aTex = GLES20.glGetAttribLocation(program, "aTex")
        uST = GLES20.glGetUniformLocation(program, "uST")
        uOrient = GLES20.glGetUniformLocation(program, "uOrient")
        uTexel = GLES20.glGetUniformLocation(program, "uTexel")
        uBrightness = GLES20.glGetUniformLocation(program, "uBrightness")
        uContrast = GLES20.glGetUniformLocation(program, "uContrast")
        uSaturation = GLES20.glGetUniformLocation(program, "uSaturation")
        uSharpness = GLES20.glGetUniformLocation(program, "uSharpness")
        uTemp = GLES20.glGetUniformLocation(program, "uTemp")
        uTint = GLES20.glGetUniformLocation(program, "uTint")
        uExposure = GLES20.glGetUniformLocation(program, "uExposure")
        uGamma = GLES20.glGetUniformLocation(program, "uGamma")
        uDenoise = GLES20.glGetUniformLocation(program, "uDenoise")

        val tex = IntArray(1)
        GLES20.glGenTextures(1, tex, 0)
        oesTex = tex[0]
        GLES20.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, oesTex)
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_MIN_FILTER, GLES20.GL_LINEAR)
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_MAG_FILTER, GLES20.GL_LINEAR)
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_WRAP_S, GLES20.GL_CLAMP_TO_EDGE)
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_WRAP_T, GLES20.GL_CLAMP_TO_EDGE)

        surfaceTexture = SurfaceTexture(oesTex)
        surfaceTexture.setDefaultBufferSize(camW, camH)
        surfaceTexture.setOnFrameAvailableListener({ onFrame() }, handler)
        cameraSurface = Surface(surfaceTexture)
    }

    /** Tamanho do buffer que a camera vai produzir (deve ser chamado antes de abrir a camera). */
    fun setCameraBufferSize(w: Int, h: Int) = runSync {
        camW = w; camH = h
        surfaceTexture.setDefaultBufferSize(w, h)
    }

    fun setEncoderSurface(surface: Surface?, w: Int, h: Int) = runSync {
        if (encSurface != EGL14.EGL_NO_SURFACE) {
            EGL14.eglMakeCurrent(display, pbuffer, pbuffer, context)
            EGL14.eglDestroySurface(display, encSurface)
            encSurface = EGL14.EGL_NO_SURFACE
        }
        if (surface != null) {
            encSurface = EGL14.eglCreateWindowSurface(display, config, surface, intArrayOf(EGL14.EGL_NONE), 0)
            encW = w; encH = h
        }
    }

    fun setPreviewSurface(surface: Surface?, w: Int, h: Int) = runSync {
        if (prevSurface != EGL14.EGL_NO_SURFACE) {
            EGL14.eglMakeCurrent(display, pbuffer, pbuffer, context)
            EGL14.eglDestroySurface(display, prevSurface)
            prevSurface = EGL14.EGL_NO_SURFACE
        }
        if (surface != null && surface.isValid) {
            try {
                prevSurface = EGL14.eglCreateWindowSurface(display, config, surface, intArrayOf(EGL14.EGL_NONE), 0)
                prevW = w; prevH = h
            } catch (e: Exception) {
                Log.w(TAG, "Preview indisponivel", e)
            }
        }
    }

    private fun onFrame() {
        if (display == EGL14.EGL_NO_DISPLAY) return
        EGL14.eglMakeCurrent(display, pbuffer, pbuffer, context)
        surfaceTexture.updateTexImage()
        surfaceTexture.getTransformMatrix(stMatrix)
        val swapped = Math.abs(stMatrix[0]) < 0.5f
        if (swapped != contentSwapped) {
            contentSwapped = swapped
            Log.i(TAG, "Orientacao do buffer: conteudo ${if (swapped) "girado 90/270" else "sem giro"}")
            onGeometryChanged?.invoke()
        }
        var ts = surfaceTexture.timestamp
        if (!timestampRealtime) ts += SystemClock.elapsedRealtimeNanos() - System.nanoTime()

        val p = params
        // Proporcao do conteudo apos o giro do buffer (contentSwapped) e o giro escolhido pelo usuario.
        val rotated = (p.rotation == 90 || p.rotation == 270) != contentSwapped
        val outAspect = if (rotated) camH.toFloat() / camW else camW.toFloat() / camH

        if (encSurface != EGL14.EGL_NO_SURFACE) {
            EGL14.eglMakeCurrent(display, encSurface, encSurface, context)
            draw(p, 0, 0, encW, encH)
            EGLExt.eglPresentationTimeANDROID(display, encSurface, ts)
            EGL14.eglSwapBuffers(display, encSurface)
            renderedFrames++
            onEncoderFrame?.invoke()
        }
        if (prevSurface != EGL14.EGL_NO_SURFACE) {
            EGL14.eglMakeCurrent(display, prevSurface, prevSurface, context)
            GLES20.glViewport(0, 0, prevW, prevH)
            GLES20.glClearColor(0.05f, 0.04f, 0.09f, 1f)
            GLES20.glClear(GLES20.GL_COLOR_BUFFER_BIT)
            // Letterbox mantendo a proporcao do video de saida.
            var vw = prevW
            var vh = (prevW / outAspect).toInt()
            if (vh > prevH) { vh = prevH; vw = (prevH * outAspect).toInt() }
            draw(p, (prevW - vw) / 2, (prevH - vh) / 2, vw, vh)
            if (!EGL14.eglSwapBuffers(display, prevSurface)) {
                // Superficie de preview morreu (Activity foi para segundo plano).
                EGL14.eglMakeCurrent(display, pbuffer, pbuffer, context)
                EGL14.eglDestroySurface(display, prevSurface)
                prevSurface = EGL14.EGL_NO_SURFACE
            }
        }
    }

    private fun draw(p: FilterParams, x: Int, y: Int, w: Int, h: Int) {
        GLES20.glViewport(x, y, w, h)
        GLES20.glUseProgram(program)
        Matrix.setIdentityM(orient, 0)
        Matrix.rotateM(orient, 0, p.rotation.toFloat(), 0f, 0f, 1f)
        if (p.mirror) Matrix.scaleM(orient, 0, -1f, 1f, 1f)
        GLES20.glUniformMatrix4fv(uST, 1, false, stMatrix, 0)
        GLES20.glUniformMatrix4fv(uOrient, 1, false, orient, 0)
        GLES20.glUniform2f(uTexel, 1f / camW, 1f / camH)
        GLES20.glUniform1f(uBrightness, p.brightness)
        GLES20.glUniform1f(uContrast, p.contrast)
        GLES20.glUniform1f(uSaturation, p.saturation)
        GLES20.glUniform1f(uSharpness, p.sharpness)
        GLES20.glUniform1f(uTemp, p.temperature)
        GLES20.glUniform1f(uTint, p.tint)
        GLES20.glUniform1f(uExposure, p.exposure)
        GLES20.glUniform1f(uGamma, p.gamma)
        GLES20.glUniform1f(uDenoise, p.denoise)
        GLES20.glActiveTexture(GLES20.GL_TEXTURE0)
        GLES20.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, oesTex)
        quad.position(0)
        GLES20.glVertexAttribPointer(aPos, 2, GLES20.GL_FLOAT, false, 16, quad)
        GLES20.glEnableVertexAttribArray(aPos)
        quad.position(2)
        GLES20.glVertexAttribPointer(aTex, 2, GLES20.GL_FLOAT, false, 16, quad)
        GLES20.glEnableVertexAttribArray(aTex)
        GLES20.glDrawArrays(GLES20.GL_TRIANGLE_STRIP, 0, 4)
    }

    fun release() {
        runSync {
            setEncoderSurfaceInternalNull()
            if (prevSurface != EGL14.EGL_NO_SURFACE) EGL14.eglDestroySurface(display, prevSurface)
            prevSurface = EGL14.EGL_NO_SURFACE
            try { cameraSurface.release() } catch (_: Exception) {}
            try { surfaceTexture.release() } catch (_: Exception) {}
            if (program != 0) GLES20.glDeleteProgram(program)
            EGL14.eglMakeCurrent(display, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_CONTEXT)
            EGL14.eglDestroySurface(display, pbuffer)
            EGL14.eglDestroyContext(display, context)
            EGL14.eglTerminate(display)
            display = EGL14.EGL_NO_DISPLAY
        }
        thread.quitSafely()
    }

    private fun setEncoderSurfaceInternalNull() {
        if (encSurface != EGL14.EGL_NO_SURFACE) {
            EGL14.eglMakeCurrent(display, pbuffer, pbuffer, context)
            EGL14.eglDestroySurface(display, encSurface)
            encSurface = EGL14.EGL_NO_SURFACE
        }
    }

    private fun runSync(block: () -> Unit) {
        if (Thread.currentThread() == thread) { block(); return }
        val latch = CountDownLatch(1)
        var error: Throwable? = null
        handler.post {
            try { block() } catch (t: Throwable) { error = t } finally { latch.countDown() }
        }
        latch.await()
        error?.let { throw it }
    }

    private fun buildProgram(vs: String, fs: String): Int {
        fun compile(type: Int, src: String): Int {
            val s = GLES20.glCreateShader(type)
            GLES20.glShaderSource(s, src)
            GLES20.glCompileShader(s)
            val ok = IntArray(1)
            GLES20.glGetShaderiv(s, GLES20.GL_COMPILE_STATUS, ok, 0)
            check(ok[0] != 0) { "Shader: " + GLES20.glGetShaderInfoLog(s) }
            return s
        }
        val p = GLES20.glCreateProgram()
        GLES20.glAttachShader(p, compile(GLES20.GL_VERTEX_SHADER, vs))
        GLES20.glAttachShader(p, compile(GLES20.GL_FRAGMENT_SHADER, fs))
        GLES20.glLinkProgram(p)
        val ok = IntArray(1)
        GLES20.glGetProgramiv(p, GLES20.GL_LINK_STATUS, ok, 0)
        check(ok[0] != 0) { "Link: " + GLES20.glGetProgramInfoLog(p) }
        return p
    }

    companion object {
        private const val TAG = "LensGl"
        private const val EGL_RECORDABLE_ANDROID = 0x3142

        private const val VERTEX = """
attribute vec4 aPos;
attribute vec2 aTex;
uniform mat4 uST;
uniform mat4 uOrient;
varying vec2 vTex;
void main() {
    gl_Position = aPos;
    vec4 t = uOrient * vec4(aTex - 0.5, 0.0, 1.0);
    vTex = (uST * vec4(t.xy + 0.5, 0.0, 1.0)).xy;
}
"""

        private const val FRAGMENT = """
#extension GL_OES_EGL_image_external : require
precision highp float;
varying vec2 vTex;
uniform samplerExternalOES sTex;
uniform vec2 uTexel;
uniform float uBrightness;
uniform float uContrast;
uniform float uSaturation;
uniform float uSharpness;
uniform float uTemp;
uniform float uTint;
uniform float uExposure;
uniform float uGamma;
uniform float uDenoise;
void main() {
    vec3 c = texture2D(sTex, vTex).rgb;
    if (uSharpness > 0.001 || uDenoise > 0.001) {
        vec3 n = texture2D(sTex, vTex + vec2(uTexel.x, 0.0)).rgb
               + texture2D(sTex, vTex - vec2(uTexel.x, 0.0)).rgb
               + texture2D(sTex, vTex + vec2(0.0, uTexel.y)).rgb
               + texture2D(sTex, vTex - vec2(0.0, uTexel.y)).rgb;
        vec3 blur = (n + c) * 0.2;
        c = mix(c, blur, uDenoise);
        c = c + (c - blur) * uSharpness * 2.0;
    }
    c *= exp2(uExposure);
    c += vec3(uBrightness);
    c = (c - 0.5) * uContrast + 0.5;
    float l = dot(c, vec3(0.299, 0.587, 0.114));
    c = mix(vec3(l), c, uSaturation);
    c += vec3(uTemp * 0.08, -uTint * 0.06, -uTemp * 0.08);
    c = clamp(c, 0.0, 1.0);
    c = pow(c, vec3(1.0 / uGamma));
    gl_FragColor = vec4(c, 1.0);
}
"""
    }
}

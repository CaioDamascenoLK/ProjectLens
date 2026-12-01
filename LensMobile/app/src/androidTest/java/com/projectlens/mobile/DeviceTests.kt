package com.projectlens.mobile

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import androidx.test.rule.GrantPermissionRule
import com.projectlens.mobile.camera.CameraCapabilities
import com.projectlens.mobile.encoder.VideoEncoder
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/** Testes instrumentados (rodam no aparelho: ./gradlew connectedAndroidTest). */
@RunWith(AndroidJUnit4::class)
class DeviceTests {
    @get:Rule val perms: GrantPermissionRule = GrantPermissionRule.grant(android.Manifest.permission.CAMERA)

    private val ctx get() = InstrumentationRegistry.getInstrumentation().targetContext

    @Test fun discoversCameras() {
        val cams = CameraCapabilities.query(ctx)
        assertTrue("nenhuma camera", cams.isNotEmpty())
        for (c in cams) {
            assertTrue("camera ${c.id} sem tamanhos", c.sizes.isNotEmpty())
            assertTrue("camera ${c.id} sem fps", c.fpsRanges.isNotEmpty())
            println("Camera ${c.toJson()}")
        }
    }

    @Test fun encoder1080p30Produces() {
        assertTrue(VideoEncoder.isSupported(1920, 1080, 30))
        val got = CountDownLatch(1)
        val enc = VideoEncoder(1280, 720, 30, 4_000_000) { flags, _, _, _ -> if (flags and 2 != 0) got.countDown() }
        // Desenha alguns quadros na Surface de entrada para gerar SPS/PPS.
        repeat(10) {
            val canvas = enc.inputSurface.lockHardwareCanvas()
            canvas.drawColor(0xFF8B5CF6.toInt())
            enc.inputSurface.unlockCanvasAndPost(canvas)
            Thread.sleep(33)
        }
        assertTrue("encoder nao produziu config", got.await(3, TimeUnit.SECONDS))
        enc.release()
    }
}

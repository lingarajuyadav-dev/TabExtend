package com.tabextend.client

import android.os.Bundle
import android.view.Surface
import android.view.WindowManager
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import com.tabextend.client.data.ClientSettings
import com.tabextend.client.input.RemoteInputController
import com.tabextend.client.network.HostDiscoveryClient
import com.tabextend.client.network.SessionState
import com.tabextend.client.network.TabExtendSessionClient
import com.tabextend.client.ui.DisplayScreen
import com.tabextend.client.ui.MainScreen
import com.tabextend.client.ui.SettingsScreen
import com.tabextend.client.ui.TabExtendTheme
import com.tabextend.client.video.LowLatencyVideoDecoder
import kotlinx.coroutines.launch

private enum class AppRoute { MAIN, DISPLAY, SETTINGS }

class MainActivity : ComponentActivity() {
    private lateinit var discoveryClient: HostDiscoveryClient
    private lateinit var sessionClient: TabExtendSessionClient
    private lateinit var decoder: LowLatencyVideoDecoder
    private var activeSurface: Surface? = null
    private var viewportSize: Pair<Int, Int> = 2800 to 1752
    private var currentSettingsSnapshot: ClientSettings = ClientSettings()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        WindowCompat.setDecorFitsSystemWindows(window, false)

        val settingsRepo = (application as TabExtendApp).settingsRepository
        discoveryClient = HostDiscoveryClient(this)
        decoder = LowLatencyVideoDecoder(onDecoderError = { sessionClient.requestIdr() })
        sessionClient = TabExtendSessionClient(
            settingsRepo = settingsRepo,
            onVideoFrame = { frame -> decoder.submitFrame(frame) },
            getDecoderStats = { decoder.measuredFps to decoder.lastDecodeLatencyMs }
        )

        val inputController = RemoteInputController(
            getViewportSize = { viewportSize },
            getRemoteResolution = {
                val st = sessionClient.state.value
                if (st is SessionState.Streaming) st.width to st.height
                else currentSettingsSnapshot.resolution.width to currentSettingsSnapshot.resolution.height
            },
            getTouchMode = { currentSettingsSnapshot.touchMode },
            isPenPressureEnabled = { currentSettingsSnapshot.sPenPressure },
            isPenHoverEnabled = { currentSettingsSnapshot.sPenHover },
            sendBatch = { events -> sessionClient.sendInputBatch(events) }
        )

        setContent {
            val scope = rememberCoroutineScope()
            val settings by settingsRepo.settingsFlow.collectAsState(initial = ClientSettings())
            val hosts by discoveryClient.hosts.collectAsState()
            val sessionState by sessionClient.state.collectAsState()
            var route by remember { mutableStateOf(AppRoute.MAIN) }
            var previousRoute by remember { mutableStateOf(AppRoute.MAIN) }

            currentSettingsSnapshot = settings

            LaunchedEffect(Unit) {
                discoveryClient.startNsdDiscovery()
                discoveryClient.scanOnce(settingsRepo.getOrCreateDeviceId())
            }

            // Automatically start/reconfigure MediaCodec when stream becomes active and Surface is ready.
            LaunchedEffect(sessionState, activeSurface) {
                val st = sessionState
                val surf = activeSurface
                if (st is SessionState.Streaming && surf != null && surf.isValid) {
                    decoder.start(surf, st.width, st.height, st.fps, st.codec)
                    sessionClient.requestIdr()
                }
            }

            LaunchedEffect(route) {
                setFullscreenMode(route == AppRoute.DISPLAY)
            }

            TabExtendTheme {
                when (route) {
                    AppRoute.MAIN -> MainScreen(
                        hosts = hosts,
                        settings = settings,
                        sessionState = sessionState,
                        onRefreshHosts = {
                            scope.launch { discoveryClient.scanOnce(settingsRepo.getOrCreateDeviceId()) }
                        },
                        onConnectHost = { host ->
                            scope.launch { settingsRepo.update { it.copy(lastHostIp = host.address) } }
                            route = AppRoute.DISPLAY
                            sessionClient.connect(host) { currentSettingsSnapshot }
                        },
                        onOpenSettings = {
                            previousRoute = AppRoute.MAIN
                            route = AppRoute.SETTINGS
                        }
                    )
                    AppRoute.DISPLAY -> DisplayScreen(
                        sessionState = sessionState,
                        inputController = inputController,
                        onSurfaceReady = { surface, w, h ->
                            activeSurface = surface
                            viewportSize = w to h
                            val st = sessionClient.state.value
                            if (st is SessionState.Streaming && surface.isValid) {
                                decoder.start(surface, st.width, st.height, st.fps, st.codec)
                                sessionClient.requestIdr()
                            }
                        },
                        onSurfaceDestroyed = {
                            activeSurface = null
                            decoder.stop()
                        },
                        onDisconnect = {
                            decoder.stop()
                            sessionClient.disconnect()
                            route = AppRoute.MAIN
                        },
                        onOpenSettings = {
                            previousRoute = AppRoute.DISPLAY
                            route = AppRoute.SETTINGS
                        }
                    )
                    AppRoute.SETTINGS -> SettingsScreen(
                        settings = settings,
                        onUpdate = { transform -> scope.launch { settingsRepo.update(transform) } },
                        onBack = { route = previousRoute }
                    )
                }
            }
        }
    }

    private fun setFullscreenMode(enabled: Boolean) {
        val controller = WindowInsetsControllerCompat(window, window.decorView)
        if (enabled) {
            window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
            controller.hide(WindowInsetsCompat.Type.systemBars())
            controller.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        } else {
            window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
            controller.show(WindowInsetsCompat.Type.systemBars())
        }
    }

    override fun onDestroy() {
        super.onDestroy()
        discoveryClient.stopNsdDiscovery()
        decoder.stop()
        sessionClient.disconnect()
    }
}

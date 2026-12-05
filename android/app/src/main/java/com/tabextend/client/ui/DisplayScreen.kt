package com.tabextend.client.ui

import android.annotation.SuppressLint
import android.content.Context
import android.view.KeyEvent
import android.view.Surface
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.inputmethod.InputMethodManager
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.Keyboard
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface as ComposeSurface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import com.tabextend.client.input.RemoteInputController
import com.tabextend.client.network.SessionState
import kotlin.math.roundToInt

@SuppressLint("ClickableViewAccessibility")
@Composable
fun DisplayScreen(
    sessionState: SessionState,
    inputController: RemoteInputController,
    onSurfaceReady: (Surface, Int, Int) -> Unit,
    onSurfaceDestroyed: () -> Unit,
    onDisconnect: () -> Unit,
    onOpenSettings: () -> Unit
) {
    val context = LocalContext.current
    var showBar by remember { mutableStateOf(false) }
    var showKeyboardBar by remember { mutableStateOf(false) }
    var offsetX by remember { mutableFloatStateOf(28f) }
    var offsetY by remember { mutableFloatStateOf(28f) }
    var surfaceViewRef by remember { mutableStateOf<SurfaceView?>(null) }

    Box(
        modifier = Modifier
            .fillMaxSize()
            .background(Color.Black)
    ) {
        AndroidView(
            modifier = Modifier.fillMaxSize(),
            factory = { ctx ->
                object : SurfaceView(ctx) {
                    override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean {
                        inputController.sendAndroidKeyEvent(event)
                        return true
                    }
                    override fun onKeyUp(keyCode: Int, event: KeyEvent): Boolean {
                        inputController.sendAndroidKeyEvent(event)
                        return true
                    }
                }.apply {
                    isFocusable = true
                    isFocusableInTouchMode = true
                    holder.addCallback(object : SurfaceHolder.Callback {
                        override fun surfaceCreated(holder: SurfaceHolder) {
                            onSurfaceReady(holder.surface, width, height)
                        }
                        override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) {
                            onSurfaceReady(holder.surface, width, height)
                        }
                        override fun surfaceDestroyed(holder: SurfaceHolder) {
                            onSurfaceDestroyed()
                        }
                    })
                    setOnTouchListener { v, ev -> inputController.handleMotionEvent(v, ev) }
                    setOnHoverListener { v, ev -> inputController.handleHoverEvent(v, ev) }
                    setOnGenericMotionListener { v, ev -> inputController.handleMotionEvent(v, ev) }
                    surfaceViewRef = this
                }
            }
        )

        // Connection / Pairing overlay
        when (sessionState) {
            is SessionState.Connecting -> {
                CenterOverlayCard("Connecting to ${sessionState.hostName} (Attempt ${sessionState.attempt})...") {
                    OutlinedButton(onClick = onDisconnect) { Text("Cancel") }
                }
            }
            is SessionState.PairingPrompt -> {
                CenterOverlayCard(
                    "Pairing with ${sessionState.hostName}\n\n" +
                        "Verification Code: ${sessionState.sixDigitCode}\n\n" +
                        "Approve this code on your Windows laptop."
                ) {
                    OutlinedButton(onClick = onDisconnect) { Text("Cancel") }
                }
            }
            is SessionState.Error -> {
                CenterOverlayCard(
                    "Connection / Stream Error\n\n${sessionState.message}\n\n" +
                        "Retrying automatically if enabled..."
                ) {
                    OutlinedButton(onClick = onDisconnect) { Text("Back to Hosts") }
                }
            }
            else -> {}
        }

        // Draggable Floating Pill (Disconnect / Keyboard / Quick Settings)
        Box(
            modifier = Modifier
                .offset { IntOffset(offsetX.roundToInt(), offsetY.roundToInt()) }
                .pointerInput(Unit) {
                    detectDragGestures { change, dragAmount ->
                        change.consume()
                        offsetX = (offsetX + dragAmount.x).coerceAtLeast(0f)
                        offsetY = (offsetY + dragAmount.y).coerceAtLeast(0f)
                    }
                }
        ) {
            ComposeSurface(
                color = Color(0xCC0F172A),
                shape = RoundedCornerShape(24.dp),
                tonalElevation = 6.dp
            ) {
                Row(
                    modifier = Modifier.padding(horizontal = 10.dp, vertical = 4.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    TextButton(onClick = { showBar = !showBar }) {
                        val badge = (sessionState as? SessionState.Streaming)?.let { "${it.fps}Hz • ${it.rttMs}ms" } ?: "TabExtend"
                        Text(badge, color = Color(0xFF38BDF8), fontSize = 12.sp, fontWeight = FontWeight.SemiBold)
                    }
                    if (showBar) {
                        IconButton(onClick = {
                            showKeyboardBar = !showKeyboardBar
                            surfaceViewRef?.requestFocus()
                            val imm = context.getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
                            surfaceViewRef?.let { imm.showSoftInput(it, InputMethodManager.SHOW_IMPLICIT) }
                        }) {
                            Icon(Icons.Default.Keyboard, contentDescription = "Keyboard", tint = Color.White)
                        }
                        IconButton(onClick = onOpenSettings) {
                            Icon(Icons.Default.Settings, contentDescription = "Settings", tint = Color.White)
                        }
                        IconButton(onClick = onDisconnect) {
                            Icon(Icons.Default.Close, contentDescription = "Disconnect", tint = Color(0xFFF87171))
                        }
                    }
                }
            }
        }

        // Quick Windows shortcut keys bar when keyboard is active
        if (showKeyboardBar) {
            Row(
                modifier = Modifier
                    .align(Alignment.BottomCenter)
                    .padding(12.dp)
                    .background(Color(0xDD1E293B), RoundedCornerShape(12.dp))
                    .padding(horizontal = 10.dp, vertical = 6.dp),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                ShortcutChip("Esc") { inputController.sendWindowsVirtualKeyTap(0x1B) }
                ShortcutChip("Tab") { inputController.sendWindowsVirtualKeyTap(0x09) }
                ShortcutChip("Win") { inputController.sendWindowsVirtualKeyTap(0x5B) }
                ShortcutChip("Del") { inputController.sendWindowsVirtualKeyTap(0x2E) }
                ShortcutChip("Hide") { showKeyboardBar = false }
            }
        }
    }
}

@Composable
private fun ShortcutChip(label: String, onClick: () -> Unit) {
    Button(onClick = onClick) {
        Text(label, fontSize = 12.sp)
    }
}

@Composable
private fun CenterOverlayCard(text: String, action: @Composable () -> Unit) {
    Box(modifier = Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
        Card(colors = CardDefaults.cardColors(containerColor = Color(0xEE1E293B))) {
            Column(
                modifier = Modifier.padding(24.dp),
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.spacedBy(14.dp)
            ) {
                Text(text, color = Color.White, fontSize = 16.sp, fontWeight = FontWeight.Medium)
                action()
            }
        }
    }
}

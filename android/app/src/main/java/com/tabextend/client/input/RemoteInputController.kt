package com.tabextend.client.input

import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import com.tabextend.client.data.TouchInputMode
import com.tabextend.client.protocol.NormalizedInputEvent
import kotlin.math.cos
import kotlin.math.sin

/**
 * Translates Android Touch, Multi-Touch, Samsung S Pen (pressure/tilt/hover/barrel/eraser),
 * and Keyboard events into normalized TabExtend input batches mapped precisely to the
 * rendered remote desktop viewport inside the tablet screen.
 */
class RemoteInputController(
    private val getViewportSize: () -> Pair<Int, Int>,
    private val getRemoteResolution: () -> Pair<Int, Int>,
    private val getTouchMode: () -> TouchInputMode,
    private val isPenPressureEnabled: () -> Boolean,
    private val isPenHoverEnabled: () -> Boolean,
    private val sendBatch: (List<NormalizedInputEvent>) -> Unit
) {
    private var lastTouchY = 0f
    private var lastTouchX = 0f
    private var isTwoFingerScrolling = false
    private var touchDownTimestamp = 0L
    private var movedBeyondTap = false

    fun handleMotionEvent(view: View, event: MotionEvent): Boolean {
        val toolType = event.getToolType(0)
        return when (toolType) {
            MotionEvent.TOOL_TYPE_STYLUS, MotionEvent.TOOL_TYPE_ERASER -> handleStylus(view, event)
            MotionEvent.TOOL_TYPE_MOUSE -> handleMouse(view, event)
            else -> handleTouch(view, event)
        }
    }

    fun handleHoverEvent(view: View, event: MotionEvent): Boolean {
        val toolType = event.getToolType(0)
        if ((toolType == MotionEvent.TOOL_TYPE_STYLUS || toolType == MotionEvent.TOOL_TYPE_ERASER) && isPenHoverEnabled()) {
            val (nx, ny) = mapToRemoteNormalized(view, event.x, event.y)
            val barrel = (event.buttonState and MotionEvent.BUTTON_STYLUS_PRIMARY) != 0
            val eraser = toolType == MotionEvent.TOOL_TYPE_ERASER
            val flags = NormalizedInputEvent.PEN_IN_RANGE or
                (if (barrel) NormalizedInputEvent.PEN_BARREL else 0) or
                (if (eraser) NormalizedInputEvent.PEN_ERASER else 0)
            val (tx, ty) = computeTiltXY(event)
            sendBatch(
                listOf(
                    NormalizedInputEvent(
                        kind = NormalizedInputEvent.KIND_PEN_SAMPLE,
                        action = NormalizedInputEvent.ACTION_HOVER,
                        pointerId = 1,
                        normalizedX = nx,
                        normalizedY = ny,
                        pressure = 0f,
                        tiltX = tx,
                        tiltY = ty,
                        penFlags = flags
                    )
                )
            )
            return true
        }
        return false
    }

    private fun handleStylus(view: View, event: MotionEvent): Boolean {
        val (nx, ny) = mapToRemoteNormalized(view, event.x, event.y)
        val action = when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> NormalizedInputEvent.ACTION_DOWN
            MotionEvent.ACTION_MOVE -> NormalizedInputEvent.ACTION_MOVE
            MotionEvent.ACTION_UP -> NormalizedInputEvent.ACTION_UP
            MotionEvent.ACTION_CANCEL -> NormalizedInputEvent.ACTION_CANCEL
            else -> return false
        }

        val inContact = action == NormalizedInputEvent.ACTION_DOWN || action == NormalizedInputEvent.ACTION_MOVE
        val barrel = (event.buttonState and MotionEvent.BUTTON_STYLUS_PRIMARY) != 0
        val secondaryBtn = (event.buttonState and MotionEvent.BUTTON_STYLUS_SECONDARY) != 0
        val eraser = event.getToolType(0) == MotionEvent.TOOL_TYPE_ERASER

        val penFlags = NormalizedInputEvent.PEN_IN_RANGE or
            (if (inContact) NormalizedInputEvent.PEN_IN_CONTACT else 0) or
            (if (barrel) NormalizedInputEvent.PEN_BARREL else 0) or
            (if (eraser) NormalizedInputEvent.PEN_ERASER else 0)

        val pressure = if (!inContact) 0f else if (isPenPressureEnabled()) event.pressure.coerceIn(0f, 1f) else 0.5f
        val (tx, ty) = computeTiltXY(event)

        val events = mutableListOf(
            NormalizedInputEvent(
                kind = NormalizedInputEvent.KIND_PEN_SAMPLE,
                action = action,
                pointerId = 1,
                normalizedX = nx,
                normalizedY = ny,
                pressure = pressure,
                tiltX = tx,
                tiltY = ty,
                penFlags = penFlags
            )
        )

        // Secondary stylus button acts as right-click convenience when pressed down.
        if (secondaryBtn && action == NormalizedInputEvent.ACTION_DOWN) {
            events.add(
                NormalizedInputEvent(
                    kind = NormalizedInputEvent.KIND_MOUSE_BUTTON,
                    action = NormalizedInputEvent.ACTION_DOWN,
                    pointerId = 0,
                    normalizedX = nx,
                    normalizedY = ny,
                    buttons = NormalizedInputEvent.BTN_RIGHT
                )
            )
            events.add(
                NormalizedInputEvent(
                    kind = NormalizedInputEvent.KIND_MOUSE_BUTTON,
                    action = NormalizedInputEvent.ACTION_UP,
                    pointerId = 0,
                    normalizedX = nx,
                    normalizedY = ny,
                    buttons = 0
                )
            )
        }

        sendBatch(events)
        return true
    }

    private fun handleTouch(view: View, event: MotionEvent): Boolean {
        if (getTouchMode() == TouchInputMode.MULTI_TOUCH) {
            return handleMultiTouchDirect(view, event)
        }
        return handleTouchMouse(view, event)
    }

    private fun handleMultiTouchDirect(view: View, event: MotionEvent): Boolean {
        val masked = event.actionMasked
        val idx = event.actionIndex
        val list = mutableListOf<NormalizedInputEvent>()

        when (masked) {
            MotionEvent.ACTION_DOWN, MotionEvent.ACTION_POINTER_DOWN -> {
                val (nx, ny) = mapToRemoteNormalized(view, event.getX(idx), event.getY(idx))
                list.add(
                    NormalizedInputEvent(
                        kind = NormalizedInputEvent.KIND_TOUCH_CONTACT,
                        action = NormalizedInputEvent.ACTION_DOWN,
                        pointerId = event.getPointerId(idx),
                        normalizedX = nx,
                        normalizedY = ny,
                        pressure = event.getPressure(idx).coerceIn(0f, 1f)
                    )
                )
            }
            MotionEvent.ACTION_MOVE -> {
                for (p in 0 until event.pointerCount) {
                    val (nx, ny) = mapToRemoteNormalized(view, event.getX(p), event.getY(p))
                    list.add(
                        NormalizedInputEvent(
                            kind = NormalizedInputEvent.KIND_TOUCH_CONTACT,
                            action = NormalizedInputEvent.ACTION_MOVE,
                            pointerId = event.getPointerId(p),
                            normalizedX = nx,
                            normalizedY = ny,
                            pressure = event.getPressure(p).coerceIn(0f, 1f)
                        )
                    )
                }
            }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_POINTER_UP -> {
                val (nx, ny) = mapToRemoteNormalized(view, event.getX(idx), event.getY(idx))
                list.add(
                    NormalizedInputEvent(
                        kind = NormalizedInputEvent.KIND_TOUCH_CONTACT,
                        action = NormalizedInputEvent.ACTION_UP,
                        pointerId = event.getPointerId(idx),
                        normalizedX = nx,
                        normalizedY = ny
                    )
                )
            }
            MotionEvent.ACTION_CANCEL -> {
                for (p in 0 until event.pointerCount) {
                    val (nx, ny) = mapToRemoteNormalized(view, event.getX(p), event.getY(p))
                    list.add(
                        NormalizedInputEvent(
                            kind = NormalizedInputEvent.KIND_TOUCH_CONTACT,
                            action = NormalizedInputEvent.ACTION_CANCEL,
                            pointerId = event.getPointerId(p),
                            normalizedX = nx,
                            normalizedY = ny
                        )
                    )
                }
            }
        }

        if (list.isNotEmpty()) sendBatch(list)
        return true
    }

    private fun handleTouchMouse(view: View, event: MotionEvent): Boolean {
        val (nx, ny) = mapToRemoteNormalized(view, event.x, event.y)
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                lastTouchX = event.x
                lastTouchY = event.y
                isTwoFingerScrolling = false
                movedBeyondTap = false
                touchDownTimestamp = System.currentTimeMillis()
                sendBatch(
                    listOf(
                        NormalizedInputEvent(
                            kind = NormalizedInputEvent.KIND_MOUSE_BUTTON,
                            action = NormalizedInputEvent.ACTION_DOWN,
                            pointerId = 0,
                            normalizedX = nx,
                            normalizedY = ny,
                            buttons = NormalizedInputEvent.BTN_LEFT
                        )
                    )
                )
            }
            MotionEvent.ACTION_POINTER_DOWN -> {
                if (event.pointerCount == 2) {
                    isTwoFingerScrolling = true
                    lastTouchX = (event.getX(0) + event.getX(1)) * 0.5f
                    lastTouchY = (event.getY(0) + event.getY(1)) * 0.5f
                    // Release left drag before two-finger scroll
                    sendBatch(
                        listOf(
                            NormalizedInputEvent(
                                kind = NormalizedInputEvent.KIND_MOUSE_BUTTON,
                                action = NormalizedInputEvent.ACTION_UP,
                                pointerId = 0,
                                normalizedX = nx,
                                normalizedY = ny,
                                buttons = 0
                            )
                        )
                    )
                }
            }
            MotionEvent.ACTION_MOVE -> {
                if (isTwoFingerScrolling && event.pointerCount >= 2) {
                    val cx = (event.getX(0) + event.getX(1)) * 0.5f
                    val cy = (event.getY(0) + event.getY(1)) * 0.5f
                    val dx = (cx - lastTouchX) / 28f
                    val dy = (cy - lastTouchY) / 28f
                    lastTouchX = cx
                    lastTouchY = cy
                    sendBatch(
                        listOf(
                            NormalizedInputEvent(
                                kind = NormalizedInputEvent.KIND_MOUSE_SCROLL,
                                action = NormalizedInputEvent.ACTION_MOVE,
                                pointerId = 0,
                                normalizedX = nx,
                                normalizedY = ny,
                                deltaX = dx,
                                deltaY = dy
                            )
                        )
                    )
                } else {
                    if (kotlin.math.abs(event.x - lastTouchX) > 6 || kotlin.math.abs(event.y - lastTouchY) > 6) {
                        movedBeyondTap = true
                    }
                    sendBatch(
                        listOf(
                            NormalizedInputEvent(
                                kind = NormalizedInputEvent.KIND_MOUSE_MOVE,
                                action = NormalizedInputEvent.ACTION_MOVE,
                                pointerId = 0,
                                normalizedX = nx,
                                normalizedY = ny,
                                buttons = NormalizedInputEvent.BTN_LEFT
                            )
                        )
                    )
                }
            }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                if (!isTwoFingerScrolling) {
                    val elapsed = System.currentTimeMillis() - touchDownTimestamp
                    if (!movedBeyondTap && elapsed >= 550) {
                        // Long press -> right click
                        sendBatch(
                            listOf(
                                NormalizedInputEvent(
                                    kind = NormalizedInputEvent.KIND_MOUSE_BUTTON,
                                    action = NormalizedInputEvent.ACTION_UP,
                                    pointerId = 0, normalizedX = nx, normalizedY = ny, buttons = 0
                                ),
                                NormalizedInputEvent(
                                    kind = NormalizedInputEvent.KIND_MOUSE_BUTTON,
                                    action = NormalizedInputEvent.ACTION_DOWN,
                                    pointerId = 0, normalizedX = nx, normalizedY = ny, buttons = NormalizedInputEvent.BTN_RIGHT
                                ),
                                NormalizedInputEvent(
                                    kind = NormalizedInputEvent.KIND_MOUSE_BUTTON,
                                    action = NormalizedInputEvent.ACTION_UP,
                                    pointerId = 0, normalizedX = nx, normalizedY = ny, buttons = 0
                                )
                            )
                        )
                    } else {
                        sendBatch(
                            listOf(
                                NormalizedInputEvent(
                                    kind = NormalizedInputEvent.KIND_MOUSE_BUTTON,
                                    action = NormalizedInputEvent.ACTION_UP,
                                    pointerId = 0, normalizedX = nx, normalizedY = ny, buttons = 0
                                )
                            )
                        )
                    }
                }
                isTwoFingerScrolling = false
            }
        }
        return true
    }

    private fun handleMouse(view: View, event: MotionEvent): Boolean {
        val (nx, ny) = mapToRemoteNormalized(view, event.x, event.y)
        if (event.actionMasked == MotionEvent.ACTION_SCROLL) {
            val vScroll = event.getAxisValue(MotionEvent.AXIS_VSCROLL)
            val hScroll = event.getAxisValue(MotionEvent.AXIS_HSCROLL)
            sendBatch(
                listOf(
                    NormalizedInputEvent(
                        kind = NormalizedInputEvent.KIND_MOUSE_SCROLL,
                        action = NormalizedInputEvent.ACTION_MOVE,
                        pointerId = 0, normalizedX = nx, normalizedY = ny,
                        deltaX = hScroll, deltaY = vScroll
                    )
                )
            )
            return true
        }

        var buttons = 0
        if ((event.buttonState and MotionEvent.BUTTON_PRIMARY) != 0) buttons = buttons or NormalizedInputEvent.BTN_LEFT
        if ((event.buttonState and MotionEvent.BUTTON_SECONDARY) != 0) buttons = buttons or NormalizedInputEvent.BTN_RIGHT
        if ((event.buttonState and MotionEvent.BUTTON_TERTIARY) != 0) buttons = buttons or NormalizedInputEvent.BTN_MIDDLE

        val kind = if (event.actionMasked == MotionEvent.ACTION_MOVE || event.actionMasked == MotionEvent.ACTION_HOVER_MOVE) {
            NormalizedInputEvent.KIND_MOUSE_MOVE
        } else {
            NormalizedInputEvent.KIND_MOUSE_BUTTON
        }
        sendBatch(
            listOf(
                NormalizedInputEvent(
                    kind = kind,
                    action = NormalizedInputEvent.ACTION_MOVE,
                    pointerId = 0, normalizedX = nx, normalizedY = ny, buttons = buttons
                )
            )
        )
        return true
    }

    fun sendAndroidKeyEvent(event: KeyEvent) {
        val isDown = event.action == KeyEvent.ACTION_DOWN
        if (event.action == KeyEvent.ACTION_MULTIPLE || (isDown && event.unicodeChar > 0 && !event.isCtrlPressed && !event.isAltPressed)) {
            if (event.unicodeChar > 0) {
                sendBatch(
                    listOf(
                        NormalizedInputEvent(
                            kind = NormalizedInputEvent.KIND_UNICODE_TEXT,
                            action = 0, pointerId = 0, normalizedX = 0f, normalizedY = 0f,
                            unicodeCodePoint = event.unicodeChar
                        )
                    )
                )
                return
            }
        }

        val vk = mapAndroidKeyToWindowsVk(event.keyCode) ?: return
        sendBatch(
            listOf(
                NormalizedInputEvent(
                    kind = NormalizedInputEvent.KIND_KEY_EVENT,
                    action = 0, pointerId = 0, normalizedX = 0f, normalizedY = 0f,
                    virtualKey = vk, isKeyDown = isDown
                )
            )
        )
    }

    fun sendWindowsVirtualKeyTap(vk: Int) {
        sendBatch(
            listOf(
                NormalizedInputEvent(
                    kind = NormalizedInputEvent.KIND_KEY_EVENT,
                    action = 0, pointerId = 0, normalizedX = 0f, normalizedY = 0f,
                    virtualKey = vk, isKeyDown = true
                ),
                NormalizedInputEvent(
                    kind = NormalizedInputEvent.KIND_KEY_EVENT,
                    action = 0, pointerId = 0, normalizedX = 0f, normalizedY = 0f,
                    virtualKey = vk, isKeyDown = false
                )
            )
        )
    }

    fun sendTextString(text: String) {
        if (text.isEmpty()) return
        val list = text.codePoints().toArray().map { cp ->
            NormalizedInputEvent(
                kind = NormalizedInputEvent.KIND_UNICODE_TEXT,
                action = 0, pointerId = 0, normalizedX = 0f, normalizedY = 0f,
                unicodeCodePoint = cp
            )
        }
        sendBatch(list)
    }

    private fun mapToRemoteNormalized(view: View, rawX: Float, rawY: Float): Pair<Float, Float> {
        val (vw, vh) = getViewportSize().let { (w, h) ->
            (if (w > 0) w else view.width).toFloat() to (if (h > 0) h else view.height).toFloat()
        }
        val (rw, rh) = getRemoteResolution().let { (w, h) -> w.toFloat() to h.toFloat() }
        if (vw <= 0f || vh <= 0f || rw <= 0f || rh <= 0f) return 0.5f to 0.5f

        val viewAspect = vw / vh
        val remoteAspect = rw / rh

        val renderW: Float
        val renderH: Float
        val offsetX: Float
        val offsetY: Float

        if (viewAspect > remoteAspect) {
            renderH = vh
            renderW = vh * remoteAspect
            offsetX = (vw - renderW) * 0.5f
            offsetY = 0f
        } else {
            renderW = vw
            renderH = vw / remoteAspect
            offsetX = 0f
            offsetY = (vh - renderH) * 0.5f
        }

        val nx = ((rawX - offsetX) / renderW).coerceIn(0f, 1f)
        val ny = ((rawY - offsetY) / renderH).coerceIn(0f, 1f)
        return nx to ny
    }

    private fun computeTiltXY(event: MotionEvent): Pair<Float, Float> {
        val tiltRad = event.getAxisValue(MotionEvent.AXIS_TILT)
        val orientRad = event.getAxisValue(MotionEvent.AXIS_ORIENTATION)
        val tiltDeg = Math.toDegrees(tiltRad.toDouble()).toFloat()
        val tx = (sin(orientRad.toDouble()) * tiltDeg).toFloat().coerceIn(-90f, 90f)
        val ty = (-cos(orientRad.toDouble()) * tiltDeg).toFloat().coerceIn(-90f, 90f)
        return tx to ty
    }

    private fun mapAndroidKeyToWindowsVk(keyCode: Int): Int? = when (keyCode) {
        KeyEvent.KEYCODE_DEL -> 0x08          // VK_BACK
        KeyEvent.KEYCODE_TAB -> 0x09          // VK_TAB
        KeyEvent.KEYCODE_ENTER -> 0x0D        // VK_RETURN
        KeyEvent.KEYCODE_SHIFT_LEFT -> 0xA0
        KeyEvent.KEYCODE_SHIFT_RIGHT -> 0xA1
        KeyEvent.KEYCODE_CTRL_LEFT -> 0xA2
        KeyEvent.KEYCODE_CTRL_RIGHT -> 0xA3
        KeyEvent.KEYCODE_ALT_LEFT -> 0xA4
        KeyEvent.KEYCODE_ALT_RIGHT -> 0xA5
        KeyEvent.KEYCODE_ESCAPE -> 0x1B       // VK_ESCAPE
        KeyEvent.KEYCODE_SPACE -> 0x20        // VK_SPACE
        KeyEvent.KEYCODE_DPAD_LEFT -> 0x25
        KeyEvent.KEYCODE_DPAD_UP -> 0x26
        KeyEvent.KEYCODE_DPAD_RIGHT -> 0x27
        KeyEvent.KEYCODE_DPAD_DOWN -> 0x28
        KeyEvent.KEYCODE_FORWARD_DEL -> 0x2E  // VK_DELETE
        KeyEvent.KEYCODE_META_LEFT -> 0x5B    // VK_LWIN
        in KeyEvent.KEYCODE_0..KeyEvent.KEYCODE_9 -> 0x30 + (keyCode - KeyEvent.KEYCODE_0)
        in KeyEvent.KEYCODE_A..KeyEvent.KEYCODE_Z -> 0x41 + (keyCode - KeyEvent.KEYCODE_A)
        in KeyEvent.KEYCODE_F1..KeyEvent.KEYCODE_F12 -> 0x70 + (keyCode - KeyEvent.KEYCODE_F1)
        else -> null
    }
}

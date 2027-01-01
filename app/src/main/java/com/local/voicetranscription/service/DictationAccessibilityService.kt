package com.local.voicetranscription.service

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.AccessibilityServiceInfo
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.graphics.PixelFormat
import android.graphics.Rect
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.util.Log
import android.view.Gravity
import android.view.LayoutInflater
import android.view.MotionEvent
import android.view.View
import android.view.WindowManager
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import android.view.accessibility.AccessibilityWindowInfo
import android.text.InputType
import android.widget.ImageView
import android.widget.ProgressBar
import android.widget.Toast
import com.local.voicetranscription.R
import com.local.voicetranscription.asr.TinyAsrEngine
import com.local.voicetranscription.polish.SmartPolishEngine
import com.local.voicetranscription.ui.ReactiveWaveformView
import kotlin.math.abs

/**
 * Monitors focused editable text boxes across all apps (SMS, WhatsApp, Signal, browsers, etc.),
 * displays the floating hover button on the right edge, and inserts on-device tinyasr
 * transcriptions directly into the active text field.
 */
class DictationAccessibilityService : AccessibilityService() {

    companion object {
        private const val TAG = "DictationA11yService"
        const val PREFS = "voice_transcription_prefs"
        const val KEY_NEEDS_SYSTEM_OVERLAY = "needs_system_overlay"
        private const val KEY_OVERLAY_X = "overlay_x"
        private const val KEY_OVERLAY_Y = "overlay_y"
        private const val HIDE_DEBOUNCE_MS = 60L
        private val COMMON_PLACEHOLDERS = setOf(
            "message", "text message", "chat", "reply", "comment",
            "caption", "broadcast", "search", "ask anything", "say something"
        )
    }

    private enum class UiState {
        HIDDEN,
        IDLE,
        RECORDING,
        FINALIZING
    }

    private val mainHandler = Handler(Looper.getMainLooper())
    private lateinit var windowManager: WindowManager
    private lateinit var overlayView: View
    private lateinit var overlayParams: WindowManager.LayoutParams

    private lateinit var idleContainer: View
    private lateinit var recordingContainer: View
    private lateinit var btnCancel: View
    private lateinit var btnConfirm: View
    private lateinit var confirmIcon: ImageView
    private lateinit var confirmProgress: ProgressBar
    private lateinit var waveformView: ReactiveWaveformView

    private var overlayAttached = false
    private var uiState = UiState.HIDDEN
    private var lastEditableNode: AccessibilityNodeInfo? = null

    private val hideRunnable = Runnable {
        if (uiState == UiState.IDLE) {
            setUiState(UiState.HIDDEN)
        }
    }

    private val recheckVisibilityRunnable = Runnable {
        if (uiState == UiState.IDLE && !isKeyboardVisible()) {
            setUiState(UiState.HIDDEN)
        }
    }

    override fun onServiceConnected() {
        super.onServiceConnected()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            serviceInfo = serviceInfo?.apply {
                flags = flags or AccessibilityServiceInfo.FLAG_INPUT_METHOD_EDITOR
            }
        }
        windowManager = getSystemService(Context.WINDOW_SERVICE) as WindowManager
        initOverlayView()
        // Pre-extract & warm up tinyasr in the background so first tap is instant
        TinyAsrEngine.getInstance(applicationContext).warmUpAsync()
        Log.i(TAG, "DictationAccessibilityService connected")
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {
        if (event == null) return
        // Never disrupt an active recording or finalization pass
        if (uiState == UiState.RECORDING || uiState == UiState.FINALIZING) return

        val editable = findFocusedEditableNode()
        val imeVisible = isKeyboardVisible()
        if (editable != null && imeVisible) {
            lastEditableNode = editable
            mainHandler.removeCallbacks(hideRunnable)
            if (uiState == UiState.HIDDEN) {
                setUiState(UiState.IDLE)
            }
            // Keyboard slide-down animations start before the IME window is removed;
            // schedule quick follow-up checks so the button hides as soon as the animation finishes.
            if (event.eventType == AccessibilityEvent.TYPE_WINDOWS_CHANGED ||
                event.eventType == AccessibilityEvent.TYPE_WINDOW_STATE_CHANGED
            ) {
                mainHandler.removeCallbacks(recheckVisibilityRunnable)
                mainHandler.postDelayed(recheckVisibilityRunnable, 120L)
                mainHandler.postDelayed(recheckVisibilityRunnable, 280L)
            }
        } else if (uiState == UiState.IDLE) {
            mainHandler.removeCallbacks(recheckVisibilityRunnable)
            mainHandler.removeCallbacks(hideRunnable)
            mainHandler.postDelayed(hideRunnable, HIDE_DEBOUNCE_MS)
        }
    }

    override fun onInterrupt() {
        if (uiState == UiState.RECORDING) {
            cancelDictation()
        }
    }

    override fun onDestroy() {
        mainHandler.removeCallbacksAndMessages(null)
        detachOverlay()
        super.onDestroy()
    }

    private fun initOverlayView() {
        val inflater = LayoutInflater.from(this)
        overlayView = inflater.inflate(R.layout.overlay_dictation, null)

        idleContainer = overlayView.findViewById(R.id.idleContainer)
        recordingContainer = overlayView.findViewById(R.id.recordingContainer)
        btnCancel = overlayView.findViewById(R.id.btnCancel)
        btnConfirm = overlayView.findViewById(R.id.btnConfirm)
        confirmIcon = overlayView.findViewById(R.id.confirmIcon)
        confirmProgress = overlayView.findViewById(R.id.confirmProgress)
        waveformView = overlayView.findViewById(R.id.waveformView)

        val prefs = getSharedPreferences(PREFS, Context.MODE_PRIVATE)
        val dm = resources.displayMetrics
        val defaultX = (4 * dm.density).toInt()
        val defaultY = (dm.heightPixels * 0.44f).toInt()
        val savedX = prefs.getInt(KEY_OVERLAY_X, defaultX)
        val savedY = prefs.getInt(KEY_OVERLAY_Y, defaultY)

        overlayParams = WindowManager.LayoutParams(
            WindowManager.LayoutParams.WRAP_CONTENT,
            WindowManager.LayoutParams.WRAP_CONTENT,
            WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY,
            WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or
                WindowManager.LayoutParams.FLAG_NOT_TOUCH_MODAL or
                WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN,
            PixelFormat.TRANSLUCENT
        ).apply {
            gravity = Gravity.TOP or Gravity.END
            x = savedX
            y = savedY
        }

        setupIdleTouchAndDrag()
        btnCancel.setOnClickListener { cancelDictation() }
        btnConfirm.setOnClickListener { finishDictation() }
    }

    private fun setupIdleTouchAndDrag() {
        val density = resources.displayMetrics.density
        val dragSlop = 10f * density
        var startRawX = 0f
        var startRawY = 0f
        var startParamX = 0
        var startParamY = 0
        var isDragging = false

        idleContainer.setOnTouchListener { v, event ->
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    startRawX = event.rawX
                    startRawY = event.rawY
                    startParamX = overlayParams.x
                    startParamY = overlayParams.y
                    isDragging = false
                    true
                }
                MotionEvent.ACTION_MOVE -> {
                    val dx = event.rawX - startRawX
                    val dy = event.rawY - startRawY
                    if (!isDragging && (abs(dx) > dragSlop || abs(dy) > dragSlop)) {
                        isDragging = true
                    }
                    if (isDragging && overlayAttached) {
                        val dm = resources.displayMetrics
                        val viewW = if (overlayView.width > 0) overlayView.width else (60 * density).toInt()
                        val viewH = if (overlayView.height > 0) overlayView.height else (60 * density).toInt()
                        val minX = (2 * density).toInt()
                        val maxX = (dm.widthPixels - viewW - (2 * density).toInt()).coerceAtLeast(minX)
                        val minY = (36 * density).toInt()
                        val maxY = (dm.heightPixels - viewH - (36 * density).toInt()).coerceAtLeast(minY)

                        // Gravity is TOP | END, so dragging right decreases x and dragging left increases x
                        overlayParams.x = (startParamX - dx.toInt()).coerceIn(minX, maxX)
                        overlayParams.y = (startParamY + dy.toInt()).coerceIn(minY, maxY)
                        windowManager.updateViewLayout(overlayView, overlayParams)
                    }
                    true
                }
                MotionEvent.ACTION_UP -> {
                    if (isDragging) {
                        getSharedPreferences(PREFS, Context.MODE_PRIVATE)
                            .edit()
                            .putInt(KEY_OVERLAY_X, overlayParams.x)
                            .putInt(KEY_OVERLAY_Y, overlayParams.y)
                            .apply()
                    } else {
                        v.performClick()
                        startDictation()
                    }
                    true
                }
                else -> false
            }
        }
    }

    private fun startDictation() {
        if (uiState != UiState.IDLE) return
        // Capture current editable focus before starting
        findFocusedEditableNode()?.let { lastEditableNode = it }

        setUiState(UiState.RECORDING)
        waveformView.startAnimating()

        // Preload Enhanced AI Plus .gguf model concurrently in the background while the user speaks
        val (_, activeLang) = TinyAsrEngine.getInstance(applicationContext).packManager.getActiveSelection()
        SmartPolishEngine.getInstance(applicationContext).warmUpAsync(activeLang)

        DictationForegroundService.startRecording(
            context = this,
            onLevel = { level ->
                waveformView.setAudioLevel(level)
            },
            onError = { message ->
                waveformView.stopAnimating()
                setUiState(UiState.IDLE)
                Toast.makeText(this, message, Toast.LENGTH_SHORT).show()
            }
        )
    }

    @Volatile
    private var cancelFinalizingRequested = false

    private fun cancelDictation() {
        if (uiState == UiState.RECORDING) {
            waveformView.stopAnimating()
            DictationForegroundService.cancelRecording(this)
            setUiState(UiState.IDLE)
        } else if (uiState == UiState.FINALIZING) {
            cancelFinalizingRequested = true
            SmartPolishEngine.getInstance(applicationContext).abortCurrent()
            val stillFocused = findFocusedEditableNode() != null && isKeyboardVisible()
            setUiState(if (stillFocused) UiState.IDLE else UiState.HIDDEN)
        }
    }

    private fun finishDictation() {
        if (uiState != UiState.RECORDING) return
        waveformView.stopAnimating()
        cancelFinalizingRequested = false
        setUiState(UiState.FINALIZING)

        DictationForegroundService.finishRecording(this) { rawTranscript ->
            if (cancelFinalizingRequested) {
                return@finishRecording
            }
            if (rawTranscript.isBlank()) {
                val stillFocused = findFocusedEditableNode() != null && isKeyboardVisible()
                setUiState(if (stillFocused) UiState.IDLE else UiState.HIDDEN)
                return@finishRecording
            }

            val polishEngine = SmartPolishEngine.getInstance(applicationContext)
            if (!polishEngine.isEnabled) {
                insertTextIntoFocusedField(rawTranscript)
                val stillFocused = findFocusedEditableNode() != null && isKeyboardVisible()
                setUiState(if (stillFocused) UiState.IDLE else UiState.HIDDEN)
                return@finishRecording
            }

            val (_, activeLang) = TinyAsrEngine.getInstance(applicationContext)
                .packManager
                .getActiveSelection()
            val multiLine = isFocusedFieldMultiLine()

            polishEngine.polishAsync(
                rawTranscript = rawTranscript,
                activeLang = activeLang,
                isMultiLineField = multiLine
            ) { polished ->
                if (!cancelFinalizingRequested && polished.isNotBlank()) {
                    insertTextIntoFocusedField(polished)
                }
                if (uiState == UiState.FINALIZING) {
                    val stillFocused = findFocusedEditableNode() != null && isKeyboardVisible()
                    setUiState(if (stillFocused) UiState.IDLE else UiState.HIDDEN)
                }
            }
        }
    }

    private fun isFocusedFieldMultiLine(): Boolean {
        val node = findFocusedEditableNode() ?: lastEditableNode ?: return true
        if (node.isMultiLine) return true
        val it = node.inputType
        if (it != 0 && (it and InputType.TYPE_TEXT_FLAG_MULTI_LINE) != 0) return true
        // Single-line search/URL/email bars typically set inputType without MULTI_LINE;
        // messaging apps (WhatsApp, Signal, SMS) almost always expose isMultiLine = true or inputType = 0.
        return it == 0
    }

    private fun setUiState(newState: UiState) {
        uiState = newState
        when (newState) {
            UiState.HIDDEN -> {
                waveformView.stopAnimating()
                detachOverlay()
            }
            UiState.IDLE -> {
                attachOverlayIfNeeded()
                idleContainer.visibility = View.VISIBLE
                recordingContainer.visibility = View.GONE
                confirmIcon.visibility = View.VISIBLE
                confirmProgress.visibility = View.GONE
                btnConfirm.isEnabled = true
                btnCancel.isEnabled = true
            }
            UiState.RECORDING -> {
                attachOverlayIfNeeded()
                idleContainer.visibility = View.GONE
                recordingContainer.visibility = View.VISIBLE
                confirmIcon.visibility = View.VISIBLE
                confirmProgress.visibility = View.GONE
                btnConfirm.isEnabled = true
                btnCancel.isEnabled = true
            }
            UiState.FINALIZING -> {
                attachOverlayIfNeeded()
                idleContainer.visibility = View.GONE
                recordingContainer.visibility = View.VISIBLE
                confirmIcon.visibility = View.GONE
                confirmProgress.visibility = View.VISIBLE
                btnConfirm.isEnabled = false
                // Keep Cancel (✕) enabled during finalizing/polishing so users can abort immediately
                btnCancel.isEnabled = true
            }
        }
    }

    private fun attachOverlayIfNeeded() {
        if (overlayAttached) return
        val prefs = getSharedPreferences(PREFS, Context.MODE_PRIVATE)

        // Primary: TYPE_ACCESSIBILITY_OVERLAY requires no separate "Appear on top" permission
        overlayParams.type = WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY
        try {
            windowManager.addView(overlayView, overlayParams)
            overlayAttached = true
            if (prefs.getBoolean(KEY_NEEDS_SYSTEM_OVERLAY, false)) {
                prefs.edit().putBoolean(KEY_NEEDS_SYSTEM_OVERLAY, false).apply()
            }
            return
        } catch (e: Exception) {
            Log.w(TAG, "TYPE_ACCESSIBILITY_OVERLAY unavailable; falling back to TYPE_APPLICATION_OVERLAY", e)
            prefs.edit().putBoolean(KEY_NEEDS_SYSTEM_OVERLAY, true).apply()
        }

        // Fallback: TYPE_APPLICATION_OVERLAY if device ROM restricts accessibility overlays
        if (Settings.canDrawOverlays(this)) {
            overlayParams.type = WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY
            try {
                windowManager.addView(overlayView, overlayParams)
                overlayAttached = true
            } catch (e: Exception) {
                Log.e(TAG, "Failed to attach fallback overlay", e)
            }
        }
    }

    private fun detachOverlay() {
        if (!overlayAttached) return
        try {
            windowManager.removeView(overlayView)
        } catch (_: Exception) {
        }
        overlayAttached = false
    }

    private fun findFocusedEditableNode(): AccessibilityNodeInfo? {
        val root = rootInActiveWindow ?: return null
        val focused = root.findFocus(AccessibilityNodeInfo.FOCUS_INPUT) ?: return null
        if (!focused.isEditable || focused.isPassword) {
            return null
        }
        return focused
    }

    private fun isKeyboardVisible(): Boolean {
        return try {
            val rect = Rect()
            windows.any { win ->
                if (win.type == AccessibilityWindowInfo.TYPE_INPUT_METHOD) {
                    win.getBoundsInScreen(rect)
                    rect.height() > 50
                } else {
                    false
                }
            }
        } catch (_: Exception) {
            false
        }
    }

    private fun insertTextIntoFocusedField(transcript: String) {
        // Primary on Android 13+ (API 33+): type directly via AccessibilityService InputMethod
        // (same InputConnection.commitText API a real keyboard uses — zero placeholder or WebView quirks)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && insertViaInputMethod(transcript)) {
            return
        }

        val node = findFocusedEditableNode() ?: lastEditableNode
        if (node == null) {
            Toast.makeText(this, "No active text box found", Toast.LENGTH_SHORT).show()
            return
        }

        val rawText = node.text?.toString() ?: ""
        val hintText = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) node.hintText?.toString() else null
        val contentDesc = node.contentDescription?.toString()
        val selStart = node.textSelectionStart
        val selEnd = node.textSelectionEnd

        val existing = if (isGhostPlaceholder(node, rawText, hintText, contentDesc, selStart, selEnd)) {
            ""
        } else {
            rawText
        }

        val (newText, newCursor) = if (selStart >= 0 && selEnd >= selStart && selEnd <= existing.length) {
            val before = existing.substring(0, selStart)
            val after = existing.substring(selEnd)
            val needsLeadingSpace = before.isNotEmpty() && !before.last().isWhitespace()
            val needsTrailingSpace = after.isNotEmpty() && !after.first().isWhitespace()
            val insert = buildString {
                if (needsLeadingSpace) append(' ')
                append(transcript)
                if (needsTrailingSpace) append(' ')
            }
            (before + insert + after) to (before.length + insert.length)
        } else {
            val sep = if (existing.isNotEmpty() && !existing.last().isWhitespace()) " " else ""
            val combined = existing + sep + transcript
            combined to combined.length
        }

        val args = Bundle().apply {
            putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, newText)
        }
        val setOk = node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)

        if (setOk) {
            val selArgs = Bundle().apply {
                putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_START_INT, newCursor)
                putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_END_INT, newCursor)
            }
            node.performAction(AccessibilityNodeInfo.ACTION_SET_SELECTION, selArgs)
        } else {
            // Fallback for custom WebViews / non-standard editors: paste via clipboard & restore
            pasteViaClipboardFallback(node, transcript)
        }
    }

    private fun insertViaInputMethod(transcript: String): Boolean {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) return false
        return try {
            val ic = inputMethod?.currentInputConnection ?: return false
            val surrounding = ic.getSurroundingText(64, 1, 0)
            val before = surrounding?.let {
                val end = minOf(it.selectionStart, it.selectionEnd).coerceIn(0, it.text.length)
                it.text.subSequence(0, end)
            }
            val after = surrounding?.let {
                val start = maxOf(it.selectionStart, it.selectionEnd).coerceIn(0, it.text.length)
                it.text.subSequence(start, it.text.length)
            }
            val needsLeadingSpace = !before.isNullOrEmpty() && !before.last().isWhitespace()
            val needsTrailingSpace = !after.isNullOrEmpty() && !after.first().isWhitespace()
            val formatted = buildString {
                if (needsLeadingSpace) append(' ')
                append(transcript)
                if (needsTrailingSpace) append(' ')
            }
            ic.commitText(formatted, 1, null)
            true
        } catch (e: Exception) {
            Log.w(TAG, "InputMethod commitText fallback triggered", e)
            false
        }
    }

    /**
     * Globally detects placeholder/hint text leaked into AccessibilityNodeInfo.text by custom
     * EditText implementations (e.g., WhatsApp, Telegram, Messenger, Discord, Slack) that forget
     * to set isShowingHintText = true.
     */
    private fun isGhostPlaceholder(
        node: AccessibilityNodeInfo,
        rawText: String,
        hintText: String?,
        contentDesc: String?,
        selStart: Int,
        selEnd: Int
    ): Boolean {
        if (rawText.isEmpty()) return true
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && node.isShowingHintText) return true
        if (!hintText.isNullOrEmpty() && rawText == hintText) return true

        // No cursor/selection in a focused input with short text almost always means a ghost hint
        if (selStart < 0 && selEnd < 0 && rawText.length <= 40) return true

        // Cursor at index 0 (empty box): check contentDescription or universal placeholder labels
        if (selStart <= 0 && selEnd <= 0) {
            if (!contentDesc.isNullOrEmpty() && rawText == contentDesc) return true
            val normalized = rawText.trim().trimEnd('.', '…', ':').lowercase()
            if (normalized in COMMON_PLACEHOLDERS ||
                normalized.startsWith("message ") ||
                normalized.startsWith("type a ") ||
                normalized.startsWith("write a ") ||
                normalized.startsWith("send a ") ||
                normalized.startsWith("add a ")
            ) {
                return true
            }
        }
        return false
    }

    private fun pasteViaClipboardFallback(node: AccessibilityNodeInfo, text: String) {
        val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
        val previousClip = if (cm.hasPrimaryClip()) cm.primaryClip else null

        cm.setPrimaryClip(ClipData.newPlainText("NanoScribe", text))
        node.performAction(AccessibilityNodeInfo.ACTION_PASTE)

        if (previousClip != null) {
            mainHandler.postDelayed({
                try {
                    cm.setPrimaryClip(previousClip)
                } catch (_: Exception) {
                }
            }, 250L)
        }
    }
}

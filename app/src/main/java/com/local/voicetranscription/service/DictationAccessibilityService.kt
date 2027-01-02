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
import android.text.SpannableStringBuilder
import android.text.Spanned
import android.text.style.BackgroundColorSpan
import android.text.style.ForegroundColorSpan
import android.widget.ImageView
import android.widget.ProgressBar
import android.widget.TextView
import android.widget.Toast
import com.local.voicetranscription.R
import com.local.voicetranscription.asr.TinyAsrEngine
import com.local.voicetranscription.polish.RuleBasedCleaner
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
        const val KEY_LIVE_PREVIEW = "live_preview_enabled"
        private const val KEY_OVERLAY_X = "overlay_x"
        private const val KEY_OVERLAY_Y = "overlay_y"
        private const val HIDE_DEBOUNCE_MS = 60L
        private const val HIGHLIGHT_DURATION_MS = 1600L
        private const val HIGHLIGHT_COLOR = 0x70FBBF24.toInt()    // Subtle warm gold highlight bg
        private const val HIGHLIGHT_FG_COLOR = 0xFFFFE082.toInt() // Warm gold highlight text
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

    private lateinit var previewCard: View
    private lateinit var txtPreviewStatus: TextView
    private lateinit var txtPreviewBody: TextView
    private lateinit var idleContainer: View
    private lateinit var recordingContainer: View
    private lateinit var btnCancel: View
    private lateinit var btnConfirm: View
    private lateinit var confirmIcon: ImageView
    private lateinit var confirmProgress: ProgressBar
    private lateinit var waveformView: ReactiveWaveformView

    // Hybrid Mode C per-sentence state
    private val hybridRawSentences = mutableListOf<String>()
    private val hybridPolishedSentences = mutableMapOf<Int, String>()
    private val hybridSentenceCache = mutableMapOf<String, String>()
    // Keyed by 0-based token index in full (untruncated) text -> expiry timestamp
    private val highlightExpiryByIdx = mutableMapOf<Int, Long>()
    private var livePartialDisplay = ""
    private var lastFullDisplayedText = ""
    private var holdingPreviewUntilMs = 0L
    private val clearHighlightRunnable = Runnable { refreshPreviewDisplay() }
    private val dismissPreviewRunnable = Runnable {
        holdingPreviewUntilMs = 0L
        if (uiState == UiState.IDLE) previewCard.visibility = View.GONE
    }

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

        previewCard = overlayView.findViewById(R.id.previewCard)
        txtPreviewStatus = overlayView.findViewById(R.id.txtPreviewStatus)
        txtPreviewBody = overlayView.findViewById(R.id.txtPreviewBody)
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

    private fun isLivePreviewEnabled(): Boolean {
        return getSharedPreferences(PREFS, Context.MODE_PRIVATE).getBoolean(KEY_LIVE_PREVIEW, true)
    }

    private fun readCaretContext(): Pair<String?, String?> {
        val node = findFocusedEditableNode() ?: lastEditableNode
        val appTitle: String? = try {
            val pkg = node?.packageName?.toString()
            if (!pkg.isNullOrBlank()) {
                val ai = packageManager.getApplicationInfo(pkg, 0)
                packageManager.getApplicationLabel(ai).toString()
            } else null
        } catch (_: Exception) {
            null
        }

        val beforeCaret: String? = try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                val ic = inputMethod?.currentInputConnection
                val surrounding = ic?.getSurroundingText(500, 0, 0)
                if (surrounding != null) {
                    val end = minOf(surrounding.selectionStart, surrounding.selectionEnd)
                        .coerceIn(0, surrounding.text.length)
                    surrounding.text.subSequence(0, end).toString().trim().takeLast(500).takeIf { it.isNotEmpty() }
                } else null
            } else null
        } catch (_: Exception) {
            null
        } ?: try {
            if (node != null && !node.isPassword) {
                val raw = node.text?.toString() ?: ""
                val sel = node.textSelectionStart
                val end = if (sel in 1..raw.length) sel else raw.length
                raw.substring(0, end).trim().takeLast(500).takeIf { it.isNotEmpty() }
            } else null
        } catch (_: Exception) {
            null
        }
        return appTitle to beforeCaret
    }

    private fun startDictation() {
        if (uiState != UiState.IDLE) return
        // Capture current editable focus before starting
        findFocusedEditableNode()?.let { lastEditableNode = it }

        hybridRawSentences.clear()
        hybridPolishedSentences.clear()
        hybridSentenceCache.clear()
        highlightExpiryByIdx.clear()
        livePartialDisplay = ""
        lastFullDisplayedText = ""
        holdingPreviewUntilMs = 0L
        mainHandler.removeCallbacks(clearHighlightRunnable)
        mainHandler.removeCallbacks(dismissPreviewRunnable)

        val previewOn = isLivePreviewEnabled()
        if (previewOn) {
            txtPreviewStatus.text = "Listening…"
            txtPreviewBody.text = ""
        }

        setUiState(UiState.RECORDING)
        waveformView.startAnimating()

        val asrEngine = TinyAsrEngine.getInstance(applicationContext)
        val polishEngine = SmartPolishEngine.getInstance(applicationContext)
        val (_, activeLang) = asrEngine.packManager.getActiveSelection()
        polishEngine.warmUpAsync(activeLang)

        val (ctxTitle, ctxBefore) = readCaretContext()
        val hasGguf = polishEngine.isEnabled && polishEngine.getImportedGgufFileName() != null

        asrEngine.streamListener = object : TinyAsrEngine.StreamListener {
            override fun onCommitSentence(index: Int, rawText: String) {
                if (uiState != UiState.RECORDING) return
                while (hybridRawSentences.size <= index) hybridRawSentences.add("")
                hybridRawSentences[index] = rawText

                if (polishEngine.isEnabled) {
                    val ruleCleaned = RuleBasedCleaner.clean(rawText, allowMultiLineLists = false)
                    if (ruleCleaned != rawText) {
                        markDiffWords(rawText, ruleCleaned)
                        hybridPolishedSentences[index] = ruleCleaned
                    }
                    // Hybrid Mode C: asynchronously polish finalized commit sentence via S1-mini
                    if (hasGguf && activeLang.equals("en", ignoreCase = true)) {
                        polishEngine.polishAsync(
                            rawTranscript = rawText,
                            activeLang = activeLang,
                            isMultiLineField = false
                        ) { polished ->
                            if (uiState == UiState.RECORDING || uiState == UiState.FINALIZING) {
                                if (polished.isNotBlank()) {
                                    markDiffWords(hybridPolishedSentences[index] ?: rawText, polished)
                                    hybridPolishedSentences[index] = polished
                                    hybridSentenceCache[rawText.trim()] = polished.trim()
                                    if (previewOn) {
                                        txtPreviewStatus.text = "Enhanced AI Plus"
                                        refreshPreviewDisplay()
                                    }
                                }
                            }
                        }
                    }
                }
                if (previewOn) refreshPreviewDisplay()
            }

            override fun onLiveUpdate(committedText: String, partialText: String) {
                if (uiState != UiState.RECORDING || !previewOn) return
                livePartialDisplay = if (polishEngine.isEnabled && partialText.isNotEmpty()) {
                    RuleBasedCleaner.clean(partialText, allowMultiLineLists = false)
                } else {
                    partialText
                }
                refreshPreviewDisplay()
            }
        }

        DictationForegroundService.startRecording(
            context = this,
            contextTitle = ctxTitle,
            contextBeforeCaret = ctxBefore,
            onLevel = { level ->
                waveformView.setAudioLevel(level)
            },
            onError = { message ->
                asrEngine.streamListener = null
                waveformView.stopAnimating()
                setUiState(UiState.IDLE)
                Toast.makeText(this, message, Toast.LENGTH_SHORT).show()
            }
        )
    }

    private fun markDiffWords(before: String, after: String) {
        // Unified detection now happens inside detectScreenRevisions on full untruncated text.
    }

    private fun detectScreenRevisions(previous: String, current: String) {
        if (previous.isEmpty() || previous == current) return
        val oldTokens = previous.trim().split(Regex("\\s+")).filter { it.isNotEmpty() }
        val newTokens = current.trim().split(Regex("\\s+")).filter { it.isNotEmpty() }
        if (oldTokens.isEmpty() || newTokens.isEmpty()) return

        // 1. Skip identical prefix (immune to scrolling and earlier unchanged sentences)
        var p = 0
        val minLen = minOf(oldTokens.size, newTokens.size)
        while (p < minLen && oldTokens[p] == newTokens[p]) p++
        if (p == oldTokens.size) return // Purely newly spoken words appended at the end — no highlight!

        // 2. Compare only the changed region (up to where oldTokens ended) using LCS so an
        // insertion/deletion never shifts & falsely highlights the rest of the sentence.
        val oldRem = oldTokens.subList(p, oldTokens.size)
        val compareNewLen = minOf(newTokens.size - p, oldRem.size + 4)
        val newRem = newTokens.subList(p, p + compareNewLen)

        // Small DP LCS on the changed tail (typically <= 15 tokens)
        val m = oldRem.size
        val n = newRem.size
        if (m > 80 || n > 80) return
        val dp = Array(m + 1) { IntArray(n + 1) }
        for (i in m - 1 downTo 0) {
            for (j in n - 1 downTo 0) {
                dp[i][j] = if (oldRem[i] == newRem[j]) 1 + dp[i + 1][j + 1]
                else maxOf(dp[i + 1][j], dp[i][j + 1])
            }
        }
        val matchedNew = BooleanArray(n)
        var i = 0
        var j = 0
        while (i < m && j < n) {
            when {
                oldRem[i] == newRem[j] -> { matchedNew[j] = true; i++; j++ }
                dp[i + 1][j] >= dp[i][j + 1] -> i++
                else -> j++
            }
        }

        val now = System.currentTimeMillis()
        var added = false
        for (k in 0 until n) {
            if (!matchedNew[k]) {
                val globalIdx = p + k
                val newT = newRem[k]
                // Skip mid-word growing prefix at the very last spoken token (e.g. "run" -> "running")
                val isGrowingLastWord = (globalIdx == oldTokens.size - 1) &&
                    newT.lowercase().startsWith(oldTokens.last().lowercase()) &&
                    newT.length > oldTokens.last().length &&
                    newT.last().isLetter()
                // Ignore purely appended new words after the last matched old token
                val isAppendedAfterEnd = (p + k >= oldTokens.size) && (k == n - 1 || !matchedNew.sliceArray(k until n).any { it })
                if (!isGrowingLastWord && !isAppendedAfterEnd) {
                    highlightExpiryByIdx[globalIdx] = now + HIGHLIGHT_DURATION_MS
                    added = true
                }
            }
        }

        if (added) {
            mainHandler.removeCallbacks(clearHighlightRunnable)
            mainHandler.postDelayed(clearHighlightRunnable, HIGHLIGHT_DURATION_MS + 80L)
        }
    }

    private fun refreshPreviewDisplay() {
        if (!isLivePreviewEnabled()) return
        if (uiState != UiState.RECORDING && uiState != UiState.FINALIZING && previewCard.visibility != View.VISIBLE) return
        val fullText = buildString {
            for (i in hybridRawSentences.indices) {
                val seg = hybridPolishedSentences[i] ?: hybridRawSentences[i]
                if (seg.isNotBlank()) {
                    if (isNotEmpty()) append(' ')
                    append(seg)
                }
            }
            if (livePartialDisplay.isNotBlank()) {
                if (isNotEmpty()) append(' ')
                append(livePartialDisplay)
            }
        }

        detectScreenRevisions(lastFullDisplayedText, fullText)
        lastFullDisplayedText = fullText

        val now = System.currentTimeMillis()
        highlightExpiryByIdx.entries.removeAll { it.value <= now }

        // Slice to trailing 400 chars while preserving exact token indices from fullText
        val startOffset = (fullText.length - 400).coerceAtLeast(0)
        val visibleText = fullText.substring(startOffset)
        val ssb = SpannableStringBuilder(visibleText)

        if (highlightExpiryByIdx.isNotEmpty()) {
            var tokenIdx = 0
            for (m in Regex("\\S+").findAll(fullText)) {
                if (highlightExpiryByIdx.containsKey(tokenIdx) && m.range.last >= startOffset) {
                    val s = (m.range.first - startOffset).coerceAtLeast(0)
                    val e = (m.range.last + 1 - startOffset).coerceAtMost(visibleText.length)
                    if (e > s) {
                        ssb.setSpan(BackgroundColorSpan(HIGHLIGHT_COLOR), s, e, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
                        ssb.setSpan(ForegroundColorSpan(HIGHLIGHT_FG_COLOR), s, e, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
                    }
                }
                tokenIdx++
            }
        }
        txtPreviewBody.setText(ssb, TextView.BufferType.SPANNABLE)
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
        val asrEngine = TinyAsrEngine.getInstance(applicationContext)
        asrEngine.streamListener = null
        waveformView.stopAnimating()
        cancelFinalizingRequested = false
        setUiState(UiState.FINALIZING)

        val previewOn = isLivePreviewEnabled()
        val polishEngine = SmartPolishEngine.getInstance(applicationContext)
        val hasGguf = polishEngine.isEnabled && polishEngine.getImportedGgufFileName() != null
        if (previewOn) {
            txtPreviewStatus.text = if (hasGguf) "Polishing…" else "Finishing…"
        }

        DictationForegroundService.finishRecording(this) { rawTranscript ->
            if (cancelFinalizingRequested) return@finishRecording
            if (rawTranscript.isBlank()) {
                val stillFocused = findFocusedEditableNode() != null && isKeyboardVisible()
                setUiState(if (stillFocused) UiState.IDLE else UiState.HIDDEN)
                return@finishRecording
            }

            val multiLine = isFocusedFieldMultiLine()
            val finalizeAndInsert: (String) -> Unit = { finalOut ->
                val safeText = if (multiLine) finalOut else finalOut.replace(Regex("\\s*\\n+\\s*"), " ").trim()
                if (!cancelFinalizingRequested && safeText.isNotBlank()) {
                    // Insert IMMEDIATELY with zero artificial delay!
                    insertTextIntoFocusedField(safeText)
                    val stillFocused = findFocusedEditableNode() != null && isKeyboardVisible()
                    if (previewOn && stillFocused) {
                        livePartialDisplay = safeText
                        hybridRawSentences.clear()
                        hybridPolishedSentences.clear()
                        refreshPreviewDisplay()
                        txtPreviewStatus.text = if (highlightExpiryByIdx.isNotEmpty()) "Enhanced AI Applied" else "Done"
                        val holdMs = if (highlightExpiryByIdx.isNotEmpty()) 1600L else 500L
                        holdingPreviewUntilMs = System.currentTimeMillis() + holdMs
                        setUiState(UiState.IDLE)
                        previewCard.visibility = View.VISIBLE
                        mainHandler.removeCallbacks(dismissPreviewRunnable)
                        mainHandler.postDelayed(dismissPreviewRunnable, holdMs)
                    } else if (uiState == UiState.FINALIZING) {
                        setUiState(if (stillFocused) UiState.IDLE else UiState.HIDDEN)
                    }
                } else if (uiState == UiState.FINALIZING) {
                    val stillFocused = findFocusedEditableNode() != null && isKeyboardVisible()
                    setUiState(if (stillFocused) UiState.IDLE else UiState.HIDDEN)
                }
            }

            if (!polishEngine.isEnabled) {
                finalizeAndInsert(rawTranscript)
                return@finishRecording
            }

            val (_, activeLang) = asrEngine.packManager.getActiveSelection()
            // Preserve TinyPar paragraph breaks (\n\n) by polishing paragraph-by-paragraph
            // and reusing any background-polished sentences from Hybrid Mode C!
            val paragraphs = rawTranscript.replace("\r\n", "\n")
                .split(Regex("\\n\\n+"))
                .map { it.trim() }
                .filter { it.isNotEmpty() }

            if (paragraphs.size <= 1) {
                val singlePara = paragraphs.firstOrNull() ?: rawTranscript
                val exactCached = if (hasGguf) hybridSentenceCache[singlePara] else null
                if (exactCached != null) {
                    finalizeAndInsert(exactCached)
                } else {
                    polishEngine.polishAsync(
                        rawTranscript = singlePara,
                        activeLang = activeLang,
                        isMultiLineField = multiLine
                    ) { polished -> finalizeAndInsert(polished) }
                }
            } else {
                // Polish each paragraph sequentially (reusing cached Hybrid Mode C sentences!)
                val results = arrayOfNulls<String>(paragraphs.size)
                fun polishNext(idx: Int) {
                    if (cancelFinalizingRequested) return
                    if (idx >= paragraphs.size) {
                        finalizeAndInsert(results.filterNotNull().joinToString("\n\n"))
                        return
                    }
                    val p = paragraphs[idx]
                    val exact = if (hasGguf) hybridSentenceCache[p] else null
                    if (exact != null) {
                        results[idx] = exact
                        polishNext(idx + 1)
                    } else {
                        polishEngine.polishAsync(
                            rawTranscript = p,
                            activeLang = activeLang,
                            isMultiLineField = multiLine
                        ) { polished ->
                            results[idx] = polished.ifBlank { p }
                            polishNext(idx + 1)
                        }
                    }
                }
                polishNext(0)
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
                if (System.currentTimeMillis() >= holdingPreviewUntilMs) {
                    previewCard.visibility = View.GONE
                }
                idleContainer.visibility = View.VISIBLE
                recordingContainer.visibility = View.GONE
                confirmIcon.visibility = View.VISIBLE
                confirmProgress.visibility = View.GONE
                btnConfirm.isEnabled = true
                btnCancel.isEnabled = true
            }
            UiState.RECORDING -> {
                attachOverlayIfNeeded()
                previewCard.visibility = if (isLivePreviewEnabled()) View.VISIBLE else View.GONE
                idleContainer.visibility = View.GONE
                recordingContainer.visibility = View.VISIBLE
                confirmIcon.visibility = View.VISIBLE
                confirmProgress.visibility = View.GONE
                btnConfirm.isEnabled = true
                btnCancel.isEnabled = true
            }
            UiState.FINALIZING -> {
                attachOverlayIfNeeded()
                previewCard.visibility = if (isLivePreviewEnabled()) View.VISIBLE else View.GONE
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

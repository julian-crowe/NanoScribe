package com.local.voicetranscription.polish

import android.content.Context
import android.net.Uri
import android.os.Handler
import android.os.Looper
import android.provider.OpenableColumns
import android.util.Log
import com.local.voicetranscription.asr.TinyAsrNative
import java.io.File
import java.io.FileOutputStream
import java.util.Locale
import java.util.concurrent.Executors

/**
 * 100% offline post-processing manager for Enhanced Intelligent Processing.
 *
 * Layer 2 (Instant, 0 MB): RuleBasedCleaner strips verbal fillers ("um", "uh"), deduplicates
 * immediate stutters, and formats 3+ item spoken numbered lists when no GGUF model is imported.
 *
 * Layer 3 (Optional local .gguf neural polish): Runs user-imported GGUF models (e.g.,
 * "S1-mini" by "Superwhisper", Gemma-3-1B-it, or Qwen3-0.6B/1.7B) via llama.cpp JNI with
 * pinned system-prompt KV caching, 2-gram Prompt Lookup Decoding, output guardrails, and
 * automatic 5-minute idle RAM unload.
 */
class SmartPolishEngine private constructor(private val appContext: Context) {

    companion object {
        private const val TAG = "SmartPolishEngine"
        private const val PREFS = "nanoscribe_polish_prefs"
        private const val KEY_ENABLED = "enhanced_intelligence_enabled"
        private const val KEY_GGUF_FILE = "active_gguf_file"
        private const val KEY_GGUF_PROFILE = "active_gguf_profile"
        private const val KEY_CUSTOM_WORDS = "personal_dictionary_words"
        private const val IDLE_UNLOAD_MS = 5 * 60 * 1000L // 5 minutes
        private const val CHUNK_THRESHOLD_WORDS = 160
        private const val CHUNK_TARGET_WORDS = 150

        const val GGUF_DOWNLOAD_URL = "https://huggingface.co/superwhisper/s1-mini-GGUF"

        @Volatile
        private var instance: SmartPolishEngine? = null

        fun getInstance(context: Context): SmartPolishEngine {
            return instance ?: synchronized(this) {
                instance ?: SmartPolishEngine(context.applicationContext).also { instance = it }
            }
        }
    }

    private val prefs
        get() = appContext.getSharedPreferences(PREFS, Context.MODE_PRIVATE)

    val polishDir: File
        get() = File(appContext.filesDir, "polish").apply { mkdirs() }

    private val worker = Executors.newSingleThreadExecutor { r ->
        Thread(r, "NanoScribe-Polish").apply {
            priority = Thread.MAX_PRIORITY - 1
        }
    }

    private val mainHandler = Handler(Looper.getMainLooper())
    private var pinned = false
    private var bigCores = 3

    @Volatile
    private var handlePtr = 0L
    @Volatile
    private var cancelRequested = false
    private var loadedFileName: String? = null

    private val idleUnloadRunnable = Runnable {
        worker.execute {
            if (handlePtr != 0L) {
                Log.i(TAG, "Idle timeout reached; unloading GGUF polish model to free RAM")
                LlamaPolishNative.nativeFree(handlePtr)
                handlePtr = 0L
                loadedFileName = null
            }
        }
    }

    /** Off by default so NanoScribe ships as standard TinyASR out of the box. */
    var isEnabled: Boolean
        get() = prefs.getBoolean(KEY_ENABLED, false)
        set(value) {
            prefs.edit().putBoolean(KEY_ENABLED, value).apply()
            if (!value) {
                unloadAsync()
            }
        }

    var customDictionaryWords: String
        get() = prefs.getString(KEY_CUSTOM_WORDS, "") ?: ""
        set(value) {
            prefs.edit().putString(KEY_CUSTOM_WORDS, value.trim()).apply()
        }

    fun getImportedGgufFileName(): String? {
        val name = prefs.getString(KEY_GGUF_FILE, null) ?: return null
        val file = File(polishDir, name)
        return if (file.exists() && file.length() > 1024L) name else null
    }

    fun getImportedGgufSummary(): String {
        val name = getImportedGgufFileName() ?: return "Built-in Fast Rule Engine (0 MB • <1 ms) — import an optional .gguf model for full AI rewrite & error correction"
        val file = File(polishDir, name)
        val sizeMb = file.length() / (1024L * 1024L)
        val profileLabel = when (prefs.getInt(KEY_GGUF_PROFILE, 2)) {
            0 -> "\"S1-mini\" by \"Superwhisper\""
            1 -> "Gemma Profile"
            else -> "Qwen / ChatML Profile"
        }
        return "Active AI Model: $name (${sizeMb} MB • $profileLabel)"
    }

    fun importGgufAsync(uri: Uri, onResult: (success: Boolean, message: String) -> Unit) {
        worker.execute {
            try {
                ensurePinnedOnWorker()
                val rawName = resolveDisplayName(uri) ?: "polish_model.gguf"
                if (!rawName.lowercase(Locale.ROOT).endsWith(".gguf")) {
                    mainHandler.post {
                        onResult(false, "Please select a valid .gguf model file")
                    }
                    return@execute
                }

                val cleanName = rawName.replace(Regex("[^a-zA-Z0-9._-]"), "_")
                val outFile = File(polishDir, cleanName)
                val tmpFile = File(polishDir, "$cleanName.importing.tmp")

                val input = appContext.contentResolver.openInputStream(uri)
                    ?: throw IllegalStateException("Could not open selected .gguf file")

                input.use { src ->
                    FileOutputStream(tmpFile).use { dst ->
                        val buf = ByteArray(131072)
                        while (true) {
                            val n = src.read(buf)
                            if (n <= 0) break
                            dst.write(buf, 0, n)
                        }
                        dst.flush()
                    }
                }

                // Validate GGUF header & architecture load
                val testPtr = LlamaPolishNative.nativeLoad(tmpFile.absolutePath, bigCores)
                if (testPtr == 0L) {
                    tmpFile.delete()
                    mainHandler.post {
                        onResult(false, "Invalid or unsupported .gguf file")
                    }
                    return@execute
                }
                val detectedProfile = LlamaPolishNative.nativeGetProfile(testPtr)

                // Unload any previously loaded GGUF and delete previous file to save storage
                if (handlePtr != 0L) {
                    LlamaPolishNative.nativeFree(handlePtr)
                    handlePtr = 0L
                    loadedFileName = null
                }
                getImportedGgufFileName()?.let { oldName ->
                    if (oldName != cleanName) {
                        File(polishDir, oldName).delete()
                    }
                }

                if (outFile.exists()) outFile.delete()
                if (!tmpFile.renameTo(outFile)) {
                    LlamaPolishNative.nativeFree(testPtr)
                    tmpFile.delete()
                    throw IllegalStateException("Failed to finalize .gguf import")
                }

                // Reload from final path so handle stays warm
                LlamaPolishNative.nativeFree(testPtr)
                prefs.edit()
                    .putString(KEY_GGUF_FILE, cleanName)
                    .putInt(KEY_GGUF_PROFILE, detectedProfile)
                    .apply()

                if (isEnabled) {
                    handlePtr = LlamaPolishNative.nativeLoad(outFile.absolutePath, bigCores)
                    if (handlePtr != 0L) {
                        loadedFileName = cleanName
                        scheduleIdleUnload()
                    }
                }

                mainHandler.post {
                    onResult(
                        true,
                        "Imported $cleanName. Tip: You can delete the copy in Downloads to save space."
                    )
                }
            } catch (e: Exception) {
                Log.e(TAG, "GGUF import failed", e)
                mainHandler.post {
                    onResult(false, "Import failed: ${e.message ?: "unknown error"}")
                }
            }
        }
    }

    fun removeGgufAsync(onDone: () -> Unit) {
        worker.execute {
            cancelIdleUnload()
            if (handlePtr != 0L) {
                LlamaPolishNative.nativeFree(handlePtr)
                handlePtr = 0L
                loadedFileName = null
            }
            getImportedGgufFileName()?.let { name ->
                File(polishDir, name).delete()
            }
            polishDir.listFiles()?.forEach { it.delete() }
            prefs.edit()
                .remove(KEY_GGUF_FILE)
                .remove(KEY_GGUF_PROFILE)
                .apply()
            mainHandler.post { onDone() }
        }
    }

    fun abortCurrent() {
        cancelRequested = true
        val ptr = handlePtr
        if (ptr != 0L) {
            LlamaPolishNative.nativeAbort(ptr)
        }
    }

    fun unloadAsync() {
        cancelIdleUnload()
        worker.execute {
            if (handlePtr != 0L) {
                LlamaPolishNative.nativeFree(handlePtr)
                handlePtr = 0L
                loadedFileName = null
            }
        }
    }

    /**
     * Preloads the imported .gguf model and pins the system-prompt KV prefix on the dedicated
     * polish background thread as soon as dictation starts, so the model is already hot in RAM
     * by the time the user finishes speaking. No-op if disabled, non-English, or no .gguf imported.
     */
    fun warmUpAsync(activeLang: String) {
        if (!isEnabled || !activeLang.equals("en", ignoreCase = true)) return
        val ggufName = getImportedGgufFileName() ?: return
        if (handlePtr != 0L && loadedFileName == ggufName) {
            cancelIdleUnload()
            return
        }

        cancelIdleUnload()
        worker.execute {
            ensurePinnedOnWorker()
            if (handlePtr != 0L && loadedFileName == ggufName) return@execute
            val ggufFile = File(polishDir, ggufName)
            if (!ggufFile.exists()) return@execute
            if (handlePtr != 0L) {
                LlamaPolishNative.nativeFree(handlePtr)
                handlePtr = 0L
                loadedFileName = null
            }
            handlePtr = LlamaPolishNative.nativeLoad(ggufFile.absolutePath, bigCores)
            loadedFileName = if (handlePtr != 0L) ggufName else null
            if (handlePtr != 0L) {
                scheduleIdleUnload()
            }
        }
    }

    /**
     * Post-processes a raw TinyASR transcript if Enhanced Intelligent Processing is ON and the
     * active language is English. Returns "" if aborted by the user so cancelled dictations are
     * never inserted.
     */
    fun polishAsync(
        rawTranscript: String,
        activeLang: String,
        isMultiLineField: Boolean,
        onDone: (String) -> Unit
    ) {
        if (!isEnabled || rawTranscript.isBlank() || !activeLang.equals("en", ignoreCase = true)) {
            mainHandler.post { onDone(rawTranscript) }
            return
        }

        val ggufName = getImportedGgufFileName()
        if (ggufName == null) {
            val cleaned = RuleBasedCleaner.clean(rawTranscript, allowMultiLineLists = isMultiLineField)
            mainHandler.post { onDone(cleaned) }
            return
        }

        cancelRequested = false
        cancelIdleUnload()
        worker.execute {
            if (cancelRequested) {
                mainHandler.post { onDone("") }
                return@execute
            }
            ensurePinnedOnWorker()
            val ggufFile = File(polishDir, ggufName)
            if (!ggufFile.exists()) {
                val fallback = RuleBasedCleaner.clean(rawTranscript, allowMultiLineLists = isMultiLineField)
                mainHandler.post { onDone(fallback) }
                return@execute
            }

            if (handlePtr == 0L || loadedFileName != ggufName) {
                if (handlePtr != 0L) {
                    LlamaPolishNative.nativeFree(handlePtr)
                    handlePtr = 0L
                }
                handlePtr = LlamaPolishNative.nativeLoad(ggufFile.absolutePath, bigCores)
                loadedFileName = if (handlePtr != 0L) ggufName else null
            }

            if (handlePtr == 0L) {
                val fallback = RuleBasedCleaner.clean(rawTranscript, allowMultiLineLists = isMultiLineField)
                mainHandler.post { onDone(fallback) }
                return@execute
            }

            val chunks = splitIntoPolishChunks(rawTranscript)
            val polishedParts = ArrayList<String>(chunks.size)

            for (chunk in chunks) {
                if (cancelRequested) {
                    scheduleIdleUnload()
                    mainHandler.post { onDone("") }
                    return@execute
                }
                val allowLists = isMultiLineField && RuleBasedCleaner.hasListCues(chunk)
                val wordCount = countWords(chunk)
                val maxTokens = (wordCount * 2 + 32).coerceIn(32, 384)

                val rawOut = LlamaPolishNative.nativeRun(handlePtr, chunk, allowLists, maxTokens)
                if (cancelRequested || rawOut == "__ABORTED__") {
                    scheduleIdleUnload()
                    mainHandler.post { onDone("") }
                    return@execute
                }
                polishedParts.add(sanitizeModelOutput(rawOut, chunk, isMultiLineField))
            }

            scheduleIdleUnload()
            val joined = polishedParts
                .filter { it.isNotBlank() }
                .joinToString(if (isMultiLineField) "\n\n" else " ")
                .trim()
            mainHandler.post { onDone(joined) }
        }
    }

    private fun countWords(text: String): Int {
        val trimmed = text.trim()
        if (trimmed.isEmpty()) return 0
        return trimmed.split(Regex("\\s+")).size
    }

    /**
     * Keeps normal dictations (<= 160 words) as a single pass with zero overhead.
     * Splits long monologues (> 160 words) on sentence boundaries (falling back to word boundaries
     * for unpunctuated run-ons) into ~150-word chunks so llama.cpp never hits n_ctx or truncates.
     */
    private fun splitIntoPolishChunks(text: String): List<String> {
        if (countWords(text) <= CHUNK_THRESHOLD_WORDS) {
            return listOf(text)
        }

        val sentences = text.trim().split(Regex("(?<=[.!?])\\s+"))
        val chunks = mutableListOf<String>()
        val current = StringBuilder()
        var currentWords = 0

        for (sentence in sentences) {
            val sWords = countWords(sentence)
            if (sWords == 0) continue

            if (sWords > CHUNK_THRESHOLD_WORDS) {
                if (current.isNotEmpty()) {
                    chunks.add(current.toString().trim())
                    current.clear()
                    currentWords = 0
                }
                val words = sentence.trim().split(Regex("\\s+"))
                var idx = 0
                while (idx < words.size) {
                    val end = minOf(idx + CHUNK_TARGET_WORDS, words.size)
                    chunks.add(words.subList(idx, end).joinToString(" "))
                    idx = end
                }
                continue
            }

            if (currentWords > 0 && currentWords + sWords > CHUNK_TARGET_WORDS) {
                chunks.add(current.toString().trim())
                current.clear()
                currentWords = 0
            }

            if (current.isNotEmpty()) current.append(' ')
            current.append(sentence)
            currentWords += sWords
        }

        if (current.isNotEmpty()) {
            chunks.add(current.toString().trim())
        }
        return if (chunks.isEmpty()) listOf(text) else chunks
    }

    private fun sanitizeModelOutput(
        modelOutput: String,
        rawTranscript: String,
        isMultiLineField: Boolean
    ): String {
        var cleaned = modelOutput
            .replace(Regex("(?s)<think>.*?</think>"), "")
            .replace("<|im_end|>", "")
            .replace("<end_of_turn>", "")
            .trim()

        if (cleaned.startsWith("\"") && cleaned.endsWith("\"") && cleaned.length >= 2 && !rawTranscript.startsWith("\"")) {
            cleaned = cleaned.substring(1, cleaned.length - 1).trim()
        }

        val maxAllowedLen = (rawTranscript.length * 1.6).toInt() + 40
        val inputWordCount = countWords(rawTranscript)
        val tooShort = inputWordCount >= 25 && cleaned.length < (rawTranscript.length * 0.45).toInt()

        if (cleaned.isBlank() ||
            tooShort ||
            cleaned.length > maxAllowedLen ||
            looksLikeConversationalReply(cleaned, rawTranscript)
        ) {
            Log.w(TAG, "Guardrail rejected LLM output (tooShort=$tooShort); falling back to RuleBasedCleaner")
            return RuleBasedCleaner.clean(rawTranscript, allowMultiLineLists = isMultiLineField)
        }

        return if (!isMultiLineField) {
            cleaned.replace(Regex("\\s*\\n+\\s*"), " ").trim()
        } else {
            cleaned
        }
    }

    private fun looksLikeConversationalReply(output: String, rawInput: String): Boolean {
        val outLow = output.lowercase(Locale.ROOT)
        val inLow = rawInput.lowercase(Locale.ROOT)
        val forbiddenPrefixes = listOf(
            "sure,", "sure!", "here is the cleaned", "here's the cleaned",
            "cleaned transcript:", "i'm sorry", "i am sorry", "i cannot", "i can't",
            "as an ai"
        )
        return forbiddenPrefixes.any { prefix ->
            outLow.startsWith(prefix) && !inLow.startsWith(prefix)
        }
    }

    private fun ensurePinnedOnWorker() {
        if (!pinned) {
            val detected = TinyAsrNative.nativePinBigCores()
            bigCores = if (detected > 0) detected.coerceIn(1, 6) else 2
            pinned = true
        }
    }

    private fun resolveDisplayName(uri: Uri): String? {
        return try {
            appContext.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { c ->
                if (c.moveToFirst()) c.getString(0) else null
            }
        } catch (_: Exception) {
            uri.lastPathSegment
        }
    }

    private fun scheduleIdleUnload() {
        mainHandler.removeCallbacks(idleUnloadRunnable)
        mainHandler.postDelayed(idleUnloadRunnable, IDLE_UNLOAD_MS)
    }

    private fun cancelIdleUnload() {
        mainHandler.removeCallbacks(idleUnloadRunnable)
    }
}

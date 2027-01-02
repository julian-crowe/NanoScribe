package com.local.voicetranscription.asr

import android.content.Context
import android.net.Uri
import android.os.Handler
import android.os.Looper
import android.util.Log
import org.json.JSONArray
import java.io.File
import java.io.FileOutputStream
import java.util.concurrent.Callable
import java.util.concurrent.Executors

/**
 * Thread-safe manager around the native tinyasr engine.
 * - Runs all inference on a single dedicated worker thread pinned to the phone's big/prime cores.
 * - Supports bundled English pack + any user-imported offline .tzf/.tzf.gz language packs.
 * - Loads only one active model (~120 MiB RAM) at a time and auto-unloads after 10 minutes idle.
 */
class TinyAsrEngine private constructor(private val appContext: Context) {

    companion object {
        private const val TAG = "TinyAsrEngine"
        private const val BEAM_WIDTH = 4 // Full-context beam=4 for maximum accuracy
        private const val IDLE_UNLOAD_MS = 10 * 60 * 1000L // 10 minutes

        @Volatile
        private var instance: TinyAsrEngine? = null

        fun getInstance(context: Context): TinyAsrEngine {
            return instance ?: synchronized(this) {
                instance ?: TinyAsrEngine(context.applicationContext).also { instance = it }
            }
        }
    }

    val packManager = ModelPackManager(appContext)

    private val worker = Executors.newSingleThreadExecutor { r ->
        Thread(r, "TinyAsr-BigCore").apply {
            priority = Thread.MAX_PRIORITY - 1
        }
    }

    private val mainHandler = Handler(Looper.getMainLooper())
    private val idleUnloadRunnable = Runnable {
        worker.execute {
            if (sessionPtr == 0L && modelsPtr != 0L) {
                Log.i(TAG, "Idle timeout reached; unloading tinyasr model to free RAM")
                TinyAsrNative.nativeFreeModels(modelsPtr)
                modelsPtr = 0L
                loadedModelFile = null
            }
        }
    }

    interface StreamListener {
        fun onCommitSentence(index: Int, rawText: String)
        fun onLiveUpdate(committedText: String, partialText: String)
    }

    @Volatile
    var streamListener: StreamListener? = null

    private var pinned = false
    private var bigCores = 2
    private var modelsPtr = 0L
    private var loadedModelFile: String? = null
    private var sessionPtr = 0L
    private val committedWords = mutableListOf<WordToken>()
    private var commitSentenceCount = 0
    private var lastPartialText = ""

    private data class WordToken(val text: String, val join: Boolean)

    fun warmUpAsync(onReady: ((Boolean) -> Unit)? = null) {
        worker.execute {
            val ok = ensureLoadedOnWorker()
            if (ok) scheduleIdleUnload()
            onReady?.let { cb -> mainHandler.post { cb(ok) } }
        }
    }

    fun switchLanguageAsync(packFileName: String, langCode: String, onDone: (Boolean) -> Unit) {
        packManager.setActiveSelection(packFileName, langCode)
        worker.execute {
            val ok = ensureLoadedOnWorker()
            if (ok) scheduleIdleUnload()
            mainHandler.post { onDone(ok) }
        }
    }

    fun importPackAsync(uri: Uri, onResult: (success: Boolean, message: String) -> Unit) {
        worker.execute {
            try {
                ensureBundledAssetsExtracted()
                val stagedFile = packManager.stagePackFromUri(uri)
                val vadFile = packManager.getVadFile()

                val testPtr = TinyAsrNative.nativeLoadModels(
                    stagedFile.absolutePath,
                    vadFile.absolutePath,
                    bigCores
                )
                if (testPtr == 0L) {
                    stagedFile.delete()
                    mainHandler.post {
                        onResult(false, "Invalid or incompatible tinyasr model file (.tzf / .tzf.gz)")
                    }
                    return@execute
                }

                val langs = TinyAsrNative.nativeGetModelLangs(testPtr).filter { it.isNotBlank() }
                TinyAsrNative.nativeFreeModels(testPtr)

                if (langs.isEmpty()) {
                    stagedFile.delete()
                    mainHandler.post { onResult(false, "Model contains no recognizable languages") }
                    return@execute
                }

                packManager.registerPack(stagedFile.name, langs)
                packManager.setActiveSelection(stagedFile.name, langs.first())
                ensureLoadedOnWorker()
                scheduleIdleUnload()

                mainHandler.post {
                    onResult(true, "Imported ${stagedFile.name} (${langs.joinToString(", ")})")
                }
            } catch (e: Exception) {
                Log.e(TAG, "Import failed", e)
                mainHandler.post { onResult(false, "Import failed: ${e.message ?: "unknown error"}") }
            }
        }
    }

    fun removePackAsync(packFileName: String, onDone: (Boolean) -> Unit) {
        worker.execute {
            if (loadedModelFile == packFileName && modelsPtr != 0L && sessionPtr == 0L) {
                TinyAsrNative.nativeFreeModels(modelsPtr)
                modelsPtr = 0L
                loadedModelFile = null
            }
            val removed = packManager.removePack(packFileName)
            if (removed) ensureLoadedOnWorker()
            mainHandler.post { onDone(removed) }
        }
    }

    fun startSession(contextTitle: String? = null, contextBeforeCaret: String? = null): Boolean {
        cancelIdleUnload()
        return try {
            worker.submit(Callable {
                if (!ensureLoadedOnWorker()) return@Callable false
                if (sessionPtr != 0L) {
                    TinyAsrNative.nativeSessionFree(sessionPtr)
                    sessionPtr = 0L
                }
                committedWords.clear()
                commitSentenceCount = 0
                lastPartialText = ""
                val (_, activeLang) = packManager.getActiveSelection()
                sessionPtr = TinyAsrNative.nativeSessionNew(modelsPtr, activeLang, BEAM_WIDTH)
                if (sessionPtr != 0L) {
                    val customWords = com.local.voicetranscription.polish.SmartPolishEngine
                        .getInstance(appContext)
                        .customDictionaryWords
                    val titleArg = contextTitle?.takeIf { it.isNotBlank() }
                    val descArg = contextBeforeCaret?.takeIf { it.isNotBlank() }
                    val capArg = customWords.takeIf { it.isNotBlank() }
                    if (titleArg != null || descArg != null || capArg != null) {
                        TinyAsrNative.nativeSessionSetContext(sessionPtr, titleArg, descArg, capArg)
                    }
                }
                sessionPtr != 0L
            }).get()
        } catch (e: Exception) {
            Log.e(TAG, "startSession failed", e)
            false
        }
    }

    fun pushAudioAsync(pcm: FloatArray, count: Int) {
        worker.execute {
            val ptr = sessionPtr
            if (ptr == 0L) return@execute
            val json = TinyAsrNative.nativeSessionPush(ptr, pcm, count)
            parseEvents(json)
        }
    }

    fun finishSession(): String {
        return try {
            val result = worker.submit(Callable {
                val ptr = sessionPtr
                if (ptr == 0L) return@Callable ""
                val json = TinyAsrNative.nativeSessionFinish(ptr)
                parseEvents(json)
                TinyAsrNative.nativeSessionFree(ptr)
                sessionPtr = 0L
                buildFinalText()
            }).get()
            scheduleIdleUnload()
            result
        } catch (e: Exception) {
            Log.e(TAG, "finishSession failed", e)
            scheduleIdleUnload()
            ""
        }
    }

    fun cancelSession() {
        worker.execute {
            if (sessionPtr != 0L) {
                TinyAsrNative.nativeSessionFree(sessionPtr)
                sessionPtr = 0L
            }
            committedWords.clear()
            scheduleIdleUnload()
        }
    }

    private fun ensureBundledAssetsExtracted() {
        val modelDir = packManager.modelsDir
        copyAssetIfNeeded(ModelPackManager.BUNDLED_ASR_FILE, File(modelDir, ModelPackManager.BUNDLED_ASR_FILE))
        copyAssetIfNeeded(ModelPackManager.VAD_FILE, packManager.getVadFile())
        try {
            copyAssetIfNeeded(ModelPackManager.PARA_FILE, packManager.getParaFile())
        } catch (e: Exception) {
            Log.w(TAG, "tinypar asset extraction skipped: ${e.message}")
        }
    }

    private fun ensureLoadedOnWorker(): Boolean {
        if (!pinned) {
            val detected = TinyAsrNative.nativePinBigCores()
            bigCores = if (detected > 0) detected.coerceIn(1, 4) else 2
            pinned = true
        }

        try {
            ensureBundledAssetsExtracted()
        } catch (e: Exception) {
            Log.e(TAG, "Model extraction failed", e)
            return false
        }

        val (targetPack, _) = packManager.getActiveSelection()
        if (modelsPtr != 0L && loadedModelFile == targetPack) {
            return true
        }

        if (modelsPtr != 0L) {
            TinyAsrNative.nativeFreeModels(modelsPtr)
            modelsPtr = 0L
            loadedModelFile = null
        }

        val asrFile = File(packManager.modelsDir, targetPack)
        val vadFile = packManager.getVadFile()

        val t0 = System.currentTimeMillis()
        modelsPtr = TinyAsrNative.nativeLoadModels(
            asrFile.absolutePath,
            vadFile.absolutePath,
            bigCores
        )
        val dt = System.currentTimeMillis() - t0
        if (modelsPtr == 0L) {
            Log.e(TAG, "Failed to load tinyasr model: $targetPack")
            return false
        }

        loadedModelFile = targetPack
        val paraFile = packManager.getParaFile()
        if (paraFile.exists() && paraFile.length() > 1024) {
            TinyAsrNative.nativeSetParaFile(modelsPtr, paraFile.absolutePath)
        }
        val langs = TinyAsrNative.nativeGetModelLangs(modelsPtr).filter { it.isNotBlank() }
        if (langs.isNotEmpty()) {
            packManager.registerPack(targetPack, langs)
        }
        Log.i(TAG, "tinyasr model '$targetPack' ready in ${dt}ms (threads=$bigCores, langs=$langs)")
        return true
    }

    private fun copyAssetIfNeeded(assetName: String, outFile: File) {
        if (outFile.exists() && outFile.length() > 1024) return
        val tmpFile = File(outFile.parentFile, "${outFile.name}.tmp")
        appContext.assets.open(assetName).use { input ->
            FileOutputStream(tmpFile).use { out ->
                val buf = ByteArray(65536)
                while (true) {
                    val read = input.read(buf)
                    if (read <= 0) break
                    out.write(buf, 0, read)
                }
                out.flush()
            }
        }
        if (outFile.exists()) outFile.delete()
        if (!tmpFile.renameTo(outFile)) {
            throw IllegalStateException("Failed to rename ${tmpFile.name} to ${outFile.name}")
        }
    }

    private fun copyGzipAssetIfNeeded(assetName: String, outFile: File) {
        if (outFile.exists() && outFile.length() > 1024) return
        val tmpFile = File(outFile.parentFile, "${outFile.name}.tmp")
        appContext.assets.open(assetName).use { raw ->
            java.util.zip.GZIPInputStream(raw).use { gz ->
                FileOutputStream(tmpFile).use { out ->
                    val buf = ByteArray(65536)
                    while (true) {
                        val read = gz.read(buf)
                        if (read <= 0) break
                        out.write(buf, 0, read)
                    }
                    out.flush()
                }
            }
        }
        if (outFile.exists()) outFile.delete()
        if (!tmpFile.renameTo(outFile)) {
            throw IllegalStateException("Failed to rename ${tmpFile.name} to ${outFile.name}")
        }
    }

    private fun parseEvents(jsonStr: String) {
        if (jsonStr.isBlank() || jsonStr == "[]") return
        try {
            val arr = JSONArray(jsonStr)
            var dirty = false
            for (i in 0 until arr.length()) {
                val obj = arr.optJSONObject(i) ?: continue
                when (obj.optString("type")) {
                    "commit" -> {
                        val words = obj.optJSONArray("words") ?: continue
                        val chunkTokens = mutableListOf<WordToken>()
                        for (j in 0 until words.length()) {
                            val w = words.optJSONObject(j) ?: continue
                            val text = w.optString("text", "")
                            if (text.isNotEmpty()) {
                                val tok = WordToken(text, w.optBoolean("join", false))
                                committedWords.add(tok)
                                chunkTokens.add(tok)
                            }
                        }
                        if (chunkTokens.isNotEmpty()) {
                            val chunkText = joinTokens(chunkTokens)
                            val idx = commitSentenceCount++
                            lastPartialText = ""
                            dirty = true
                            val listener = streamListener
                            if (listener != null && chunkText.isNotEmpty()) {
                                mainHandler.post { listener.onCommitSentence(idx, chunkText) }
                            }
                        }
                    }
                    "partial" -> {
                        val open = readWordArray(obj.optJSONArray("open"))
                        val tail = readWordArray(obj.optJSONArray("tail"))
                        val combined = joinTokens(open + tail)
                        if (combined != lastPartialText) {
                            lastPartialText = combined
                            dirty = true
                        }
                    }
                    "replace" -> {
                        val words = obj.optJSONArray("words") ?: continue
                        committedWords.clear()
                        for (j in 0 until words.length()) {
                            val w = words.optJSONObject(j) ?: continue
                            val text = w.optString("text", "")
                            if (text.isNotEmpty()) {
                                committedWords.add(WordToken(text, w.optBoolean("join", false)))
                            }
                        }
                        lastPartialText = ""
                        dirty = true
                    }
                }
            }
            if (dirty) {
                val listener = streamListener
                if (listener != null) {
                    val committedSnapshot = joinTokens(committedWords)
                    val partialSnapshot = lastPartialText
                    mainHandler.post { listener.onLiveUpdate(committedSnapshot, partialSnapshot) }
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "Failed to parse tinyasr event JSON: $jsonStr", e)
        }
    }

    private fun readWordArray(arr: JSONArray?): List<WordToken> {
        if (arr == null) return emptyList()
        val list = mutableListOf<WordToken>()
        for (j in 0 until arr.length()) {
            val w = arr.optJSONObject(j) ?: continue
            val text = w.optString("text", "")
            if (text.isNotEmpty()) {
                list.add(WordToken(text, w.optBoolean("join", false)))
            }
        }
        return list
    }

    private fun joinTokens(tokens: List<WordToken>): String {
        val sb = StringBuilder()
        for (token in tokens) {
            if (sb.isNotEmpty() && !token.join && !sb.endsWith("\n")) {
                sb.append(' ')
            }
            sb.append(token.text)
        }
        return sb.toString().trim()
    }

    private fun buildFinalText(): String = joinTokens(committedWords)

    private fun scheduleIdleUnload() {
        mainHandler.removeCallbacks(idleUnloadRunnable)
        mainHandler.postDelayed(idleUnloadRunnable, IDLE_UNLOAD_MS)
    }

    private fun cancelIdleUnload() {
        mainHandler.removeCallbacks(idleUnloadRunnable)
    }
}

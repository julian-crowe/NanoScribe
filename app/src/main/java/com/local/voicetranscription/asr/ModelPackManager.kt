package com.local.voicetranscription.asr

import android.content.Context
import android.net.Uri
import android.provider.OpenableColumns
import org.json.JSONArray
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.File
import java.io.FileOutputStream
import java.util.Locale
import java.util.zip.GZIPInputStream

data class InstalledPack(
    val fileName: String,
    val langs: List<String>,
    val builtIn: Boolean
)

data class LanguageOption(
    val packFileName: String,
    val langCode: String,
    val builtIn: Boolean
) {
    fun displayName(): String {
        val locale = Locale.forLanguageTag(langCode.replace('_', '-'))
        val name = locale.getDisplayName(Locale.ENGLISH).ifBlank { langCode }
        val pretty = name.replaceFirstChar { it.uppercase() }
        return "$pretty ($langCode)"
    }
}

/**
 * Manages bundled and user-imported .tzf language packs completely offline
 * inside app internal storage (filesDir/models/). Zero INTERNET or storage permissions required.
 */
class ModelPackManager(private val appContext: Context) {

    companion object {
        const val BUNDLED_ASR_FILE = "en.tzf"
        const val VAD_FILE = "silero_vad.onnx"
        const val PARA_FILE = "tinypar.tpar"
        const val DEFAULT_LANG = "en"
        const val MODELS_DOWNLOAD_URL = "https://github.com/dkaraush/tinyasr/tree/main/models"

        private const val PREFS = "nanoscribe_lang_prefs"
        private const val KEY_ACTIVE_PACK = "active_pack"
        private const val KEY_ACTIVE_LANG = "active_lang"
        private const val KEY_MIGRATED_EN_V11 = "migrated_to_en_v11"
        private const val INDEX_FILE = "packs.json"
    }

    val modelsDir: File
        get() = File(appContext.filesDir, "models").apply { mkdirs() }

    private val indexFile: File
        get() = File(modelsDir, INDEX_FILE)

    private val prefs
        get() = appContext.getSharedPreferences(PREFS, Context.MODE_PRIVATE)

    fun getVadFile(): File = File(modelsDir, VAD_FILE)
    fun getParaFile(): File = File(modelsDir, PARA_FILE)

    fun getActiveSelection(): Pair<String, String> {
        if (!prefs.getBoolean(KEY_MIGRATED_EN_V11, false)) {
            val savedPack = prefs.getString(KEY_ACTIVE_PACK, BUNDLED_ASR_FILE)
            val savedLang = prefs.getString(KEY_ACTIVE_LANG, DEFAULT_LANG)
            val editor = prefs.edit().putBoolean(KEY_MIGRATED_EN_V11, true)
            if (savedPack == "en-es-it-pt.tzf" && savedLang.equals("en", ignoreCase = true)) {
                editor.putString(KEY_ACTIVE_PACK, BUNDLED_ASR_FILE)
            }
            editor.apply()
        }
        val pack = prefs.getString(KEY_ACTIVE_PACK, BUNDLED_ASR_FILE) ?: BUNDLED_ASR_FILE
        val lang = prefs.getString(KEY_ACTIVE_LANG, DEFAULT_LANG) ?: DEFAULT_LANG
        val packFile = File(modelsDir, pack)
        return if (packFile.exists()) {
            pack to lang
        } else {
            BUNDLED_ASR_FILE to DEFAULT_LANG
        }
    }

    fun setActiveSelection(packFileName: String, langCode: String) {
        prefs.edit()
            .putString(KEY_ACTIVE_PACK, packFileName)
            .putString(KEY_ACTIVE_LANG, langCode)
            .apply()
    }

    fun getInstalledPacks(): List<InstalledPack> {
        val packs = mutableListOf<InstalledPack>()
        if (indexFile.exists()) {
            try {
                val arr = JSONArray(indexFile.readText())
                for (i in 0 until arr.length()) {
                    val obj = arr.optJSONObject(i) ?: continue
                    val fileName = obj.optString("file", "")
                    if (fileName.isBlank() || !File(modelsDir, fileName).exists()) continue
                    val langsArr = obj.optJSONArray("langs") ?: JSONArray()
                    val langs = mutableListOf<String>()
                    for (j in 0 until langsArr.length()) {
                        val code = langsArr.optString(j, "")
                        if (code.isNotBlank()) langs.add(code)
                    }
                    if (langs.isNotEmpty()) {
                        packs.add(
                            InstalledPack(
                                fileName = fileName,
                                langs = langs,
                                builtIn = fileName == BUNDLED_ASR_FILE
                            )
                        )
                    }
                }
            } catch (_: Exception) {
            }
        }
        if (packs.none { it.fileName == BUNDLED_ASR_FILE }) {
            packs.add(
                0,
                InstalledPack(
                    fileName = BUNDLED_ASR_FILE,
                    langs = listOf("en"),
                    builtIn = true
                )
            )
        }
        return packs
    }

    fun getLanguageOptions(): List<LanguageOption> {
        val seen = HashSet<String>()
        val result = mutableListOf<LanguageOption>()
        // Built-in English first
        for (pack in getInstalledPacks().sortedByDescending { it.builtIn }) {
            for (code in pack.langs) {
                val key = code.lowercase(Locale.ROOT)
                if (seen.add(key)) {
                    result.add(LanguageOption(pack.fileName, code, pack.builtIn))
                }
            }
        }
        return result
    }

    fun registerPack(fileName: String, langs: List<String>) {
        val current = getInstalledPacks().filterNot { it.fileName == fileName }.toMutableList()
        current.add(InstalledPack(fileName, langs, fileName == BUNDLED_ASR_FILE))
        saveIndex(current)
    }

    fun removePack(fileName: String): Boolean {
        if (fileName == BUNDLED_ASR_FILE) return false
        val target = File(modelsDir, fileName)
        if (target.exists()) target.delete()
        val updated = getInstalledPacks().filterNot { it.fileName == fileName }
        saveIndex(updated)
        val (activePack, _) = getActiveSelection()
        if (activePack == fileName) {
            setActiveSelection(BUNDLED_ASR_FILE, DEFAULT_LANG)
        }
        return true
    }

    /**
     * Copies a user-selected .tzf or .tzf.gz file into internal storage (auto-detecting gzip
     * via magic bytes 0x1F 0x8B). Returns the destination File for validation by TinyAsrEngine.
     */
    fun stagePackFromUri(uri: Uri): File {
        val rawName = resolveDisplayName(uri) ?: "imported_${System.currentTimeMillis()}.tzf"
        val cleanBase = rawName
            .removeSuffix(".gz")
            .removeSuffix(".tzf")
            .replace(Regex("[^a-zA-Z0-9._-]"), "_")
            .ifBlank { "pack_${System.currentTimeMillis()}" }
        val finalName = if ("$cleanBase.tzf" == BUNDLED_ASR_FILE) {
            "${cleanBase}_custom.tzf"
        } else {
            "$cleanBase.tzf"
        }

        val outFile = File(modelsDir, finalName)
        val tmpFile = File(modelsDir, "$finalName.importing.tmp")

        val rawStream = appContext.contentResolver.openInputStream(uri)
            ?: throw IllegalStateException("Could not open selected file")

        rawStream.use { stream ->
            val bis = BufferedInputStream(stream, 65536)
            bis.mark(4)
            val b0 = bis.read()
            val b1 = bis.read()
            bis.reset()
            val isGzip = (b0 == 0x1F && b1 == 0x8B)

            val input = if (isGzip) GZIPInputStream(bis, 65536) else bis
            input.use { src ->
                FileOutputStream(tmpFile).use { dst ->
                    val buf = ByteArray(65536)
                    while (true) {
                        val n = src.read(buf)
                        if (n <= 0) break
                        dst.write(buf, 0, n)
                    }
                    dst.flush()
                }
            }
        }

        if (outFile.exists()) outFile.delete()
        if (!tmpFile.renameTo(outFile)) {
            tmpFile.delete()
            throw IllegalStateException("Failed to save imported model")
        }
        return outFile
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

    private fun saveIndex(packs: List<InstalledPack>) {
        val arr = JSONArray()
        for (p in packs) {
            val obj = JSONObject()
            obj.put("file", p.fileName)
            val l = JSONArray()
            p.langs.forEach { l.put(it) }
            obj.put("langs", l)
            arr.put(obj)
        }
        indexFile.writeText(arr.toString())
    }
}

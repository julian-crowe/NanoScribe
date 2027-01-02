package com.local.voicetranscription.asr

internal object TinyAsrNative {
    init {
        System.loadLibrary("tinyasr_jni")
    }

    external fun nativePinBigCores(): Int
    external fun nativeLoadModels(asrPath: String, vadPath: String, threads: Int): Long
    external fun nativeSetParaFile(modelsPtr: Long, paraPath: String): Boolean
    external fun nativeGetModelLangs(modelsPtr: Long): Array<String>
    external fun nativeFreeModels(modelsPtr: Long)
    external fun nativeSessionNew(modelsPtr: Long, lang: String, beam: Int): Long
    external fun nativeSessionSetContext(sessionPtr: Long, title: String?, description: String?, caption: String?)
    external fun nativeSessionPush(sessionPtr: Long, pcm: FloatArray, count: Int): String
    external fun nativeSessionFinish(sessionPtr: Long): String
    external fun nativeSessionFree(sessionPtr: Long)
}

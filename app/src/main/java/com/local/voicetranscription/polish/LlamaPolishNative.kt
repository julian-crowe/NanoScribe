package com.local.voicetranscription.polish

internal object LlamaPolishNative {
    init {
        System.loadLibrary("tinyasr_jni")
    }

    external fun nativeLoad(ggufPath: String, threads: Int): Long
    external fun nativeGetProfile(handlePtr: Long): Int
    external fun nativeAbort(handlePtr: Long)
    external fun nativeRun(handlePtr: Long, transcript: String, allowLists: Boolean, maxTokens: Int): String
    external fun nativeFree(handlePtr: Long)
}

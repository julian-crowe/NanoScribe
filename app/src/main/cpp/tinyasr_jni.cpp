#ifndef _GNU_SOURCE
#define _GNU_SOURCE
#endif

#include <jni.h>
#include <sched.h>
#include <stdio.h>
#include <string.h>
#include <android/log.h>
#include <string>

#include "tinyasr.h"

#define LOG_TAG "TinyAsrJNI"
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, LOG_TAG, __VA_ARGS__)
#define LOGE(...) __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, __VA_ARGS__)

static int pin_current_thread_to_big_cores() {
    int cap[CPU_SETSIZE];
    int n = 0;
    int max_cap = 0;
    int big = 0;

    for (; n < CPU_SETSIZE; n++) {
        char path[80];
        snprintf(path, sizeof(path), "/sys/devices/system/cpu/cpu%d/cpu_capacity", n);
        FILE *f = fopen(path, "r");
        if (f == nullptr) break;
        if (fscanf(f, "%d", &cap[n]) != 1) cap[n] = 0;
        fclose(f);
        if (cap[n] > max_cap) max_cap = cap[n];
    }

    if (n == 0 || max_cap <= 0) {
        return 0;
    }

    cpu_set_t set;
    CPU_ZERO(&set);
    // Pin to the fastest core cluster (>= 90% of max cpu_capacity) as recommended by tinyasr.h
    for (int i = 0; i < n; i++) {
        if (cap[i] * 10 >= max_cap * 9) {
            CPU_SET(i, &set);
            big++;
        }
    }
    // If only 1 prime core matched (e.g., 1x Cortex-X4 + 3x Cortex-A720 on S24),
    // include the top performance cores (>= 70% of max) up to 4 threads for faster full-context pass
    if (big == 1) {
        CPU_ZERO(&set);
        big = 0;
        for (int i = 0; i < n && big < 4; i++) {
            if (cap[i] * 10 >= max_cap * 7) {
                CPU_SET(i, &set);
                big++;
            }
        }
    }

    if (big > 0) {
        if (sched_setaffinity(0, sizeof(set), &set) != 0) {
            LOGE("sched_setaffinity failed");
        } else {
            LOGI("Pinned inference thread to %d big/prime cores (total CPUs=%d, max_cap=%d)", big, n, max_cap);
        }
    }
    return big;
}

extern "C" {

JNIEXPORT jint JNICALL
Java_com_local_voicetranscription_asr_TinyAsrNative_nativePinBigCores(JNIEnv *, jobject) {
    return static_cast<jint>(pin_current_thread_to_big_cores());
}

JNIEXPORT jlong JNICALL
Java_com_local_voicetranscription_asr_TinyAsrNative_nativeLoadModels(
    JNIEnv *env, jobject, jstring jAsrPath, jstring jVadPath, jint threads
) {
    const char *asrPath = env->GetStringUTFChars(jAsrPath, nullptr);
    const char *vadPath = env->GetStringUTFChars(jVadPath, nullptr);

    char err[512] = {0};
    tinyasr_models *models = tinyasr_load_file(asrPath, vadPath, err, sizeof(err));

    env->ReleaseStringUTFChars(jAsrPath, asrPath);
    env->ReleaseStringUTFChars(jVadPath, vadPath);

    if (models == nullptr) {
        LOGE("tinyasr_load_file failed: %s", err);
        return 0;
    }

    uint32_t t = threads > 0 ? static_cast<uint32_t>(threads) : 2;
    tinyasr_set_threads(models, t);
    LOGI("Loaded tinyasr models (version=%u, chunk_ms=%u, threads=%u)",
         tinyasr_version(), tinyasr_chunk_ms(models), t);

    return reinterpret_cast<jlong>(models);
}

JNIEXPORT jobjectArray JNICALL
Java_com_local_voicetranscription_asr_TinyAsrNative_nativeGetModelLangs(
    JNIEnv *env, jobject, jlong modelsPtr
) {
    jclass strCls = env->FindClass("java/lang/String");
    if (modelsPtr == 0) {
        return env->NewObjectArray(0, strCls, nullptr);
    }
    auto *models = reinterpret_cast<tinyasr_models *>(modelsPtr);
    uint32_t count = tinyasr_lang_count(models);
    jobjectArray arr = env->NewObjectArray(static_cast<jsize>(count), strCls, nullptr);
    for (uint32_t i = 0; i < count; i++) {
        const char *code = tinyasr_lang(models, i);
        env->SetObjectArrayElement(arr, static_cast<jsize>(i), env->NewStringUTF(code ? code : ""));
    }
    return arr;
}

JNIEXPORT void JNICALL
Java_com_local_voicetranscription_asr_TinyAsrNative_nativeFreeModels(
    JNIEnv *, jobject, jlong modelsPtr
) {
    if (modelsPtr != 0) {
        tinyasr_free(reinterpret_cast<tinyasr_models *>(modelsPtr));
    }
}

JNIEXPORT jlong JNICALL
Java_com_local_voicetranscription_asr_TinyAsrNative_nativeSessionNew(
    JNIEnv *env, jobject, jlong modelsPtr, jstring jLang, jint beam
) {
    if (modelsPtr == 0) return 0;
    auto *models = reinterpret_cast<tinyasr_models *>(modelsPtr);
    const char *lang = env->GetStringUTFChars(jLang, nullptr);
    char err[512] = {0};

    // low_cpu = 0 for maximum accuracy (full streaming + full-context second pass)
    tinyasr_session *session = tinyasr_session_new(
        models, lang, nullptr, static_cast<uint32_t>(beam), 0, err, sizeof(err)
    );

    env->ReleaseStringUTFChars(jLang, lang);

    if (session == nullptr) {
        LOGE("tinyasr_session_new failed: %s", err);
        return 0;
    }
    return reinterpret_cast<jlong>(session);
}

JNIEXPORT void JNICALL
Java_com_local_voicetranscription_asr_TinyAsrNative_nativeSessionSetContext(
    JNIEnv *env, jobject, jlong sessionPtr, jstring jTitle, jstring jCustomWords
) {
    if (sessionPtr == 0) return;
    auto *session = reinterpret_cast<tinyasr_session *>(sessionPtr);
    const char *title = jTitle != nullptr ? env->GetStringUTFChars(jTitle, nullptr) : nullptr;
    const char *words = jCustomWords != nullptr ? env->GetStringUTFChars(jCustomWords, nullptr) : nullptr;

    tinyasr_session_set_context(session, title, words, nullptr, 1.3f);

    if (title != nullptr) env->ReleaseStringUTFChars(jTitle, title);
    if (words != nullptr) env->ReleaseStringUTFChars(jCustomWords, words);
}

JNIEXPORT jstring JNICALL
Java_com_local_voicetranscription_asr_TinyAsrNative_nativeSessionPush(
    JNIEnv *env, jobject, jlong sessionPtr, jfloatArray jPcm, jint count
) {
    if (sessionPtr == 0 || jPcm == nullptr || count <= 0) {
        return env->NewStringUTF("[]");
    }
    auto *session = reinterpret_cast<tinyasr_session *>(sessionPtr);
    jfloat *pcm = env->GetFloatArrayElements(jPcm, nullptr);
    if (pcm == nullptr) {
        return env->NewStringUTF("[]");
    }

    const char *json = tinyasr_session_push(session, pcm, static_cast<size_t>(count));
    env->ReleaseFloatArrayElements(jPcm, pcm, JNI_ABORT);

    return env->NewStringUTF(json != nullptr ? json : "[]");
}

JNIEXPORT jstring JNICALL
Java_com_local_voicetranscription_asr_TinyAsrNative_nativeSessionFinish(
    JNIEnv *env, jobject, jlong sessionPtr
) {
    if (sessionPtr == 0) {
        return env->NewStringUTF("[]");
    }
    auto *session = reinterpret_cast<tinyasr_session *>(sessionPtr);
    const char *json = tinyasr_session_finish(session);
    return env->NewStringUTF(json != nullptr ? json : "[]");
}

JNIEXPORT void JNICALL
Java_com_local_voicetranscription_asr_TinyAsrNative_nativeSessionFree(
    JNIEnv *, jobject, jlong sessionPtr
) {
    if (sessionPtr != 0) {
        tinyasr_session_free(reinterpret_cast<tinyasr_session *>(sessionPtr));
    }
}

} // extern "C"

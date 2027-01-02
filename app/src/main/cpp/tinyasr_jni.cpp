#ifndef _GNU_SOURCE
#define _GNU_SOURCE
#endif

#include <jni.h>
#include <sched.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>
#include <algorithm>
#include <android/log.h>
#include <string>
#include <vector>

#include "tinyasr.h"

#define LOG_TAG "TinyAsrJNI"
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, LOG_TAG, __VA_ARGS__)
#define LOGE(...) __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, __VA_ARGS__)

struct CpuCore {
    int id;
    int capacity;
};

/**
 * Hardware-adaptive CPU topology detector & thread pinner.
 * - Backward compatible: handles 1-core/2-core devices and kernels without cpu_capacity.
 * - Optimal on modern big.LITTLE / tri-cluster SoCs (Exynos 2400, Snapdragon 8 Gen 3/Elite,
 *   Tensor, Dimensity): sorts cores by capacity descending, excludes slow efficiency cores
 *   (< 55% of max capacity) that cause barrier stalls, and pins to the top performance cores
 *   (up to 6 cores for future high-core-count SoCs).
 */
static int pin_current_thread_to_big_cores() {
    std::vector<CpuCore> cores;
    int max_cap = 0;

    for (int id = 0; id < CPU_SETSIZE; id++) {
        char path[80];
        snprintf(path, sizeof(path), "/sys/devices/system/cpu/cpu%d/cpu_capacity", id);
        FILE *f = fopen(path, "r");
        if (f == nullptr) break;
        int cap = 0;
        if (fscanf(f, "%d", &cap) != 1) cap = 0;
        fclose(f);
        cores.push_back({id, cap});
        if (cap > max_cap) max_cap = cap;
    }

    // Fallback for older/emulated kernels without sysfs cpu_capacity
    if (cores.empty() || max_cap <= 0) {
        long online = sysconf(_SC_NPROCESSORS_ONLN);
        int fallback = online > 0 ? static_cast<int>(std::min<long>(online, 4)) : 1;
        LOGI("cpu_capacity unavailable; falling back to %d thread(s) (online=%ld)", fallback, online);
        return fallback;
    }

    // Single-core or dual-core device: use all available cores without restrictive pinning
    if (cores.size() <= 2) {
        LOGI("Low-core device (%zu CPUs); using all cores without affinity restriction", cores.size());
        return static_cast<int>(cores.size());
    }

    // Sort highest-capacity cores first (Prime -> Big -> Mid -> Little)
    std::sort(cores.begin(), cores.end(), [](const CpuCore &a, const CpuCore &b) {
        if (a.capacity != b.capacity) return a.capacity > b.capacity;
        return a.id > b.id;
    });

    // Select all performance cores (>= 55% of max capacity), capped at 6 for optimal cache locality
    std::vector<int> selected;
    for (const auto &c : cores) {
        if (c.capacity * 100 >= max_cap * 55 && static_cast<int>(selected.size()) < 6) {
            selected.push_back(c.id);
        }
    }

    // Safety fallback if a quirky SoC has extreme capacity skew
    if (selected.empty()) {
        selected.push_back(cores[0].id);
        if (cores.size() > 1) selected.push_back(cores[1].id);
    }

    cpu_set_t set;
    CPU_ZERO(&set);
    for (int id : selected) {
        CPU_SET(id, &set);
    }

    if (sched_setaffinity(0, sizeof(set), &set) != 0) {
        LOGE("sched_setaffinity failed");
    } else {
        LOGI("Pinned inference thread to %zu performance core(s) (total CPUs=%zu, max_cap=%d)",
             selected.size(), cores.size(), max_cap);
    }
    return static_cast<int>(selected.size());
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

JNIEXPORT jboolean JNICALL
Java_com_local_voicetranscription_asr_TinyAsrNative_nativeSetParaFile(
    JNIEnv *env, jobject, jlong modelsPtr, jstring jParaPath
) {
    if (modelsPtr == 0 || jParaPath == nullptr) return JNI_FALSE;
    auto *models = reinterpret_cast<tinyasr_models *>(modelsPtr);
    const char *paraPath = env->GetStringUTFChars(jParaPath, nullptr);
    char err[512] = {0};
    int ok = tinyasr_set_para_file(models, paraPath, err, sizeof(err));
    env->ReleaseStringUTFChars(jParaPath, paraPath);
    if (ok != 1) {
        LOGE("tinyasr_set_para_file failed: %s", err);
        return JNI_FALSE;
    }
    LOGI("Loaded tinypar paragraph model");
    return JNI_TRUE;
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
    JNIEnv *env, jobject, jlong sessionPtr, jstring jTitle, jstring jDescription, jstring jCaption
) {
    if (sessionPtr == 0) return;
    auto *session = reinterpret_cast<tinyasr_session *>(sessionPtr);
    const char *title = jTitle != nullptr ? env->GetStringUTFChars(jTitle, nullptr) : nullptr;
    const char *desc  = jDescription != nullptr ? env->GetStringUTFChars(jDescription, nullptr) : nullptr;
    const char *cap   = jCaption != nullptr ? env->GetStringUTFChars(jCaption, nullptr) : nullptr;

    tinyasr_session_set_context(session, title, desc, cap, 1.3f);

    if (title != nullptr) env->ReleaseStringUTFChars(jTitle, title);
    if (desc != nullptr)  env->ReleaseStringUTFChars(jDescription, desc);
    if (cap != nullptr)   env->ReleaseStringUTFChars(jCaption, cap);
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

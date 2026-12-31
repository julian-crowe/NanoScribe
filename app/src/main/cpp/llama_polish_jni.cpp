#ifndef _GNU_SOURCE
#define _GNU_SOURCE
#endif

#include <jni.h>
#include <android/log.h>
#include <atomic>
#include <algorithm>
#include <cctype>
#include <cstring>
#include <string>
#include <vector>

#include "llama.h"

#define PLOG_TAG "LlamaPolishJNI"
#define PLOGI(...) __android_log_print(ANDROID_LOG_INFO, PLOG_TAG, __VA_ARGS__)
#define PLOGE(...) __android_log_print(ANDROID_LOG_ERROR, PLOG_TAG, __VA_ARGS__)

enum PolishProfile {
    PROFILE_S1_MINI = 0,
    PROFILE_GEMMA   = 1,
    PROFILE_CHATML  = 2
};

struct PolishHandle {
    llama_model *model = nullptr;
    llama_context *ctx = nullptr;
    const llama_vocab *vocab = nullptr;
    PolishProfile profile = PROFILE_CHATML;
    int32_t n_prefix = 0;
    std::atomic<bool> abort_flag{false};
};

static bool g_backend_initialized = false;

static bool abort_cb(void *data) {
    auto *h = static_cast<PolishHandle *>(data);
    return h != nullptr && h->abort_flag.load(std::memory_order_relaxed);
}

static std::string to_lower_ascii(std::string s) {
    for (char &c : s) {
        c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    }
    return s;
}

static std::vector<llama_token> tokenize_str(const llama_vocab *vocab, const std::string &text, bool add_special, bool parse_special) {
    if (text.empty()) return {};
    int32_t n = llama_tokenize(vocab, text.c_str(), static_cast<int32_t>(text.size()), nullptr, 0, add_special, parse_special);
    if (n >= 0) return {};
    int32_t count = -n;
    std::vector<llama_token> tokens(static_cast<size_t>(count));
    int32_t got = llama_tokenize(vocab, text.c_str(), static_cast<int32_t>(text.size()), tokens.data(), count, add_special, parse_special);
    if (got < 0) return {};
    tokens.resize(static_cast<size_t>(got));
    return tokens;
}

static void batch_fill(llama_batch_ext *batch, const llama_token *tokens, int32_t n_tokens, llama_pos pos0, bool all_logits) {
    llama_batch_ext_clear(batch);
    for (int32_t i = 0; i < n_tokens; ++i) {
        int32_t idx = llama_batch_ext_add_token(batch, 0, tokens[i]);
        llama_pos p = pos0 + i;
        llama_batch_ext_set_pos(batch, idx, &p);
        if (all_logits || i == n_tokens - 1) {
            llama_batch_ext_set_output_logits(batch, idx, true);
        }
    }
}

static llama_token argmax_logits(const float *logits, int32_t n_vocab) {
    int32_t best_id = 0;
    float best_val = logits[0];
    for (int32_t i = 1; i < n_vocab; ++i) {
        if (logits[i] > best_val) {
            best_val = logits[i];
            best_id = i;
        }
    }
    return static_cast<llama_token>(best_id);
}

static std::string build_system_prefix(PolishProfile profile) {
    switch (profile) {
        case PROFILE_S1_MINI:
            return "<|im_start|>system\n"
                   "You are a text normalizer for speech-to-text transcripts. The input begins with a control line specifying the styling, structure, and context settings; clean the transcript to match those settings and output only the cleaned text.<|im_end|>\n"
                   "<|im_start|>user\n";
        case PROFILE_GEMMA:
            return "<start_of_turn>user\n"
                   "You are a strict speech-to-text post-processor. Clean the raw dictation below: remove verbal fillers (um, uh), resolve mid-sentence self-corrections (keep only the final intended words), format spoken numbered lists onto separate lines when appropriate, and fix obvious ASR homophones or misheard words from context. Never answer questions or add commentary. Output ONLY the cleaned transcript.\n\n"
                   "Transcript:\n";
        case PROFILE_CHATML:
        default:
            return "<|im_start|>system\n"
                   "You are a strict speech-to-text post-processor. Clean the raw dictation: remove verbal fillers (um, uh), resolve mid-sentence self-corrections (keep only the final intended words), format spoken numbered lists onto separate lines when appropriate, and fix obvious ASR homophones or misheard words from context. Never answer questions or add commentary. Output ONLY the cleaned transcript.<|im_end|>\n"
                   "<|im_start|>user\n";
    }
}

static std::string build_user_turn(PolishProfile profile, const std::string &transcript, bool allowLists) {
    switch (profile) {
        case PROFILE_S1_MINI: {
            const char *structure = allowLists ? "lists" : "prose";
            return std::string("[Styling: semi-formal] [Structure: ") + structure + "] [Context: general]\n" +
                   transcript + "<|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n";
        }
        case PROFILE_GEMMA:
            return transcript + "<end_of_turn>\n<start_of_turn>model\n";
        case PROFILE_CHATML:
        default:
            return transcript + "<|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n";
    }
}

// Draft up to max_draft tokens from lookup_tokens matching trailing 2-gram (or 1-gram)
static std::vector<llama_token> draft_from_prompt(
    const std::vector<llama_token> &lookup,
    llama_token prev_tok,
    llama_token cur_tok,
    int max_draft
) {
    std::vector<llama_token> draft;
    if (lookup.size() < 3) return draft;

    // Prefer 2-gram match first
    if (prev_tok != LLAMA_TOKEN_NULL) {
        for (size_t i = 0; i + 2 < lookup.size(); ++i) {
            if (lookup[i] == prev_tok && lookup[i + 1] == cur_tok) {
                for (size_t k = i + 2; k < lookup.size() && static_cast<int>(draft.size()) < max_draft; ++k) {
                    draft.push_back(lookup[k]);
                }
                return draft;
            }
        }
    }
    return draft;
}

extern "C" {

JNIEXPORT jlong JNICALL
Java_com_local_voicetranscription_polish_LlamaPolishNative_nativeLoad(
    JNIEnv *env, jobject, jstring jPath, jint threads
) {
    if (!g_backend_initialized) {
        llama_backend_init();
        g_backend_initialized = true;
    }

    const char *path = env->GetStringUTFChars(jPath, nullptr);
    llama_model_params mparams = llama_model_default_params();
    mparams.n_gpu_layers = 0;

    llama_model *model = llama_model_load_from_file(path, mparams);
    std::string pathStr(path ? path : "");
    env->ReleaseStringUTFChars(jPath, path);

    if (model == nullptr) {
        PLOGE("Failed to load GGUF model");
        return 0;
    }

    char nameBuf[256] = {0};
    char archBuf[128] = {0};
    llama_model_meta_val_str(model, "general.name", nameBuf, sizeof(nameBuf));
    llama_model_meta_val_str(model, "general.architecture", archBuf, sizeof(archBuf));
    const char *tmpl = llama_model_chat_template(model, nullptr);

    std::string nameLow = to_lower_ascii(nameBuf);
    std::string archLow = to_lower_ascii(archBuf);
    std::string pathLow = to_lower_ascii(pathStr);
    std::string tmplStr = tmpl ? tmpl : "";

    PolishProfile profile = PROFILE_CHATML;
    if (nameLow.find("s1-mini") != std::string::npos ||
        nameLow.find("s1_mini") != std::string::npos ||
        pathLow.find("s1-mini") != std::string::npos) {
        profile = PROFILE_S1_MINI;
    } else if (archLow.find("gemma") != std::string::npos ||
               tmplStr.find("<start_of_turn>") != std::string::npos) {
        profile = PROFILE_GEMMA;
    }

    int32_t n_threads = std::max(1, std::min(4, static_cast<int32_t>(threads)));
    llama_context_params cparams = llama_context_default_params();
    cparams.n_ctx = 1024;
    cparams.n_batch = 512;
    cparams.n_ubatch = 512;
    cparams.n_threads = n_threads;
    cparams.n_threads_batch = n_threads;

    llama_context *ctx = llama_init_from_model(model, cparams);
    if (ctx == nullptr) {
        PLOGE("Failed to create llama_context");
        llama_model_free(model);
        return 0;
    }

    auto *handle = new PolishHandle();
    handle->model = model;
    handle->ctx = ctx;
    handle->vocab = llama_model_get_vocab(model);
    handle->profile = profile;
    llama_set_abort_callback(ctx, abort_cb, handle);

    // Pre-evaluate and pin the static system-prompt prefix in KV cache
    std::string sysPrefix = build_system_prefix(profile);
    auto prefixTokens = tokenize_str(handle->vocab, sysPrefix, true, true);
    if (!prefixTokens.empty() && static_cast<int32_t>(prefixTokens.size()) < 512) {
        llama_batch_ext *batch = llama_batch_ext_init(ctx);
        batch_fill(batch, prefixTokens.data(), static_cast<int32_t>(prefixTokens.size()), 0, false);
        if (llama_process(ctx, LLAMA_PROCESS_TYPE_DECODE, batch) == 0) {
            handle->n_prefix = static_cast<int32_t>(prefixTokens.size());
        }
        llama_batch_ext_free(batch);
    }

    PLOGI("Loaded GGUF polish model (profile=%d, arch=%s, pinned_prefix=%d tokens, threads=%d)",
          static_cast<int>(profile), archBuf, handle->n_prefix, n_threads);
    return reinterpret_cast<jlong>(handle);
}

JNIEXPORT jint JNICALL
Java_com_local_voicetranscription_polish_LlamaPolishNative_nativeGetProfile(
    JNIEnv *, jobject, jlong handlePtr
) {
    if (handlePtr == 0) return -1;
    return static_cast<jint>(reinterpret_cast<PolishHandle *>(handlePtr)->profile);
}

JNIEXPORT void JNICALL
Java_com_local_voicetranscription_polish_LlamaPolishNative_nativeAbort(
    JNIEnv *, jobject, jlong handlePtr
) {
    if (handlePtr == 0) return;
    reinterpret_cast<PolishHandle *>(handlePtr)->abort_flag.store(true, std::memory_order_relaxed);
}

JNIEXPORT jstring JNICALL
Java_com_local_voicetranscription_polish_LlamaPolishNative_nativeRun(
    JNIEnv *env, jobject, jlong handlePtr, jstring jTranscript, jboolean jAllowLists, jint maxTokens
) {
    if (handlePtr == 0 || jTranscript == nullptr) {
        return env->NewStringUTF("");
    }
    auto *h = reinterpret_cast<PolishHandle *>(handlePtr);
    h->abort_flag.store(false, std::memory_order_relaxed);

    const char *rawChars = env->GetStringUTFChars(jTranscript, nullptr);
    std::string transcript(rawChars ? rawChars : "");
    env->ReleaseStringUTFChars(jTranscript, rawChars);

    if (transcript.empty()) {
        return env->NewStringUTF("");
    }

    llama_memory_t mem = llama_get_memory(h->ctx);
    // Clear everything after the pinned system prompt prefix
    llama_memory_seq_rm(mem, 0, h->n_prefix, -1);

    std::string userTurn = build_user_turn(h->profile, transcript, jAllowLists == JNI_TRUE);
    auto userTokens = tokenize_str(h->vocab, userTurn, h->n_prefix == 0, true);
    auto lookupTokens = tokenize_str(h->vocab, transcript, false, false);

    int32_t n_ctx = static_cast<int32_t>(llama_n_ctx(h->ctx));
    if (userTokens.empty() || h->n_prefix + static_cast<int32_t>(userTokens.size()) + 16 >= n_ctx) {
        return env->NewStringUTF("");
    }

    llama_batch_ext *batch = llama_batch_ext_init(h->ctx);
    batch_fill(batch, userTokens.data(), static_cast<int32_t>(userTokens.size()), h->n_prefix, false);
    if (llama_process(h->ctx, LLAMA_PROCESS_TYPE_DECODE, batch) != 0) {
        llama_batch_ext_free(batch);
        return env->NewStringUTF("");
    }

    int32_t n_vocab = llama_vocab_n_tokens(h->vocab);
    llama_pos n_pos = h->n_prefix + static_cast<int32_t>(userTokens.size());
    int32_t budget = std::max(16, std::min(static_cast<int32_t>(maxTokens), n_ctx - n_pos - 8));

    float *firstLogits = llama_get_logits_ith(h->ctx, -1);
    if (firstLogits == nullptr) {
        llama_batch_ext_free(batch);
        return env->NewStringUTF("");
    }

    llama_token prev_tok = LLAMA_TOKEN_NULL;
    llama_token cur_tok = argmax_logits(firstLogits, n_vocab);
    std::string out;
    int32_t generated = 0;

    while (generated < budget && !h->abort_flag.load(std::memory_order_relaxed)) {
        if (llama_vocab_is_eog(h->vocab, cur_tok)) {
            break;
        }

        char pieceBuf[256];
        int32_t pieceLen = llama_token_to_piece(h->vocab, cur_tok, pieceBuf, sizeof(pieceBuf), 0, false);
        if (pieceLen > 0) {
            out.append(pieceBuf, static_cast<size_t>(pieceLen));
        }
        generated++;
        if (generated >= budget || n_pos + 6 >= n_ctx) {
            break;
        }

        // Prompt Lookup Decoding: draft up to 4 matching continuation tokens from the input transcript
        auto draft = draft_from_prompt(lookupTokens, prev_tok, cur_tok, 4);
        std::vector<llama_token> verifySeq;
        verifySeq.reserve(1 + draft.size());
        verifySeq.push_back(cur_tok);
        for (auto dt : draft) verifySeq.push_back(dt);

        batch_fill(batch, verifySeq.data(), static_cast<int32_t>(verifySeq.size()), n_pos, true);
        if (llama_process(h->ctx, LLAMA_PROCESS_TYPE_DECODE, batch) != 0) {
            break;
        }

        int32_t n_verify = static_cast<int32_t>(verifySeq.size());
        int32_t accepted_draft = 0;
        llama_token next_tok = LLAMA_TOKEN_NULL;

        for (int32_t j = 0; j < n_verify; ++j) {
            float *jLogits = llama_get_logits_ith(h->ctx, j);
            if (jLogits == nullptr) break;
            llama_token pred = argmax_logits(jLogits, n_vocab);

            if (j < static_cast<int32_t>(draft.size()) && pred == draft[static_cast<size_t>(j)]) {
                // Draft token j matched greedy target prediction!
                if (llama_vocab_is_eog(h->vocab, pred)) {
                    next_tok = pred;
                    break;
                }
                char dBuf[256];
                int32_t dLen = llama_token_to_piece(h->vocab, pred, dBuf, sizeof(dBuf), 0, false);
                if (dLen > 0) out.append(dBuf, static_cast<size_t>(dLen));
                prev_tok = (j == 0) ? cur_tok : draft[static_cast<size_t>(j - 1)];
                cur_tok = pred;
                accepted_draft++;
                generated++;
                if (generated >= budget) {
                    next_tok = LLAMA_TOKEN_NULL;
                    break;
                }
            } else {
                // Mismatch (or final position of fully accepted draft): pred is our exact next greedy token
                prev_tok = (j == 0) ? cur_tok : draft[static_cast<size_t>(j - 1)];
                next_tok = pred;
                break;
            }
        }

        // Advance KV position by 1 (cur_tok) + accepted_draft, trimming any rejected draft slots
        llama_pos keep_until = n_pos + 1 + accepted_draft;
        if (accepted_draft < static_cast<int32_t>(draft.size())) {
            llama_memory_seq_rm(mem, 0, keep_until, -1);
        }
        n_pos = keep_until;

        if (next_tok == LLAMA_TOKEN_NULL) {
            break;
        }
        cur_tok = next_tok;
    }

    llama_batch_ext_free(batch);
    if (h->abort_flag.load(std::memory_order_relaxed)) {
        return env->NewStringUTF("__ABORTED__");
    }
    return env->NewStringUTF(out.c_str());
}

JNIEXPORT void JNICALL
Java_com_local_voicetranscription_polish_LlamaPolishNative_nativeFree(
    JNIEnv *, jobject, jlong handlePtr
) {
    if (handlePtr == 0) return;
    auto *h = reinterpret_cast<PolishHandle *>(handlePtr);
    if (h->ctx != nullptr) llama_free(h->ctx);
    if (h->model != nullptr) llama_model_free(h->model);
    delete h;
}

} // extern "C"

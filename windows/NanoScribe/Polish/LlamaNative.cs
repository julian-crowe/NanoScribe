using System.Runtime.InteropServices;
using System.Text;

namespace NanoScribe.Polish;

/// <summary>
/// Direct x64 P/Invoke bindings to official llama.cpp b13852 C API (llama.dll + ggml.dll).
/// </summary>
internal static unsafe class LlamaNative
{
    private const string LlamaDll = "llama.dll";
    private const string GgmlDll = "ggml.dll";

    internal const int LLAMA_TOKEN_NULL = -1;
    internal const int LLAMA_PROCESS_TYPE_DECODE = 1;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal delegate bool GgmlAbortCallback(IntPtr userData);

    [StructLayout(LayoutKind.Sequential)]
    internal struct llama_model_params
    {
        public IntPtr devices;
        public IntPtr tensor_buft_overrides;
        public int n_gpu_layers;
        public int split_mode;
        public int load_mode;
        public int lazy_mode;
        public int main_gpu;
        public IntPtr tensor_split;
        public IntPtr progress_callback;
        public IntPtr progress_callback_user_data;
        public IntPtr kv_overrides;
        public byte vocab_only;
        public byte check_tensors;
        public byte use_extra_bufts;
        public byte no_host;
        public byte no_alloc;
        public byte load_mtp;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct llama_context_params
    {
        public uint n_ctx;
        public uint n_batch;
        public uint n_ubatch;
        public uint n_seq_max;
        public uint n_rs_seq;
        public uint n_outputs_max;
        public uint n_outputs_max_per_seq;
        public int n_threads;
        public int n_threads_batch;
        public int ctx_type;
        public int rope_scaling_type;
        public int pooling_type;
        public int attention_type;
        public int flash_attn_type;
        public float rope_freq_base;
        public float rope_freq_scale;
        public float yarn_ext_factor;
        public float yarn_attn_factor;
        public float yarn_beta_fast;
        public float yarn_beta_slow;
        public uint yarn_orig_ctx;
        public IntPtr cb_eval;
        public IntPtr cb_eval_user_data;
        public int type_k;
        public int type_v;
        public int type_act;
        public nuint moe_cache_size;
        public float moe_cache_cpu_share;
        public nuint moe_cache_host_size;
        public IntPtr kv_offload_dir;
        public IntPtr abort_callback;
        public IntPtr abort_callback_data;
        public byte embeddings;
        public byte offload_kqv;
        public byte no_perf;
        public byte op_offload;
        public byte swa_full;
        public byte kv_unified;
        public IntPtr samplers;
        public nuint n_samplers;
        public IntPtr ctx_other;
    }

    [DllImport(GgmlDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nuint ggml_backend_reg_count();

    [DllImport(GgmlDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ggml_backend_load_all_from_path([MarshalAs(UnmanagedType.LPUTF8Str)] string dirPath);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_backend_init();

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern llama_model_params llama_model_default_params();

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern llama_context_params llama_context_default_params();

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr llama_model_load_from_file(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathModel,
        llama_model_params mparams);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_model_free(IntPtr model);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr llama_init_from_model(IntPtr model, llama_context_params cparams);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_free(IntPtr ctx);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint llama_n_ctx(IntPtr ctx);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr llama_get_memory(IntPtr ctx);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool llama_memory_seq_rm(IntPtr mem, int seqId, int p0, int p1);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr llama_model_get_vocab(IntPtr model);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int llama_vocab_n_tokens(IntPtr vocab);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool llama_vocab_is_eog(IntPtr vocab, int token);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int llama_model_meta_val_str(
        IntPtr model,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
        byte* buf,
        nuint bufSize);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr llama_model_chat_template(IntPtr model, IntPtr name);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int llama_tokenize(
        IntPtr vocab,
        byte* text,
        int textLen,
        int* tokens,
        int nTokensMax,
        [MarshalAs(UnmanagedType.I1)] bool addSpecial,
        [MarshalAs(UnmanagedType.I1)] bool parseSpecial);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int llama_token_to_piece(
        IntPtr vocab,
        int token,
        byte* buf,
        int length,
        int lstrip,
        [MarshalAs(UnmanagedType.I1)] bool special);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr llama_batch_ext_init(IntPtr ctx);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_batch_ext_free(IntPtr batch);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_batch_ext_clear(IntPtr batch);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int llama_batch_ext_add_token(IntPtr batch, int seqId, int token);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool llama_batch_ext_set_pos(IntPtr batch, int idx, int* pos);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool llama_batch_ext_set_output_logits(
        IntPtr batch,
        int idx,
        [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int llama_process(IntPtr ctx, int processType, IntPtr batch);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern float* llama_get_logits_ith(IntPtr ctx, int i);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_set_abort_callback(
        IntPtr ctx,
        GgmlAbortCallback? abortCallback,
        IntPtr abortCallbackData);

    internal static string ReadMetaStr(IntPtr model, string key)
    {
        Span<byte> buf = stackalloc byte[256];
        fixed (byte* p = buf)
        {
            int len = llama_model_meta_val_str(model, key, p, (nuint)buf.Length);
            return len > 0 ? Encoding.UTF8.GetString(p, len) : string.Empty;
        }
    }

    internal static int[] Tokenize(IntPtr vocab, string text, bool addSpecial, bool parseSpecial)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<int>();
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        fixed (byte* pText = utf8)
        {
            int n = llama_tokenize(vocab, pText, utf8.Length, null, 0, addSpecial, parseSpecial);
            if (n >= 0) return Array.Empty<int>();
            int count = -n;
            int[] tokens = new int[count];
            fixed (int* pTok = tokens)
            {
                int got = llama_tokenize(vocab, pText, utf8.Length, pTok, count, addSpecial, parseSpecial);
                if (got <= 0) return Array.Empty<int>();
                if (got < count) Array.Resize(ref tokens, got);
                return tokens;
            }
        }
    }
}

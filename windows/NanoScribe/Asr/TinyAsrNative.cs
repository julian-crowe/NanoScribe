using System.Runtime.InteropServices;

namespace NanoScribe.Asr;

internal static class TinyAsrNative
{
    private const string DllName = "tinyasr.dll";

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint tinyasr_version();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tinyasr_load_file(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string asrPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string vadPath,
        byte[] err,
        nuint errLen);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int tinyasr_set_para_file(
        IntPtr models,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string paraPath,
        byte[] err,
        nuint errLen);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tinyasr_set_threads(IntPtr models, uint threads);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint tinyasr_lang_count(IntPtr models);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tinyasr_lang(IntPtr models, uint index);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tinyasr_free(IntPtr models);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tinyasr_session_new(
        IntPtr models,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string lang,
        IntPtr clockFn,
        uint beam,
        int lowCpu,
        byte[] err,
        nuint errLen);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tinyasr_session_push(
        IntPtr session,
        float[] pcm,
        nuint count);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tinyasr_session_finish(IntPtr session);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tinyasr_session_set_context(
        IntPtr session,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? description,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? caption,
        float score);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tinyasr_session_free(IntPtr session);

    internal static string PtrToUtf8(IntPtr ptr)
    {
        return ptr == IntPtr.Zero ? "[]" : (Marshal.PtrToStringUTF8(ptr) ?? "[]");
    }

    internal static string ErrToString(byte[] err)
    {
        int len = Array.IndexOf(err, (byte)0);
        if (len < 0) len = err.Length;
        return System.Text.Encoding.UTF8.GetString(err, 0, len);
    }
}

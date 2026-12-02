using System;
using System.Runtime.InteropServices;

namespace Stellar.PhotoStudio;

// Raw COM / Media Foundation surface for the music decode (AudioDecoder.MediaFoundation.cs) — the subset of the
// Experiment plugin's VoiceNative that Motion Studio needs. Every signature is BLITTABLE (pointers / ints only, no
// SetLastError), so a call has no marshalling stub allocations.
internal static unsafe class MfNative
{
    // ── ole32 (COM apartment for the Media Foundation decode thread) ──────────────────────────────────────────────
    [DllImport("ole32", ExactSpelling = true)]
    public static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32", ExactSpelling = true)]
    public static extern void CoUninitialize();

    public const uint CoInitMultithreaded = 0x0;

    // ── Media Foundation ─────────────────────────────────────────────────────────────────────────────────────────
    [DllImport("mfplat", ExactSpelling = true)]
    public static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat", ExactSpelling = true)]
    public static extern int MFShutdown();

    [DllImport("mfplat", ExactSpelling = true)]
    public static extern int MFCreateMediaType(IntPtr* mediaType);

    [DllImport("mfreadwrite", ExactSpelling = true, CharSet = CharSet.Unicode)]
    public static extern int MFCreateSourceReaderFromURL(string url, IntPtr attributes, IntPtr* reader);

    // ── COM helpers ──────────────────────────────────────────────────────────────────────────────────────────────
    // Function pointer for vtable slot `index` of COM object `obj` (slot = index * 8 on x64).
    public static IntPtr Slot(IntPtr obj, int index) => (*(IntPtr**)obj)[index];

    public static void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero) ((delegate* unmanaged<IntPtr, uint>)Slot(obj, 2))(obj);
    }
}

using System.Runtime.InteropServices;
using Neoplex.Core.Nvim;

namespace Neoplex.App;

/// <summary>
/// The Windows clipboard for the clipboard provider. Uses the Win32 API, which
/// works from the rpc reader thread, so nvim's request never waits on the UI thread.
/// </summary>
/// <remarks>
/// nvim's register type is kept in a private format next to the text, so a
/// linewise or blockwise yank pastes back the same way. Another app that
/// copies empties the clipboard, which drops it.
/// </remarks>
internal sealed unsafe partial class Clipboard(nint owner) : IClipboardStore
{
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x2;
    private static readonly uint RegTypeFormat = RegisterClipboardFormatW("Neoplex.RegType");

    public (string Text, string RegType) Get()
    {
        using var _ = Open(nint.Zero);
        return (Read(CF_UNICODETEXT) ?? "", Read(RegTypeFormat) ?? "");
    }

    public void Set(string text, string regType)
    {
        // The owner must be a window: with none, EmptyClipboard makes SetClipboardData fail.
        using var _ = Open(owner);
        if (!EmptyClipboard()) throw new IOException("could not empty the clipboard");
        Write(CF_UNICODETEXT, text);
        Write(RegTypeFormat, regType);
    }

    private static Opened Open(nint window)
    {
        // Another app can hold the clipboard for a moment, so retry briefly.
        for (int i = 0; i < 20; i++)
        {
            if (OpenClipboard(window)) return new Opened();
            Thread.Sleep(10);
        }
        throw new IOException("the clipboard is in use by another app");
    }

    private readonly struct Opened : IDisposable
    {
        public void Dispose() => CloseClipboard();
    }

    private static string? Read(uint format)
    {
        var handle = GetClipboardData(format);
        if (handle == 0) return null;
        var p = GlobalLock(handle);
        if (p == 0) return null;
        try
        {
            // Text up to its terminating NUL, never past the block.
            int maxChars = (int)(GlobalSize(handle) / 2);
            var span = new ReadOnlySpan<char>((void*)p, maxChars);
            int end = span.IndexOf('\0');
            return new string(end < 0 ? span : span[..end]);
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static void Write(uint format, string text)
    {
        nuint bytes = (nuint)(text.Length + 1) * 2;
        var handle = GlobalAlloc(GMEM_MOVEABLE, bytes);
        if (handle == 0) throw new OutOfMemoryException();
        var p = GlobalLock(handle);
        var span = new Span<char>((void*)p, text.Length + 1);
        text.CopyTo(span);
        span[text.Length] = '\0';
        GlobalUnlock(handle);
        // On success the clipboard owns the memory; on failure it is still ours.
        if (SetClipboardData(format, handle) == 0)
        {
            GlobalFree(handle);
            throw new IOException("could not set the clipboard");
        }
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint newOwner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll")]
    private static partial nint GetClipboardData(uint format);

    [LibraryImport("user32.dll")]
    private static partial nint SetClipboardData(uint format, nint memory);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormatW(string name);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalLock(nint memory);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial nuint GlobalSize(nint memory);
}

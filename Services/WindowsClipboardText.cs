using System.Runtime.InteropServices;

namespace AIMaster.Services;

internal static class WindowsClipboardText
{
    private const uint UnicodeText = 13;
    private const uint MoveableMemory = 0x0002;

    internal static async Task<bool> CopyWithRetryAsync(string text, Func<string, bool> tryWrite, CancellationToken ct)
    {
        const int maxAttempts = 20;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (tryWrite(text)) return true;
            if (attempt < maxAttempts - 1) await Task.Delay(60, ct);
        }
        return false;
    }

    internal static bool TryWrite(nint owner, string text)
    {
        if (owner == 0 || !OpenClipboard(owner)) return false;
        nint memory = 0;
        try
        {
            var chars = (text.ReplaceLineEndings("\r\n") + '\0').ToCharArray();
            memory = GlobalAlloc(MoveableMemory, (nuint)chars.Length * sizeof(char));
            if (memory == 0) return false;
            var target = GlobalLock(memory);
            if (target == 0) return false;
            try { Marshal.Copy(chars, 0, target, chars.Length); }
            finally { GlobalUnlock(memory); }

            if (!EmptyClipboard() || SetClipboardData(UnicodeText, memory) == 0) return false;
            memory = 0; // Windows owns the memory once SetClipboardData succeeds.
            return true;
        }
        finally
        {
            if (memory != 0) GlobalFree(memory);
            CloseClipboard();
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint owner);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern nint SetClipboardData(uint format, nint memory);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint memory);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint memory);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memory);
}

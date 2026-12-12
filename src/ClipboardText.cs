using System.Runtime.InteropServices;

namespace WfSysMon;

// Texto da area de transferencia, para colar com Ctrl+V nos terminais que repassam a tecla ao app
// (nos que colam por conta propria, o texto ja chega como teclas digitadas).
static class ClipboardText
{
    const uint CfUnicodeText = 13;

    public static string? Read()
    {
        if (!IsClipboardFormatAvailable(CfUnicodeText)) return null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(0)) break;
            if (attempt == 4) return null;
            Thread.Sleep(20);  // outro programa esta com a area de transferencia aberta
        }
        try
        {
            var handle = GetClipboardData(CfUnicodeText);
            if (handle == 0) return null;
            var ptr = GlobalLock(handle);
            if (ptr == 0) return null;
            try { return Marshal.PtrToStringUni(ptr); }
            finally { GlobalUnlock(handle); }
        }
        finally
        {
            CloseClipboard();
        }
    }

    [DllImport("user32.dll")] static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern nint GetClipboardData(uint format);
    [DllImport("kernel32.dll")] static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(nint handle);
}

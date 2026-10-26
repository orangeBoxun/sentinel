using System.Runtime.InteropServices;

namespace Sentinel.Platform;

/// <summary>
/// 往剪贴板写文本，失败时返回一句能看懂的原因。
///
/// <para>
/// 不用 WPF 的 <c>Clipboard.SetText</c>：它走 OLE，剪贴板被远程桌面 / 输入法 / 剪贴板管理器占着时
/// 会抛 CLIPBRD_E_CANT_OPEN，而且它内部的重试是在调用线程上 Sleep —— 在 UI 线程上就是"点一下卡住"。
/// 这里直接走 Win32（OpenClipboard / EmptyClipboard / SetClipboardData），由调用方放到后台线程去跑，
/// 失败时把 Win32 错误码一起带出来，才分得清是"被占用"还是别的原因。
/// </para>
/// </summary>
public static class ClipboardWriter
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    /// <summary>成功返回 null；失败返回原因。</summary>
    public static string? SetText(string text, TimeSpan? timeout = null)
    {
        if (string.IsNullOrEmpty(text))
            return "没有可复制的内容。";

        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromMilliseconds(1500));
        var lastError = 0;

        while (DateTime.UtcNow < deadline)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                lastError = Marshal.GetLastWin32Error();
                Thread.Sleep(50);
                continue;
            }

            try
            {
                if (!EmptyClipboard())
                {
                    lastError = Marshal.GetLastWin32Error();
                }
                else if (TryPut(text, out var error))
                {
                    return null;
                }
                else
                {
                    lastError = error;
                }
            }
            finally
            {
                CloseClipboard();
            }

            Thread.Sleep(50);
        }

        return lastError switch
        {
            5 => "剪贴板被别的程序占着（拒绝访问）—— 远程桌面、输入法、剪贴板管理器都可能，稍后再试。",
            0 => "剪贴板一直没让打开（没有返回错误码），稍后再试。",
            _ => $"剪贴板写入失败（Win32 错误 {lastError}）。",
        };
    }

    private static bool TryPut(string text, out int error)
    {
        var bytes = (text.Length + 1) * sizeof(char);
        var mem = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);

        if (mem == IntPtr.Zero)
        {
            error = Marshal.GetLastWin32Error();
            return false;
        }

        var target = GlobalLock(mem);

        if (target == IntPtr.Zero)
        {
            error = Marshal.GetLastWin32Error();
            GlobalFree(mem);
            return false;
        }

        Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
        Marshal.WriteInt16(target, text.Length * sizeof(char), 0);
        GlobalUnlock(mem);

        if (SetClipboardData(CfUnicodeText, mem) != IntPtr.Zero)
        {
            error = 0;
            return true;
        }

        error = Marshal.GetLastWin32Error();
        GlobalFree(mem);
        return false;
    }
}

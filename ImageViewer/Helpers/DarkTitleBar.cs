using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ImageViewer.Helpers;

/// <summary>ウィンドウのタイトルバーを、画面のテーマに合わせます。</summary>
public static class DarkTitleBar
{
    // Windows 10 20H1 以降は 20、それより前の Windows 10 では 19 が使われます。
    private const int UseImmersiveDarkMode = 20;
    private const int UseImmersiveDarkModeBefore20H1 = 19;

    /// <summary>SourceInitialized 以降に呼び出します。未対応の Windows では何もしません。</summary>
    public static void Apply(Window window, bool isDark)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        int enabled = isDark ? 1 : 0;
        try
        {
            if (DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref enabled, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, UseImmersiveDarkModeBefore20H1, ref enabled, sizeof(int));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // 見た目だけの設定なので、失敗しても通常のタイトルバーで続行します。
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);
}

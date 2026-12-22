using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace ImageViewer.Helpers.Resident;

/// <summary>
/// 通知領域（タスクトレイ）のアイコン。常駐中の目印と、画像を開く・常駐を終了するためのメニューを提供します。
/// Windows Forms を参照せず、Shell_NotifyIcon を直接呼びます（WPF との型の衝突を避けるためです）。
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const int WM_TRAY = 0x8001;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const uint NIM_ADD = 0, NIM_DELETE = 2;
    private const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    private const uint MF_STRING = 0, MF_SEPARATOR = 0x800;
    private const uint TPM_RIGHTBUTTON = 0x0002, TPM_RETURNCMD = 0x0100;
    private const int MenuOpen = 1, MenuExit = 2;
    private const int WM_CLOSE = 0x0010, WM_ENDSESSION = 0x0016;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private readonly HwndSource source;
    private readonly string tooltip;
    private readonly uint taskbarCreatedMessage;
    private IntPtr icon;
    private bool isAdded;
    private bool isDisposed;

    /// <summary>アイコンのクリック、またはメニューの「開く」を選んだとき。</summary>
    public event Action? OpenRequested;

    /// <summary>メニューの「常駐を終了」を選んだとき。</summary>
    public event Action? ExitRequested;

    public TrayIcon(string tooltip)
    {
        this.tooltip = tooltip;
        // メッセージ専用ウィンドウ（HWND_MESSAGE）はブロードキャストを受け取れず、エクスプローラーの再起動（TaskbarCreated）も、
        // インストーラーやサインアウトからの終了要求（WM_ENDSESSION）も届きません。そのため、表示しないトップレベルのウィンドウを使います。
        // GitHub 版の名前は、アンインストーラーが常駐しているアプリを探すのに使います。Store 版を終わらせないよう、名前を分けます。
        source = new HwndSource(new HwndSourceParameters(AppEdition.IsStore ? "ImageViewer.Store.Tray" : "ImageViewerTray")
        {
            WindowStyle = 0,
            ExtendedWindowStyle = WS_EX_TOOLWINDOW,
            Width = 0,
            Height = 0,
        });
        source.AddHook(WndProc);
        // エクスプローラーが再起動したときは、アイコンが消えるため登録し直します。
        taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
        icon = LoadSmallIcon(Environment.ProcessPath);
        Add();
    }

    private void Add()
    {
        var data = CreateData();
        isAdded = Shell_NotifyIcon(NIM_ADD, ref data);
    }

    private NotifyIconData CreateData() => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(),
        hWnd = source.Handle,
        uID = 1,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_TRAY,
        hIcon = icon,
        szTip = tooltip,
        szInfo = "",
        szInfoTitle = "",
    };

    private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WM_TRAY)
        {
            int mouse = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouse == WM_LBUTTONUP) OpenRequested?.Invoke();
            else if (mouse == WM_RBUTTONUP) ShowMenu(hwnd);
            handled = true;
        }
        else if (taskbarCreatedMessage != 0 && message == taskbarCreatedMessage)
        {
            Add();
        }
        else if ((message == WM_ENDSESSION && wParam != IntPtr.Zero) || message == WM_CLOSE)
        {
            // インストーラー（再起動マネージャー）やサインアウトから終了を求められたときは、常駐を終えます。
            // 終了しないと、更新中のファイルを使い続け、古い版が次の起動要求を受け付けてしまいます。
            ExitRequested?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ShowMenu(IntPtr hwnd)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenu(menu, MF_STRING, MenuOpen, $"{AppInfo.DisplayName}を開く");
            AppendMenu(menu, MF_SEPARATOR, 0, null);
            AppendMenu(menu, MF_STRING, MenuExit, "常駐を終了");
            GetCursorPos(out var point);
            // メニューの外をクリックしたときに閉じるよう、先にこのウィンドウを前面にします。
            SetForegroundWindow(hwnd);
            int command = TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD, point.X, point.Y, 0, hwnd, IntPtr.Zero);
            PostMessage(hwnd, 0, IntPtr.Zero, IntPtr.Zero);
            if (command == MenuOpen) OpenRequested?.Invoke();
            else if (command == MenuExit) ExitRequested?.Invoke();
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static IntPtr LoadSmallIcon(string? path)
    {
        if (string.IsNullOrEmpty(path)) return IntPtr.Zero;
        var small = new IntPtr[1];
        return ExtractIconEx(path, 0, null, small, 1) > 0 ? small[0] : IntPtr.Zero;
    }

    public void Dispose()
    {
        if (isDisposed) return;
        isDisposed = true;
        if (isAdded)
        {
            // アイコンを消し忘れると、終了後もマウスを重ねるまで残ります。
            var data = CreateData();
            Shell_NotifyIcon(NIM_DELETE, ref data);
        }
        source.RemoveHook(WndProc);
        source.Dispose();
        if (icon != IntPtr.Zero) DestroyIcon(icon);
        icon = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, IntPtr[]? large, IntPtr[]? small, uint count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, nuint id, string? text);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}

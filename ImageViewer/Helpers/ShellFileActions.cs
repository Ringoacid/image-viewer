using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace ImageViewer.Helpers;

/// <summary>ごみ箱への移動、エクスプローラーでの表示、「プログラムから開く」を Windows のシェルで実行します。</summary>
internal static class ShellFileActions
{
    private const uint FileOperationDelete = 3;
    private const ushort FileOperationSilent = 0x0004;
    private const ushort FileOperationNoConfirmation = 0x0010;
    private const ushort FileOperationAllowUndo = 0x0040;
    private const ushort FileOperationNoErrorUi = 0x0400;
    private const ushort FileOperationWantNukeWarning = 0x4000;
    private const int OpenAsExecute = 0x04;
    private const int ErrorCancelled = unchecked((int)0x800704C7);

    /// <summary>
    /// ファイルをごみ箱へ移動します。利用者が取り消した場合は false を返します。
    /// ごみ箱のないドライブでは完全に削除する前に、Windows が確認を表示します。
    /// </summary>
    public static bool MoveToRecycleBin(string path, IntPtr owner)
    {
        var operation = new ShFileOperation
        {
            Owner = owner,
            Function = FileOperationDelete,
            // 複数のパスを区切る形式のため、末尾に空の文字列を加えます。
            From = Path.GetFullPath(path) + '\0',
            Flags = (ushort)(FileOperationAllowUndo | FileOperationNoConfirmation | FileOperationSilent
                | FileOperationNoErrorUi | FileOperationWantNukeWarning),
        };
        int result = SHFileOperation(ref operation);
        if (operation.AnyOperationsAborted) return false;
        if (result != 0) throw new IOException($"ごみ箱へ移動できませんでした（エラー 0x{result:X}）。");
        return !File.Exists(path);
    }

    /// <summary>ファイルのあるフォルダーをエクスプローラーで開き、そのファイルを選択します。</summary>
    public static void ShowInExplorer(string path)
    {
        int hr = SHParseDisplayName(Path.GetFullPath(path), IntPtr.Zero, out var item, 0, out _);
        Marshal.ThrowExceptionForHR(hr);
        try { Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0)); }
        finally { Marshal.FreeCoTaskMem(item); }
    }

    /// <summary>Windows の「プログラムから開く」を表示し、選んだアプリでファイルを開きます。取り消した場合は false を返します。</summary>
    public static bool OpenWith(string path, IntPtr owner)
    {
        var info = new OpenAsInfo { File = Path.GetFullPath(path), Flags = OpenAsExecute };
        int hr = SHOpenWithDialog(owner, ref info);
        if (hr == ErrorCancelled) return false;
        if (hr < 0) throw new Win32Exception(hr);
        return true;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOperation
    {
        public IntPtr Owner;
        public uint Function;
        public string From;
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool AnyOperationsAborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenAsInfo
    {
        public string File;
        public string? ClassName;
        public int Flags;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref ShFileOperation operation);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr item, uint attributesIn, out uint attributesOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr folder, uint count, IntPtr items, uint flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHOpenWithDialog(IntPtr owner, ref OpenAsInfo info);
}

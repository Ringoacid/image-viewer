using System.IO;
using System.Runtime.InteropServices;

namespace ImageViewer.Helpers;

/// <summary>
/// エクスプローラーの窓に表示されている項目のパスです。<see cref="IsFolder"/> が false のときは、
/// 検索結果やライブラリのように、複数のフォルダーの項目を並べた窓から読んでいます。
/// </summary>
internal sealed record ExplorerViewItems(IReadOnlyList<string> Paths, bool IsFolder);

/// <summary>
/// 同じフォルダーを表示しているエクスプローラーの窓から、表示されている順にファイルのパスを取得します。
/// 並べ替えやグループ化は、エクスプローラーで見えている順のまま返します。
/// </summary>
internal static class ExplorerViewOrder
{
    private const uint ItemsSelection = 0x1;
    private const uint ItemsAllView = 0x2;
    private const uint ItemsViewOrder = 0x80000000;
    private const uint NameFileSystemPath = 0x80058000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private static readonly Guid ShellWindowsClassId = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid TopLevelBrowserService = new("4C96BE40-915C-11CF-99D3-00AA004AE837");

    /// <summary>
    /// <paramref name="directory"/> を表示している窓の並び順を返します。該当する窓がない場合や、
    /// エクスプローラーが応答しない場合は null を返します。<paramref name="selectedFile"/> を選択している窓を優先します。
    /// 検索結果のようにフォルダー以外を表示している窓は、<paramref name="selectedFile"/> を選択しているときだけ使います。
    /// </summary>
    public static Task<ExplorerViewItems?> ReadAsync(string directory, string? selectedFile)
    {
        var completion = new TaskCompletionSource<ExplorerViewItems?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // シェルの窓は STA から扱います。エクスプローラーが固まっても呼び出し元を待たせないよう、専用のスレッドで読みます。
        var thread = new Thread(() =>
        {
            // 並び順は補助の情報なので、読めなかった理由にかかわらずファイル名の順に戻します。
            try { completion.TrySetResult(Read(directory, selectedFile)); }
            catch (Exception) { completion.TrySetResult(null); }
        }) { IsBackground = true, Name = "Explorer view order" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return WaitAsync(completion.Task);

        static async Task<ExplorerViewItems?> WaitAsync(Task<ExplorerViewItems?> task)
        {
            try { return await task.WaitAsync(Timeout); }
            catch (TimeoutException) { return null; }
        }
    }

    private static ExplorerViewItems? Read(string directory, string? selectedFile)
    {
        string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string? selectedName = selectedFile is null ? null : Path.GetFileName(selectedFile);
        var type = Type.GetTypeFromCLSID(ShellWindowsClassId, throwOnError: true)!;
        var windows = (IShellWindows)Activator.CreateInstance(type)!;
        ExplorerViewItems? fallback = null;
        try
        {
            int count = windows.Count;
            for (int i = 0; i < count; i++)
            {
                var view = GetFolderView(windows, i);
                if (view is null) continue;
                try
                {
                    var folder = GetFolderPidl(view);
                    if (folder == IntPtr.Zero) continue;
                    try
                    {
                        string? path = GetFileSystemPath(folder);
                        if (path is null || !string.Equals(Path.TrimEndingDirectorySeparator(path), target, StringComparison.OrdinalIgnoreCase))
                        {
                            // 検索結果では別のフォルダーに同じ名前のファイルがあるため、選択はフルパスで比べます。
                            if (selectedFile is not null && ReadPaths(view, folder, ItemsSelection)
                                .Any(item => string.Equals(item, selectedFile, StringComparison.OrdinalIgnoreCase)))
                                return new(ReadPaths(view, folder, ItemsAllView | ItemsViewOrder), IsFolder: false);
                            continue;
                        }
                        // 同じフォルダーの窓やタブが複数あるときは、開いたファイルを選んでいる窓を使います。
                        bool selected = selectedName is not null && ReadPaths(view, folder, ItemsSelection)
                            .Any(item => string.Equals(Path.GetFileName(item), selectedName, StringComparison.OrdinalIgnoreCase));
                        if (!selected && fallback is not null) continue;
                        var paths = new ExplorerViewItems(ReadPaths(view, folder, ItemsAllView | ItemsViewOrder), IsFolder: true);
                        if (selected || selectedName is null) return paths;
                        fallback = paths;
                    }
                    finally { Marshal.FreeCoTaskMem(folder); }
                }
                finally { Marshal.ReleaseComObject(view); }
            }
        }
        finally { Marshal.ReleaseComObject(windows); }
        return fallback;
    }

    private static IFolderView? GetFolderView(IShellWindows windows, int index)
    {
        object? window = null;
        try
        {
            window = windows.Item(index);
            if (window is not IServiceProvider provider) return null;
            var service = TopLevelBrowserService;
            var browserId = typeof(IShellBrowser).GUID;
            if (provider.QueryService(ref service, ref browserId, out var browserObject) < 0) return null;
            var browser = (IShellBrowser)browserObject;
            try
            {
                if (browser.QueryActiveShellView(out var view) < 0 || view is null) return null;
                if (view is IFolderView folderView) return folderView;
                Marshal.ReleaseComObject(view);
                return null;
            }
            finally { Marshal.ReleaseComObject(browser); }
        }
        catch (COMException) { return null; }
        finally { if (window is not null && Marshal.IsComObject(window)) Marshal.ReleaseComObject(window); }
    }

    private static IntPtr GetFolderPidl(IFolderView view)
    {
        var persistId = typeof(IPersistFolder2).GUID;
        if (view.GetFolder(ref persistId, out var folderObject) < 0) return IntPtr.Zero;
        try { return ((IPersistFolder2)folderObject).GetCurFolder(out var pidl) < 0 ? IntPtr.Zero : pidl; }
        finally { Marshal.ReleaseComObject(folderObject); }
    }

    private static List<string> ReadPaths(IFolderView view, IntPtr folder, uint flags)
    {
        var paths = new List<string>();
        var enumId = typeof(IEnumIDList).GUID;
        if (view.Items(flags, ref enumId, out var enumObject) < 0) return paths;
        var items = (IEnumIDList)enumObject;
        try
        {
            // エクスプローラーとの往復を減らすため、まとめて受け取ります。
            var batch = new IntPtr[512];
            while (items.Next((uint)batch.Length, batch, out uint fetched) >= 0 && fetched > 0)
            {
                for (int i = 0; i < fetched; i++)
                {
                    IntPtr child = batch[i];
                    IntPtr full = ILCombine(folder, child);
                    try
                    {
                        if (full != IntPtr.Zero && GetFileSystemPath(full) is { } path) paths.Add(path);
                    }
                    finally
                    {
                        ILFree(full);
                        Marshal.FreeCoTaskMem(child);
                    }
                }
            }
        }
        finally { Marshal.ReleaseComObject(items); }
        return paths;
    }

    private static string? GetFileSystemPath(IntPtr pidl)
    {
        if (SHGetNameFromIDList(pidl, NameFileSystemPath, out var name) < 0) return null;
        try { return Marshal.PtrToStringUni(name); }
        finally { Marshal.FreeCoTaskMem(name); }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetNameFromIDList(IntPtr pidl, uint sigdn, out IntPtr name);

    [DllImport("shell32.dll")]
    private static extern IntPtr ILCombine(IntPtr parent, IntPtr child);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        int Count { get; }
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object Item([MarshalAs(UnmanagedType.Struct)] object index);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig]
        int QueryService(ref Guid service, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object instance);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        // QueryActiveShellView より前のメソッドは呼ばないため、並びだけを合わせています。
        void GetWindow();
        void ContextSensitiveHelp();
        void InsertMenusSB();
        void SetMenuSB();
        void RemoveMenusSB();
        void SetStatusTextSB();
        void EnableModelessSB();
        void TranslateAcceleratorSB();
        void BrowseObject();
        void GetViewStateStream();
        void GetControlWindow();
        void SendControlMsg();
        [PreserveSig]
        int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out object? view);
    }

    [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView
    {
        void GetCurrentViewMode();
        void SetCurrentViewMode();
        [PreserveSig]
        int GetFolder(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object folder);
        void Item();
        void ItemCount();
        [PreserveSig]
        int Items(uint flags, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object items);
    }

    [ComImport, Guid("1AC3D9F0-175C-11D1-95BE-00609797EA4F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFolder2
    {
        void GetClassID();
        void Initialize();
        [PreserveSig]
        int GetCurFolder(out IntPtr pidl);
    }

    [ComImport, Guid("000214F2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumIDList
    {
        [PreserveSig]
        int Next(uint count, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] items, out uint fetched);
    }
}

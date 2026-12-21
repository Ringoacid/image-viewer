<#
  画像を「ダブルクリックしてから表示されるまで」の時間を測ります。

  関連付けを変えずに、ダブルクリックに近い経路でアプリにファイルを渡します。
  Image Viewer（MSIX）は、関連付けから起動されたときと同じく、AUMID を指定してファイルの場所を引数で渡します（IApplicationActivationManager）。
  Windows のフォトは、フォトが用意している ms-photos:viewer?fileName=... を開きます。
  そのうえで、
  そのアプリのウィンドウの中央が、make-large-images.py が描いた赤紫の円の色になるまでを測ります。
  ウィンドウの中身は PrintWindow で描かせて読むので、ほかのウィンドウが前面にあっても測れます（2 ms ごとに調べます）。
  既定のアプリ（関連付け）は変更しません。

  例:
    ./measure-open-time.ps1 -Photos -ProcessName Photos -Image C:\bench\large-8000x6000.jpg -Runs 5 -Mode Cold
#>
[CmdletBinding()]
param (
    # Image Viewer（MSIX）の AUMID。ファイルの場所を引数で渡します。
    [string]$Aumid,
    # Windows のフォトで開くときに指定します（ms-photos:viewer?fileName=... を開きます）。
    [switch]$Photos,
    # 表示するウィンドウを持つプロセスの名前（拡張子なし）。
    [Parameter(Mandatory)] [string]$ProcessName,
    # 同じ名前のほかのプロセス（たとえば普段使っているインストール版）を数えたり終わらせたりしないよう、実行ファイルの場所で絞ります。
    [string]$ProcessPathPrefix,
    [Parameter(Mandatory)] [string]$Image,
    [int]$Runs = 5,
    # Cold: 毎回プロセスを終わらせてから開く。Warm: 前のウィンドウを閉じるだけで、プロセスは残す（常駐など）。
    [ValidateSet('Cold', 'Warm')] [string]$Mode = 'Cold',
    [int]$TimeoutSeconds = 60,
    [int]$PauseSeconds = 4
)

$ErrorActionPreference = 'Stop'
Add-Type -ReferencedAssemblies System.Drawing @'
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

public static class OpenTimer
{
    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IApplicationActivationManager
    {
        [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, [MarshalAs(UnmanagedType.LPWStr)] string arguments, int options, out uint processId);
    }
    [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")] class ApplicationActivationManager { }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern uint GetPixel(IntPtr dc, int x, int y);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
    [DllImport("user32.dll")] static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG msg);
    public static void PumpMessages()
    {
        MSG msg;
        while (PeekMessage(out msg, IntPtr.Zero, 0, 0, 1)) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
    }

    public static IntPtr LastWindow;

    /// <summary>ファイルを渡してアプリを起動し、そのアプリのウィンドウの中央が目印の色になるまでのミリ秒を返します。</summary>
    /// <param name="aumid">MSIX のアプリの AUMID。ファイルの場所を引数で渡します（関連付けから起動されたデスクトップ アプリと同じ渡し方）。空のときは uri をシェルで開きます。</param>
    public static double Measure(string aumid, string uri, string path, string processName, string pathPrefix, int r, int g, int b, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        if (!string.IsNullOrEmpty(aumid))
        {
            var manager = (IApplicationActivationManager)new ApplicationActivationManager();
            uint pid;
            int hr = manager.ActivateApplication(aumid, "\"" + path + "\"", 0, out pid);
            if (hr != 0) throw new COMException("ActivateApplication failed", hr);
        }
        else
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            foreach (IntPtr hwnd in FindWindows(processName, pathPrefix))
            {
                if (CenterMatches(hwnd, r, g, b))
                {
                    LastWindow = hwnd;
                    return watch.Elapsed.TotalMilliseconds;
                }
            }
            // シェルの起動処理はこのスレッドのメッセージで進むため、待つ間もメッセージを処理します。
            PumpMessages();
            System.Threading.Thread.Sleep(2);
        }
        return -1;
    }

    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);

    /// <summary>対象のアプリの、表示中でタイトルのあるトップレベル ウィンドウを探します。</summary>
    static System.Collections.Generic.List<IntPtr> FindWindows(string processName, string pathPrefix)
    {
        var found = new System.Collections.Generic.List<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindowTextLength(hwnd) == 0) return true;
            uint owner;
            GetWindowThreadProcessId(hwnd, out owner);
            try
            {
                using (var process = Process.GetProcessById((int)owner))
                {
                    if (!string.Equals(process.ProcessName, processName, StringComparison.OrdinalIgnoreCase)) return true;
                    if (!string.IsNullOrEmpty(pathPrefix) && !process.MainModule.FileName.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch (Exception) { return true; }
            found.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// ウィンドウの中身を PrintWindow（PW_RENDERFULLCONTENT）で描かせ、中央の画素が目印の色かを調べます。
    /// ほかのウィンドウに隠れていても、前面に出ていなくても調べられます。
    /// </summary>
    static bool CenterMatches(IntPtr hwnd, int r, int g, int b)
    {
        RECT rect;
        if (!GetWindowRect(hwnd, out rect)) return false;
        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        if (width < 50 || height < 50) return false;
        using (var bitmap = new System.Drawing.Bitmap(width, height))
        {
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            {
                IntPtr dc = graphics.GetHdc();
                bool ok = PrintWindow(hwnd, dc, 2);
                graphics.ReleaseHdc(dc);
                if (!ok) return false;
            }
            var c = bitmap.GetPixel(width / 2, height / 2);
            return Math.Abs(c.R - r) < 40 && Math.Abs(c.G - g) < 40 && Math.Abs(c.B - b) < 40;
        }
    }
}
'@
[OpenTimer]::SetProcessDPIAware() | Out-Null
$imagePath = (Resolve-Path -LiteralPath $Image).Path
if (-not $Aumid -and -not $Photos) { throw 'Specify -Aumid or -Photos.' }

function Get-AppProcess {
    @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue |
        Where-Object { -not $ProcessPathPrefix -or ($_.Path -and $_.Path.StartsWith($ProcessPathPrefix, [StringComparison]::OrdinalIgnoreCase)) })
}

function Get-AppMemory {
    $processes = Get-AppProcess
    [pscustomobject]@{
        Processes = $processes.Count
        WorkingSetMB = [math]::Round((($processes | Measure-Object WorkingSet64 -Sum).Sum) / 1MB, 1)
        PrivateMB = [math]::Round((($processes | Measure-Object PrivateMemorySize64 -Sum).Sum) / 1MB, 1)
    }
}

$results = for ($i = 1; $i -le $Runs; $i++) {
    if ($Mode -eq 'Cold') {
        Get-AppProcess | Stop-Process -Force
        Start-Sleep -Seconds $PauseSeconds
    }
    $idle = Get-AppMemory
    $ms = [OpenTimer]::Measure($Aumid, ('ms-photos:viewer?fileName=' + $imagePath), $imagePath, $ProcessName, $ProcessPathPrefix, 230, 0, 200, $TimeoutSeconds * 1000)
    Start-Sleep -Seconds 2
    $shown = Get-AppMemory
    if ([OpenTimer]::LastWindow -ne [IntPtr]::Zero) { [OpenTimer]::PostMessage([OpenTimer]::LastWindow, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null }
    Start-Sleep -Seconds $PauseSeconds
    $after = Get-AppMemory
    [pscustomobject]@{
        Run = $i; Mode = $Mode; Milliseconds = [math]::Round($ms)
        IdleBeforeMB = $idle.PrivateMB; ShownPrivateMB = $shown.PrivateMB; ShownWorkingSetMB = $shown.WorkingSetMB
        AfterClosePrivateMB = $after.PrivateMB; AfterCloseWorkingSetMB = $after.WorkingSetMB; AfterCloseProcesses = $after.Processes
    }
}
$results | Format-Table -AutoSize | Out-String -Width 200
$valid = @($results | Where-Object Milliseconds -ge 0 | Sort-Object Milliseconds)
if ($valid.Count) { "median: {0} ms (min {1}, max {2})" -f $valid[[int][math]::Floor(($valid.Count - 1) / 2)].Milliseconds, $valid[0].Milliseconds, $valid[-1].Milliseconds }

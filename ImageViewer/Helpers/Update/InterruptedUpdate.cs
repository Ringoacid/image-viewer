using System.Diagnostics;
using System.IO;

namespace ImageViewer.Helpers.Update;

/// <summary>
/// ポータブル版の更新が、電源断などで入れ替えの途中に止まったときの後始末。新旧のファイルが混ざったまま使い続けないよう、
/// アプリを起動する前に元へ戻します。
/// </summary>
internal static class InterruptedUpdate
{
    /// <summary>
    /// 途中で止まった更新があれば、元に戻すスクリプトを始めます。true のときは、すぐにアプリを終了してください。
    /// 復元が終わると、スクリプトがアプリを開き直します。
    /// </summary>
    internal static bool TryRestore(string appDirectory, string[] args, Action<ProcessStartInfo> startProcess)
    {
        string workDirectory = Path.Combine(appDirectory, AppUpdateService.WorkDirectoryName);
        // 通常の起動では、ここでファイルの有無を 1 回調べるだけです。
        if (!File.Exists(Path.Combine(workDirectory, AppUpdateService.JournalName))) return false;
        // 入れ替えまたは復元の最中なら、終わった後にアプリが開き直されます。
        if (IsInUse(workDirectory)) return true;
        string script = Path.Combine(workDirectory, AppUpdateService.RestoreScriptName);
        if (!File.Exists(script)) return false;
        try
        {
            var startInfo = AppUpdateService.CreateScriptStartInfo(script, appDirectory);
            startInfo.Environment[AppUpdateService.ReopenVariable] = args.Length > 0 ? args[0] : "";
            startProcess(startInfo);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    /// <summary>更新が終わった後に残った作業用フォルダーを消します。途中で止まった記録があるときと、使用中のときは触れません。</summary>
    internal static void Cleanup(string appDirectory)
    {
        string workDirectory = Path.Combine(appDirectory, AppUpdateService.WorkDirectoryName);
        if (File.Exists(Path.Combine(workDirectory, AppUpdateService.JournalName))) return;
        if (Directory.Exists(workDirectory))
        {
            if (IsInUse(workDirectory)) return;
            Directory.Delete(workDirectory, recursive: true);
        }
        File.Delete(Path.Combine(appDirectory, AppUpdateService.RestoreCommandName));
    }

    private static bool IsInUse(string workDirectory)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(workDirectory, AppUpdateService.LockName), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        // 32（共有違反）と 33（ロック違反）だけが使用中です。書き込めない場所などは使用中とみなさず、復元のスクリプトに理由を表示させます。
        catch (IOException ex) { return (ex.HResult & 0xFFFF) is 32 or 33; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

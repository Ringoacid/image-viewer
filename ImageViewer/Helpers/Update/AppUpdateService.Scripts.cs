using System.IO;
using System.Text;

namespace ImageViewer.Helpers.Update;

/// <summary>更新を適用するスクリプト。</summary>
public sealed partial class AppUpdateService
{
    /// <summary>ポータブル版の更新で使う、アプリのフォルダーの中の作業用フォルダー。パスを長くしすぎないよう、短い名前にします。</summary>
    internal const string WorkDirectoryName = ".update";
    /// <summary>入れ替えの途中であることを示す記録。入れ替えが終わるか、元に戻し終えたときに消します。</summary>
    internal const string JournalName = "journal.txt";
    /// <summary>更新または復元をしているプロセスが、開いたままにするファイル。プロセスが止まると、Windows が閉じます。</summary>
    internal const string LockName = "lock";
    internal const string RestoreScriptName = "restore.ps1";
    /// <summary>アプリが起動できないときに、利用者がダブルクリックして元に戻すためのファイル。</summary>
    internal const string RestoreCommandName = "更新を元に戻す.cmd";
    /// <summary>復元した後に開き直す画像を、復元のスクリプトへ渡す環境変数。</summary>
    internal const string ReopenVariable = "IMAGEVIEWER_REOPEN";

    /// <summary>アプリの終了を待つ時間。終了する前に、回転の保存が終わるのを最大 10 分待つことがあります（App.xaml.cs）。</summary>
    private const int ParentWaitSeconds = 11 * 60;
    /// <summary>同じフォルダーのほかのアプリが終わるのを待つ時間。</summary>
    private const int DefaultWaitSeconds = 60;

    internal static string BuildInstallerUpdateScript(
        int parentPid,
        string installerPath,
        string installDir,
        string? reopenImagePath,
        string scriptPath,
        string failurePath)
    {
        var sb = new StringBuilder();
        AppendUpdateVariables(sb, parentPid, installDir, reopenImagePath, scriptPath, failurePath, DefaultWaitSeconds);
        AppendScriptVariable(sb, "installerPath", installerPath);
        sb.AppendLine(CommonScriptFunctions);
        sb.AppendLine("""
            try {
                Wait-ParentExit
                $info = New-Object System.Diagnostics.ProcessStartInfo
                $info.FileName = $installerPath
                $info.Arguments = '/SILENT /CLOSEAPPLICATIONS /NORESTART /DIR="' + $appDir + '"'
                $info.WorkingDirectory = [System.IO.Path]::GetDirectoryName($installerPath)
                $info.UseShellExecute = $true
                $setup = [System.Diagnostics.Process]::Start($info)
                $setup.WaitForExit()
                if ($setup.ExitCode -ne 0) { throw "インストーラーが完了しませんでした（終了コード $($setup.ExitCode)）。" }
                Remove-Item -LiteralPath $installerPath -Force -ErrorAction SilentlyContinue
            } catch {
                Save-Failure $_.Exception
            } finally {
                Start-App
                Remove-Item -LiteralPath $scriptPath -Force -ErrorAction SilentlyContinue
            }
            """);
        return sb.ToString();
    }

    /// <summary>
    /// ポータブル版のファイルを置き換えるスクリプト。新しいファイルをアプリのフォルダーの中へ写し終え、同じフォルダーのアプリが
    /// すべて終わってから、1 つずつ入れ替えます。途中で失敗したときは、入れ替えたファイルをすべて元に戻します。
    /// 電源が切れるなどしてスクリプトごと止まったときは、残った記録をもとに、次の起動（<see cref="InterruptedUpdate"/>）か
    /// <see cref="RestoreCommandName"/> で元に戻します。
    /// </summary>
    internal static string BuildPortableUpdateScript(
        int parentPid,
        string sourceRoot,
        string stagingRoot,
        string zipPath,
        string appDir,
        string? reopenImagePath,
        string scriptPath,
        string failurePath,
        int waitSeconds = DefaultWaitSeconds,
        bool showMessages = true)
    {
        var sb = new StringBuilder();
        AppendUpdateVariables(sb, parentPid, appDir, reopenImagePath, scriptPath, failurePath, waitSeconds);
        AppendMessageVariables(sb, showMessages);
        AppendScriptVariable(sb, "sourceRoot", TrimTrailingSlashUnlessRoot(sourceRoot));
        AppendScriptVariable(sb, "stagingRoot", stagingRoot);
        AppendScriptVariable(sb, "zipPath", zipPath);
        AppendScriptVariable(sb, "workRoot", Path.Combine(TrimTrailingSlashUnlessRoot(appDir), WorkDirectoryName));
        AppendScriptVariable(sb, "restoreScript", BuildRestoreScript(failurePath, waitSeconds, showMessages));
        AppendScriptVariable(sb, "restoreCommand", RestoreCommandText);
        sb.AppendLine(CommonScriptFunctions);
        sb.AppendLine(PortableScriptFunctions);
        sb.AppendLine("""
            $broken = $false
            $ownsWorkRoot = $false
            try {
                if ([System.IO.File]::Exists($journalPath)) { throw "前回の更新が途中で止まっています。アプリのフォルダーの「$restoreCommandName」を実行してから、もう一度更新してください。" }
                if (-not [System.IO.Directory]::Exists($workRoot)) { [void][System.IO.Directory]::CreateDirectory($workRoot) }
                Enter-WorkRoot
                $ownsWorkRoot = $true
                foreach ($leftover in @($newRoot, $oldRoot)) {
                    if ([System.IO.Directory]::Exists($leftover)) { [System.IO.Directory]::Delete($leftover, $true) }
                }

                # 先にすべて写し、ディスクへ書き終えます。空き容量が足りないときなどは、ここで止まり、今のアプリには触れません。
                $relatives = @(foreach ($file in [System.IO.Directory]::GetFiles($sourceRoot, '*', 'AllDirectories')) {
                    $relative = $file.Substring($sourceRoot.Length).TrimStart('\')
                    $copy = [System.IO.Path]::Combine($newRoot, $relative)
                    [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($copy))
                    [System.IO.File]::Copy($file, $copy)
                    [System.IO.File]::SetAttributes($copy, 'Normal')
                    $stream = New-Object System.IO.FileStream($copy, 'Open', 'ReadWrite', 'None')
                    try { $stream.Flush($true) } finally { $stream.Dispose() }
                    $relative
                })
                Write-Flushed ([System.IO.Path]::Combine($workRoot, 'restore.ps1')) $restoreScript $true
                Wait-ParentExit
                Wait-OtherApps

                # ここから先で止まっても元に戻せるよう、戻す手段と記録を残してから入れ替えます。
                # E は元のファイルを置き換えるもの、A は新しく加えるものです。続けて、新しいファイルと元のファイルの大きさと日時を書きます。
                $entries = @(foreach ($relative in $relatives) {
                    $original = Get-Stamp ([System.IO.Path]::Combine($appDir, $relative))
                    if ($original) { $kind = 'E' } else { $kind = 'A'; $original = '-' }
                    "$kind|$(Get-Stamp ([System.IO.Path]::Combine($newRoot, $relative)))|$original|$relative"
                })
                Write-Flushed $restoreCommandPath $restoreCommand $false
                Write-Flushed "$journalPath.tmp" ([string]::Join("`r`n", $entries)) $false
                [System.IO.File]::Move("$journalPath.tmp", $journalPath)
                try {
                    foreach ($entry in $entries) {
                        $relative = $entry.Split('|')[3]
                        $target = [System.IO.Path]::Combine($appDir, $relative)
                        if ($entry[0] -eq 'E') { Move-File $target ([System.IO.Path]::Combine($oldRoot, $relative)) }
                        Move-File ([System.IO.Path]::Combine($newRoot, $relative)) $target
                    }
                    Remove-Journal
                } catch {
                    $cause = $_.Exception
                    try {
                        Restore-Files
                        Remove-Journal
                    } catch {
                        $broken = $true
                        throw
                    }
                    throw $cause
                }
                Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue
            } catch {
                Save-Failure $_.Exception
            } finally {
                Exit-WorkRoot
                # 元に戻せなかったときは、元のファイルと記録を残します。
                if ($ownsWorkRoot -and -not $broken) { Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue }
                Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue
                if ($broken) { Show-RestoreHelp } else { Start-App }
                Remove-Item -LiteralPath $scriptPath -Force -ErrorAction SilentlyContinue
            }
            """);
        return sb.ToString();
    }

    /// <summary>
    /// 途中で止まった更新を元に戻すスクリプト。作業用フォルダーに置き、アプリのフォルダーは自分の場所から求めます。
    /// 途中でまた止まっても、もう一度実行すれば続きから戻せます。
    /// </summary>
    internal static string BuildRestoreScript(string failurePath, int waitSeconds = DefaultWaitSeconds, bool showMessages = true)
    {
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$waitSeconds = {waitSeconds}");
        AppendScriptVariable(sb, "failurePath", failurePath);
        AppendMessageVariables(sb, showMessages);
        sb.AppendLine($"$reopenImagePath = $env:{ReopenVariable}");
        sb.AppendLine($"$env:{ReopenVariable} = $null");
        sb.AppendLine("""
            $workRoot = $PSScriptRoot
            $appDir = [System.IO.Path]::GetDirectoryName($workRoot)
            $appExePath = [System.IO.Path]::Combine($appDir, 'ImageViewer.exe')
            [System.IO.Directory]::SetCurrentDirectory($appDir)
            """);
        sb.AppendLine(CommonScriptFunctions);
        sb.AppendLine(PortableScriptFunctions);
        sb.AppendLine("""
            # 更新か、ほかの復元が続いているときは、そちらに任せます。
            try { Enter-WorkRoot } catch {
                $cause = $_.Exception
                while ($cause.InnerException) { $cause = $cause.InnerException }
                # 32 と 33 は、ほかのプロセスが lock を使っていることを示します。それ以外は書き込めない場所なので、理由を表示します。
                if (($cause.HResult -band 0xFFFF) -notin 32, 33) {
                    Save-Failure $cause
                    Show-RestoreHelp
                }
                exit
            }
            $restored = $false
            try {
                if ([System.IO.File]::Exists($journalPath)) {
                    Wait-OtherApps
                    if (Test-Reinstalled) {
                        # 利用者が ZIP を上書きで展開した後です。戻すと新旧が混ざるので、今のファイルをそのまま使います。
                        $message = '更新が途中で止まりましたが、その後にアプリのファイルが入れ直されていたため、今のファイルをそのまま使います。'
                    } else {
                        Restore-Files
                        $message = '更新が途中で止まったため、元のバージョンに戻しました。'
                    }
                    Remove-Journal
                    Save-Failure (New-Object System.Exception $message)
                } else {
                    Remove-Item -LiteralPath $restoreCommandPath -Force -ErrorAction SilentlyContinue
                }
                $restored = $true
            } catch {
                Save-Failure $_.Exception
            } finally {
                Exit-WorkRoot
                if ($restored) {
                    Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
                    Start-App
                } else { Show-RestoreHelp }
            }
            """);
        return sb.ToString();
    }

    // どのフォルダーに置いても同じ内容です。1 行にして、実行中にこのファイルが消えても続きを読みに行かないようにします。
    private const string RestoreCommandText =
        @"@""%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"" -NoProfile -ExecutionPolicy Bypass -File ""%~dp0" +
        WorkDirectoryName + @"\" + RestoreScriptName + @""" & exit" + "\r\n";

    private static void AppendUpdateVariables(StringBuilder sb, int parentPid, string appDir, string? reopenImagePath,
        string scriptPath, string failurePath, int waitSeconds)
    {
        string normalizedAppDir = TrimTrailingSlashUnlessRoot(appDir);
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$parentPid = {parentPid}");
        sb.AppendLine($"$parentWaitSeconds = {ParentWaitSeconds}");
        sb.AppendLine($"$waitSeconds = {waitSeconds}");
        AppendScriptVariable(sb, "appDir", normalizedAppDir);
        AppendScriptVariable(sb, "appExePath", Path.Combine(normalizedAppDir, ExecutableName));
        AppendScriptVariable(sb, "reopenImagePath", reopenImagePath);
        AppendScriptVariable(sb, "scriptPath", scriptPath);
        AppendScriptVariable(sb, "failurePath", failurePath);
    }

    private static void AppendMessageVariables(StringBuilder sb, bool showMessages)
    {
        sb.AppendLine($"$showMessages = ${(showMessages ? "true" : "false")}");
        AppendScriptVariable(sb, "appName", AppInfo.DisplayName);
        AppendScriptVariable(sb, "restoreCommandName", RestoreCommandName);
    }

    /// <summary>
    /// スクリプトへ渡す文字列は、必ずこの形で書きます。Base64 にするので、どの文字を含む名前でもスクリプトの文にはならず、
    /// 元と同じ値になります。
    /// </summary>
    internal static void AppendScriptVariable(StringBuilder sb, string name, string? value) =>
        sb.AppendLine(value is null
            ? $"${name} = $null"
            : $"${name} = [System.Text.Encoding]::Unicode.GetString([System.Convert]::FromBase64String('{Convert.ToBase64String(Encoding.Unicode.GetBytes(value))}'))");

    /// <summary>
    /// 更新のスクリプトの共通部分。パスの角かっこをワイルドカードとして扱わないよう、-LiteralPath と .NET の機能を使います。
    /// </summary>
    private const string CommonScriptFunctions = """

        function Wait-ParentExit {
            $deadline = (Get-Date).AddSeconds($parentWaitSeconds)
            while (@(Get-Process -Id $parentPid -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -eq 'ImageViewer' }).Count -gt 0) {
                if ((Get-Date) -ge $deadline) { throw '画像の保存などが終わらず、アプリが終了しませんでした。少し待ってから、もう一度更新してください。' }
                Start-Sleep -Milliseconds 200
            }
        }

        function Save-Failure($exception) {
            while ($exception.InnerException) { $exception = $exception.InnerException }
            try { [System.IO.File]::WriteAllText($failurePath, $exception.Message) } catch { }
        }

        # 更新できなかったときも、元のアプリを開き直します。
        function Start-App {
            if (-not [System.IO.File]::Exists($appExePath)) { return }
            $info = New-Object System.Diagnostics.ProcessStartInfo
            $info.FileName = $appExePath
            $info.WorkingDirectory = $appDir
            $info.UseShellExecute = $true
            if ($reopenImagePath -and ($reopenImagePath -eq '--resident' -or (Test-Path -LiteralPath $reopenImagePath))) {
                # 空白を含むパスも 1 つの引数として渡します。末尾の \ は、閉じる引用符と組にならないよう重ねます。
                $argument = $reopenImagePath
                if ($argument.EndsWith('\')) { $argument += '\' }
                $info.Arguments = '"' + $argument + '"'
            }
            try { [void][System.Diagnostics.Process]::Start($info) } catch { }
        }

        """;

    /// <summary>ポータブル版の更新と復元の共通部分。$workRoot、$appDir、$appExePath を使います。</summary>
    private const string PortableScriptFunctions = """
        $newRoot = [System.IO.Path]::Combine($workRoot, 'new')
        $oldRoot = [System.IO.Path]::Combine($workRoot, 'old')
        $journalPath = [System.IO.Path]::Combine($workRoot, 'journal.txt')
        $restoreCommandPath = [System.IO.Path]::Combine($appDir, $restoreCommandName)
        $script:workLock = $null

        function Enter-WorkRoot {
            $script:workLock = New-Object System.IO.FileStream([System.IO.Path]::Combine($workRoot, 'lock'), 'OpenOrCreate', 'ReadWrite', 'None')
        }

        function Exit-WorkRoot {
            if ($script:workLock) { $script:workLock.Dispose() }
            $script:workLock = $null
        }

        function Wait-OtherApps {
            $deadline = (Get-Date).AddSeconds($waitSeconds)
            while (@(Get-Process -Name 'ImageViewer' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $appExePath }).Count -gt 0) {
                if ((Get-Date) -ge $deadline) { throw 'アプリのほかのウィンドウが開いたままでした。すべて閉じてから、もう一度更新してください。' }
                Start-Sleep -Milliseconds 200
            }
        }

        function Move-File([string]$from, [string]$to) {
            for ($attempt = 1; ; $attempt++) {
                try {
                    [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($to))
                    [System.IO.File]::Move($from, $to)
                    return
                } catch {
                    if ($attempt -ge 10) { throw }
                    Start-Sleep -Milliseconds 300
                }
            }
        }

        function Write-Flushed([string]$path, [string]$text, [bool]$bom) {
            $encoding = New-Object System.Text.UTF8Encoding $bom
            $stream = New-Object System.IO.FileStream($path, 'Create', 'Write', 'None')
            try {
                $bytes = [byte[]]($encoding.GetPreamble() + $encoding.GetBytes($text))
                $stream.Write($bytes, 0, $bytes.Length)
                $stream.Flush($true)
            } finally { $stream.Dispose() }
        }

        # 記録と、元に戻すためのファイルを消します。記録が消えた時点で、入れ替えまたは復元が終わったことになります。
        function Remove-Journal {
            for ($attempt = 1; ; $attempt++) {
                try { [System.IO.File]::Delete($journalPath); break }
                catch {
                    if ($attempt -ge 10) { throw }
                    Start-Sleep -Milliseconds 300
                }
            }
            Remove-Item -LiteralPath $restoreCommandPath -Force -ErrorAction SilentlyContinue
        }

        # ファイルの大きさと更新日時です。同じドライブの中で移動しても変わりません。ファイルがなければ空にします。
        function Get-Stamp([string]$path) {
            $file = New-Object System.IO.FileInfo $path
            if ($file.Exists) { "$($file.Length),$($file.LastWriteTimeUtc.Ticks)" } else { '' }
        }

        # FAT と ZIP の日時は 2 秒刻みなので、2 秒までの差は同じとみなします。
        function Test-SameStamp([string]$left, [string]$right) {
            if (-not $left.Contains(',') -or -not $right.Contains(',')) { return $false }
            $a = $left.Split(','); $b = $right.Split(',')
            return $a[0] -eq $b[0] -and [Math]::Abs([long]$a[1] - [long]$b[1]) -le 20000000
        }

        # 入れ替えが止まった後に、利用者がアプリのファイルをすべて入れ直したかどうか。
        # 入れ替えのままではありえないファイルがあり、入れ替え前のまま残ったファイルが 1 つもないときだけ、入れ直したとみなします。
        function Test-Reinstalled {
            $changed = $false
            foreach ($entry in [System.IO.File]::ReadAllLines($journalPath)) {
                $kind, $newStamp, $oldStamp, $relative = $entry.Split('|')
                $current = Get-Stamp ([System.IO.Path]::Combine($appDir, $relative))
                if (-not $current) { return $false }
                # 新しいファイルが作業用フォルダーに残っていれば、まだ入れ替えていません。
                $waiting = [System.IO.File]::Exists([System.IO.Path]::Combine($newRoot, $relative))
                if ($waiting -and (Test-SameStamp $current $oldStamp)) {
                    if (-not (Test-SameStamp $newStamp $oldStamp)) { return $false }
                } elseif ($waiting -or -not (Test-SameStamp $current $newStamp)) { $changed = $true }
            }
            return $changed
        }

        # 入れ替えたファイルをすべて元に戻します。1 つでも戻せなければ、残りを戻してから例外にします。
        function Restore-Files {
            $firstError = $null
            foreach ($entry in [System.IO.File]::ReadAllLines($journalPath)) {
                $oldStamp, $relative = $entry.Split('|')[2, 3]
                $target = [System.IO.Path]::Combine($appDir, $relative)
                $new = [System.IO.Path]::Combine($newRoot, $relative)
                $old = [System.IO.Path]::Combine($oldRoot, $relative)
                try {
                    $saved = [System.IO.File]::Exists($old)
                    if (($entry[0] -eq 'A' -or $saved) -and [System.IO.File]::Exists($target)) {
                        if ([System.IO.File]::Exists($new)) { [System.IO.File]::Delete($new) }
                        Move-File $target $new
                    }
                    if ($saved) { Move-File $old $target }
                    elseif ($entry[0] -eq 'E' -and -not [System.IO.File]::Exists($target)) { throw "元のファイルが見つかりません: $relative" }
                    # 展開を途中でやめたときなど、退避していないファイルが変わっていれば、元のバージョンにそろいません。
                    elseif ($entry[0] -eq 'E' -and -not (Test-SameStamp (Get-Stamp $target) $oldStamp)) { throw "元のファイルが変わっています: $relative" }
                } catch {
                    if (-not $firstError) { $firstError = $_.Exception }
                }
            }
            if ($firstError) { throw $firstError }
        }

        function Show-RestoreHelp {
            $text = "更新を元に戻せませんでした。アプリのフォルダーに書き込めることを確かめ、ほかのウィンドウを閉じてから、フォルダーの中の「$restoreCommandName」をダブルクリックしてください。`n`n" +
                "それでも直らないときは、リリースページから ZIP をダウンロードし、新しいフォルダーに展開して使ってください。設定はそのまま引き継がれます。`n`n$appDir"
            if (-not $showMessages) { return }
            Add-Type -AssemblyName System.Windows.Forms
            [void][System.Windows.Forms.MessageBox]::Show($text, $appName, 'OK', 'Warning')
        }

        """;
}

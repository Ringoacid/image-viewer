using System.IO;
using System.Text;

namespace ImageViewer.Helpers.Associations;

/// <summary>インストーラーから明示的に指定された関連付け変更の引数を表します。</summary>
public sealed record AssociationRequest(IReadOnlyList<string> Extensions, string ReportPath, bool AutomateSettings = false);

/// <summary>通常のビューアー起動と分離した、関連付け変更専用の起動処理です。</summary>
public static class AssociationCommandLine
{
    private const string SetDefaultsSwitch = "--set-default-associations";
    private const string ReportSwitch = "--association-report";
    private const string AutomateSettingsSwitch = "--automate-settings";
#if DEBUG
    private const string InspectSettingsSwitch = "--inspect-association-ui";
    private const string PreviewSettingsSwitch = "--preview-association-ui";
#endif
    private static readonly UTF8Encoding ReportEncoding = new(encoderShouldEmitUTF8Identifier: true);

    /// <summary>専用引数がある場合だけ同期実行します。通常起動の場合は false を返します。</summary>
    public static bool TryRun(string[] args, out int exitCode)
    {
        ArgumentNullException.ThrowIfNull(args);
        exitCode = 0;
#if DEBUG
        if (args.Any(argument => argument.Equals(PreviewSettingsSwitch, StringComparison.OrdinalIgnoreCase)))
        {
            exitCode = 2;
            if (args.Length != 4 || !args[0].Equals(PreviewSettingsSwitch, StringComparison.OrdinalIgnoreCase)
                || !DirectoryImageCatalog.Extensions.Contains(args[1], StringComparer.OrdinalIgnoreCase)
                || !args[2].Equals(ReportSwitch, StringComparison.OrdinalIgnoreCase)
                || !TryNormalizeReportPath(args[3], out string previewPath)) return true;
            try
            {
                File.WriteAllText(previewPath, "Opening one file-type chooser for read-only diagnostics.", ReportEncoding);
                WindowsSettingsAssociationAutomation.Preview(args[1], previewPath);
                exitCode = 0;
            }
            catch (Exception exception)
            {
                exitCode = 3;
                try { File.AppendAllText(previewPath, Environment.NewLine + "Settings preview failed: " + exception.Message, ReportEncoding); }
                catch (Exception reportException) when (IsReportFailure(reportException)) { }
            }
            return true;
        }
        if (args.Any(argument => argument.Equals(InspectSettingsSwitch, StringComparison.OrdinalIgnoreCase)))
        {
            exitCode = 2;
            if (args.Length != 2 || !args[0].Equals(InspectSettingsSwitch, StringComparison.OrdinalIgnoreCase)
                || !TryNormalizeReportPath(args[1], out string diagnosticPath)) return true;
            try
            {
                WindowsSettingsAssociationAutomation.Inspect(diagnosticPath);
                exitCode = 0;
            }
            catch (Exception exception)
            {
                exitCode = 3;
                try { File.WriteAllText(diagnosticPath, "Settings diagnostics failed: " + exception.Message, ReportEncoding); }
                catch (Exception reportException) when (IsReportFailure(reportException)) { }
            }
            return true;
        }
#endif
        if (!args.Any(IsAssociationSwitch)) return false;
        exitCode = 2;
        if (!TryParse(args, out AssociationRequest? request, out string error))
        {
            TryWriteArgumentError(args, error);
            return true;
        }

        try
        {
            // 結果の保存先が使えない場合は、関連付けを一つも変更しません。
            File.WriteAllText(request!.ReportPath, "関連付け変更の結果を確認しています。" + Environment.NewLine, ReportEncoding);
        }
        catch (Exception exception) when (IsReportFailure(exception))
        {
            exitCode = 3;
            return true;
        }

        IReadOnlyList<AssociationResult> results;
        try
        {
            results = DefaultImageAssociations.Apply(request.Extensions, request.AutomateSettings);
        }
        catch (Exception exception)
        {
            results = request.Extensions.Select(extension => new AssociationResult(extension, false,
                $"関連付け変更を完了できませんでした: {exception.Message} Windows の「既定のアプリ」で確認してください。")).ToArray();
        }
        exitCode = results.All(result => result.Success) ? 0 : 1;
        try
        {
            File.WriteAllText(request.ReportPath, FormatReport(results), ReportEncoding);
        }
        catch (Exception exception) when (IsReportFailure(exception))
        {
            exitCode = 3;
        }
        return true;
    }

    /// <summary>引数の形式を検証します。このメソッドはファイルもレジストリも変更しません。</summary>
    public static bool TryParse(string[] args, out AssociationRequest? request, out string error)
    {
        ArgumentNullException.ThrowIfNull(args);
        request = null;
        error = string.Empty;
        string? extensionsArgument = null;
        string? reportArgument = null;
        bool automateSettings = false;
        for (int index = 0; index < args.Length; index++)
        {
            string argument = args[index];
            if (argument.Equals(AutomateSettingsSwitch, StringComparison.OrdinalIgnoreCase))
            {
                if (automateSettings) return Invalid("Windows 設定の操作が重複指定されています。", out error);
                automateSettings = true;
                continue;
            }
            if (!IsAssociationSwitch(argument) || index + 1 >= args.Length || IsAssociationSwitch(args[index + 1]))
                return Invalid("関連付け変更の引数が正しくありません。", out error);
            string value = args[++index];
            if (argument.Equals(SetDefaultsSwitch, StringComparison.OrdinalIgnoreCase))
            {
                if (extensionsArgument is not null) return Invalid("関連付けする拡張子が重複指定されています。", out error);
                extensionsArgument = value;
            }
            else
            {
                if (reportArgument is not null) return Invalid("結果ファイルが重複指定されています。", out error);
                reportArgument = value;
            }
        }

        if (string.IsNullOrWhiteSpace(extensionsArgument) || extensionsArgument.Length > 1024 || reportArgument is null)
            return Invalid("関連付けする拡張子と結果ファイルを指定してください。", out error);
        string[] extensions = extensionsArgument.Split(',').Select(extension => extension.Trim().ToLowerInvariant()).ToArray();
        if (extensions.Any(extension => !DirectoryImageCatalog.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase)))
            return Invalid("関連付けする拡張子に、空の値または対応していない形式が含まれています。", out error);
        if (extensions.Distinct(StringComparer.OrdinalIgnoreCase).Count() != extensions.Length)
            return Invalid("関連付けする拡張子が重複しています。", out error);
        if (!TryNormalizeReportPath(reportArgument, out string reportPath))
            return Invalid("結果ファイルには現在のユーザーの一時フォルダー内の絶対パスを指定してください。", out error);

        request = new AssociationRequest(Array.AsReadOnly(extensions), reportPath, automateSettings);
        return true;
    }

    /// <summary>選択された各形式の成功・失敗をインストーラー向けのテキストにします。</summary>
    public static string FormatReport(IReadOnlyList<AssociationResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        var report = new StringBuilder("画像の関連付け変更結果").AppendLine().AppendLine();
        foreach (AssociationResult result in results)
        {
            report.Append(result.Extension).Append(": ").Append(result.Success ? "成功 — " : "失敗 — ")
                .AppendLine(result.Message);
        }
        report.AppendLine().Append("成功: ").Append(results.Count(result => result.Success))
            .Append(" / 失敗: ").Append(results.Count(result => !result.Success)).AppendLine();
        return report.ToString();
    }

    private static bool IsAssociationSwitch(string argument) => argument.Equals(SetDefaultsSwitch, StringComparison.OrdinalIgnoreCase)
        || argument.Equals(ReportSwitch, StringComparison.OrdinalIgnoreCase)
        || argument.Equals(AutomateSettingsSwitch, StringComparison.OrdinalIgnoreCase);

    private static bool Invalid(string message, out string error)
    {
        error = message;
        return false;
    }

    private static bool TryNormalizeReportPath(string argument, out string path)
    {
        path = string.Empty;
        try
        {
            if (!Path.IsPathFullyQualified(argument)) return false;
            string fullPath = Path.GetFullPath(argument);
            string temporaryDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(temporaryDirectory, StringComparison.OrdinalIgnoreCase)
                || !fullPath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) return false;
            path = fullPath;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    private static void TryWriteArgumentError(string[] args, string error)
    {
        for (int index = 0; index + 1 < args.Length; index++)
        {
            if (!args[index].Equals(ReportSwitch, StringComparison.OrdinalIgnoreCase)
                || !TryNormalizeReportPath(args[index + 1], out string path)) continue;
            try
            {
                File.WriteAllText(path, "関連付けは変更していません。" + Environment.NewLine + error + Environment.NewLine, ReportEncoding);
            }
            catch (Exception exception) when (IsReportFailure(exception)) { }
            return;
        }
    }

    private static bool IsReportFailure(Exception exception) => exception is IOException or UnauthorizedAccessException
        or System.Security.SecurityException or ArgumentException or NotSupportedException;
}

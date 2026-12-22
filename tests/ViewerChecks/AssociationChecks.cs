using System.Globalization;
using System.IO;
using ImageViewer.Helpers.Associations;

namespace ViewerChecks;

internal static class AssociationChecks
{
    internal static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("UserChoice hash matches native reference vectors", CheckHash);
        yield return ("association arguments preserve exact opt-in selection", CheckSelection);
        yield return ("association arguments reject unsupported and duplicate formats", CheckFormats);
        yield return ("association arguments reject incomplete and duplicate switches", CheckSwitches);
        yield return ("association reports must stay within user temp", CheckReportPaths);
        yield return ("normal viewer startup never runs association changes", CheckNormalStartup);
        yield return ("invalid association command reports without changing defaults", CheckInvalidCommand);
        yield return ("association report retains each partial result", CheckReport);
    }

    private static string ReportPath => Path.Combine(Path.GetTempPath(), "ImageViewer-argument-check.txt");
    private static string[] Command(string selection, string? report = null) =>
        ["--set-default-associations", selection, "--association-report", report ?? ReportPath];

    private static void CheckHash()
    {
        // Independent vectors from the native WindowsUserChoice implementation.
        const string sid = "S-1-5-21-1000-2000-3000-1001";
        (string Extension, string Time, string Expected)[] vectors =
        [
            (".jpg", "2026-10-01T03:00:00Z", "5TKs6wpd+lA="),
            (".png", "2026-10-01T03:00:59.999Z", "sMu4DO+0wIM="),
            (".jpeg", "2024-02-29T23:59:59.001Z", "X2A3eNXHgX8="),
            (".webp", "2026-10-01T03:01:00Z", "hdFGAqm6dQM="),
            (".JPG", "2026-10-01T03:00:00Z", "5TKs6wpd+lA=")
        ];
        foreach (var vector in vectors)
        {
            DateTime timestamp = DateTime.Parse(vector.Time, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
            Require(UserChoiceHash.Generate(vector.Extension, sid, DefaultImageAssociations.ProgId, timestamp) == vector.Expected,
                $"Native hash mismatch for {vector.Extension} at {vector.Time}.");
        }
    }

    private static void CheckSelection()
    {
        Require(AssociationCommandLine.TryParse([.. Command(" .JPG , .png "), "--automate-settings"], out var request, out _), "Valid selection failed.");
        Require(request!.Extensions.SequenceEqual([".jpg", ".png"]) && request.AutomateSettings, "Selection or opt-in flag was changed.");
        Require(AssociationCommandLine.TryParse(Command(".hdr"), out request, out _) && !request!.AutomateSettings,
            "Settings automation must require its explicit flag.");
    }

    private static void CheckFormats()
    {
        foreach (string selection in new[] { "", ".exe", ".jpg,.exe", ".jpg,.JPG", ".png,", "jpg" })
            Require(!AssociationCommandLine.TryParse(Command(selection), out _, out _), $"Unexpectedly accepted {selection}.");
        Require(DefaultImageAssociations.Apply([".exe"]).Single() is { Success: false }, "Unsupported extension must be rejected before changes.");
        Require(DefaultImageAssociations.Apply([]).Count == 0, "An empty selection must do nothing.");
    }

    private static void CheckSwitches()
    {
        string[][] invalid =
        [
            ["--set-default-associations", ".jpg"],
            ["--association-report", ReportPath],
            [.. Command(".jpg"), "--unknown"],
            [.. Command(".jpg"), "--automate-settings", "--automate-settings"],
            [.. Command(".jpg"), "--set-default-associations", ".png"],
            ["--set-default-associations", "--association-report", ReportPath]
        ];
        foreach (string[] arguments in invalid)
            Require(!AssociationCommandLine.TryParse(arguments, out _, out _), "Invalid switches must fail before changes.");
    }

    private static void CheckReportPaths()
    {
        foreach (string path in new[] { "relative.txt", Path.Combine(Path.GetTempPath(), "..", "outside.txt"),
                     Path.Combine(Path.GetTempPath(), "result.json"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "report.txt") })
            Require(!AssociationCommandLine.TryParse(Command(".png", path), out _, out _), $"Unsafe report path accepted: {path}.");
    }

    private static void CheckNormalStartup()
    {
        Require(!AssociationCommandLine.TryRun([], out _), "Empty viewer startup was intercepted.");
        Require(!AssociationCommandLine.TryRun(["C:\\images\\sample.png"], out _), "Image open was intercepted.");
    }

    private static void CheckInvalidCommand()
    {
        string path = Path.Combine(Path.GetTempPath(), "ImageViewer-invalid-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            Require(AssociationCommandLine.TryRun(Command(".exe", path), out int exitCode) && exitCode == 2, "Invalid command must exit with code2.");
            Require(File.ReadAllText(path).Contains("関連付けは変更していません。", StringComparison.Ordinal), "Rejection must be reported.");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    private static void CheckReport()
    {
        string report = AssociationCommandLine.FormatReport([
            new(".jpg", true, "verified"), new(".png", false, "not reflected")]);
        Require(report.Contains(".jpg: 成功", StringComparison.Ordinal) && report.Contains(".png: 失敗", StringComparison.Ordinal)
            && report.Contains("成功: 1 / 失敗: 1", StringComparison.Ordinal), "Partial results were lost.");
        Require(!report.Contains(".webp", StringComparison.Ordinal), "Unselected format appeared in report.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace ImageViewer.Helpers.Associations;

/// <summary>ユーザーが選んだ拡張子の変更結果を表します。</summary>
public sealed record AssociationResult(string Extension, bool Success, string Message);

/// <summary>インストーラーで明示的に選んだ画像の既定のアプリを変更します。</summary>
public static class DefaultImageAssociations
{
    public const string ProgId = "ImageViewer.Image";
    private const string FileExtsPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\";
    private const int MaxTimestampAttempts = 3;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int NoAssociationHResult = unchecked((int)0x80070483);
    private const int KeyReadWrite = 0x2001f;

    /// <summary>対応形式とインストール先を確認してから、選択された拡張子だけを変更します。</summary>
    public static IReadOnlyList<AssociationResult> Apply(IReadOnlyList<string> extensions, bool automateSettings = false)
    {
        ArgumentNullException.ThrowIfNull(extensions);
        var selected = extensions.ToArray();
        if (selected.Length == 0) return Array.Empty<AssociationResult>();
        if (selected.Any(extension => !DirectoryImageCatalog.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            || selected.Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Length)
        {
            return FailedResults(selected, "対応していない拡張子、または重複した拡張子です。変更していません。");
        }

        string sid;
        try
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
                return FailedResults(selected, "この Windows の関連付け形式には対応していません。Windows の「既定のアプリ」で設定してください。");
            ValidateInstallation(selected);
            using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            sid = identity.User?.Value ?? throw new InvalidOperationException("現在のユーザーを確認できませんでした。");
        }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            return FailedResults(selected, $"変更していません: {exception.Message}");
        }
        var results = selected.Select(extension => SetDefault(extension.ToLowerInvariant(), sid)).ToArray();
        if (!automateSettings || results.All(result => result.Success)) return results;
        var fallback = WindowsSettingsAssociationAutomation.Apply(results.Where(result => !result.Success).Select(result => result.Extension).ToArray())
            .ToDictionary(result => result.Extension, StringComparer.OrdinalIgnoreCase);
        return results.Select(result =>
        {
            if (!fallback.TryGetValue(result.Extension, out AssociationResult? replacement)) return result;
            if (replacement.Success) return replacement;
            return new AssociationResult(result.Extension, false,
                $"最初の変更処理: {result.Message} Windows 設定での変更: {replacement.Message}");
        }).ToArray();
    }

    private static AssociationResult[] FailedResults(IEnumerable<string> extensions, string message) =>
        extensions.Select(extension => new AssociationResult(extension, false, message)).ToArray();

    private static void ValidateInstallation(IEnumerable<string> extensions)
    {
        string processPath = Environment.ProcessPath ?? throw new InvalidOperationException("実行ファイルを確認できませんでした。");
        string expectedCommand = $"\"{Path.GetFullPath(processPath)}\" \"%1\"";
        using var command = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + ProgId + @"\shell\open\command");
        if (command is null || command.GetValueKind(string.Empty) != RegistryValueKind.String
            || !string.Equals(command.GetValue(string.Empty, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
                expectedCommand, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"このインストール先の{AppInfo.DisplayName}が登録されていません。インストーラーを再実行してください。");
        }

        using var registered = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications");
        if (registered?.GetValue(AppInfo.RegisteredName) as string != @"Software\ImageViewer\Capabilities")
            throw new InvalidOperationException($"{AppInfo.DisplayName}の既定のアプリ登録を確認できませんでした。");
        using var capabilities = Registry.CurrentUser.OpenSubKey(@"Software\ImageViewer\Capabilities\FileAssociations");
        foreach (string extension in extensions)
        {
            if (!string.Equals(capabilities?.GetValue(extension) as string, ProgId, StringComparison.Ordinal))
                throw new InvalidOperationException($"{extension} の対応形式登録を確認できませんでした。");
        }
    }

    /// <summary>
    /// インストーラーが Capabilities に登録した表示名を返します。Windows の既定のアプリの画面には、この名前が出ます。
    /// インストール時の言語によって日本語か英語になるため、登録を読み、読めないときは日本語の名前を使います。
    /// </summary>
    internal static string RegisteredDisplayName()
    {
        using var capabilities = Registry.CurrentUser.OpenSubKey(@"Software\ImageViewer\Capabilities");
        return capabilities?.GetValue("ApplicationName") is string { Length: > 0 } name ? name : AppInfo.DisplayName;
    }

    private static AssociationResult SetDefault(string extension, string sid)
    {
        var change = new PendingChange(extension);
        try
        {
            change.PreviousEffectiveProgId = QueryEffectiveDefault(extension);
            if (string.Equals(change.PreviousEffectiveProgId, ProgId, StringComparison.OrdinalIgnoreCase))
                return new AssociationResult(extension, true, $"既に{AppInfo.DisplayName}が既定のアプリです。");

            EnsureLegacyChoiceFormat(extension, sid);
            change.Previous = ReadChoice(extension);
            ValidatePreviousHash(change.Previous, extension, sid);
            EnsureUnchanged(extension, sid, change.Previous);
            if (change.Previous is not null)
            {
                DeleteChoice(extension);
                change.HasChanges = true;
            }

            WriteChoiceWithCurrentHash(change, sid, ProgId);
            NotifyShell();
            if (!VerifyEffectiveDefault(extension, ProgId))
                throw new InvalidOperationException($"Windows が{AppInfo.DisplayName}を既定のアプリとして受け付けませんでした。");
            return new AssociationResult(extension, true, $"{AppInfo.DisplayName}に変更しました。");
        }
        catch (Exception exception)
        {
            string message = $"変更できませんでした: {exception.Message}";
            if (change.HasChanges)
            {
                try
                {
                    RollBack(change, sid);
                    message += " 以前の設定に戻しました。Windows の「既定のアプリ」で設定してください。";
                }
                catch (Exception rollbackException)
                {
                    message += $" 以前の設定を復元できませんでした: {rollbackException.Message} Windows の「既定のアプリ」で確認してください。";
                }
            }
            else
            {
                message += " 以前の設定は変更していません。";
            }
            return new AssociationResult(extension, false, message);
        }
    }

    private static void EnsureLegacyChoiceFormat(string extension, string sid)
    {
        using var appDefaults = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\SystemProtectedUserData\" + sid + @"\AnyoneRead\AppDefaults");
        object? version = appDefaults?.GetValue("HashVersion", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (version is not null && version is not (int and 0) && version is not (long and 0))
            throw UnsupportedChoiceFormat();
        using var latest = Registry.CurrentUser.OpenSubKey(FileExtsPath + extension + @"\UserChoiceLatest");
        if (latest is null) return;
        // UserChoiceLatest は従来の Hash と異なるため、キーが存在するだけでも変更を拒否します。
        throw UnsupportedChoiceFormat();
    }

    private static InvalidOperationException UnsupportedChoiceFormat() => new(
        "この Windows の新しい関連付け保護形式には対応していません。Windows の「既定のアプリ」で設定してください。");

    private static ChoiceSnapshot? ReadChoice(string extension)
    {
        using var key = Registry.CurrentUser.OpenSubKey(FileExtsPath + extension + @"\UserChoice");
        if (key is null) return null;
        if (key.SubKeyCount != 0)
            throw new InvalidOperationException("既存の関連付けに認識できないサブキーがあるため、変更していません。");
        string[] names = key.GetValueNames();
        if (names.Length != 2 || !names.Contains("ProgId", StringComparer.OrdinalIgnoreCase)
            || !names.Contains("Hash", StringComparer.OrdinalIgnoreCase)
            || key.GetValueKind("ProgId") != RegistryValueKind.String || key.GetValueKind("Hash") != RegistryValueKind.String)
        {
            throw new InvalidOperationException("既存の関連付けが認識できない形式のため、変更していません。");
        }
        string? progId = key.GetValue("ProgId", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        string? hash = key.GetValue("Hash", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        if (string.IsNullOrWhiteSpace(progId) || string.IsNullOrWhiteSpace(hash))
            throw new InvalidOperationException("既存の関連付けが不完全なため、変更していません。");
        return new ChoiceSnapshot(progId, hash, GetLastWriteUtc(key));
    }

    private static void ValidatePreviousHash(ChoiceSnapshot? previous, string extension, string sid)
    {
        if (previous is not null && !string.Equals(previous.Hash,
            UserChoiceHash.Generate(extension, sid, previous.ProgId, previous.LastWriteUtc), StringComparison.Ordinal))
        {
            throw new InvalidOperationException("既存の関連付けハッシュを確認できないため、変更していません。Windows の「既定のアプリ」で設定してください。");
        }
    }

    private static void EnsureUnchanged(string extension, string sid, ChoiceSnapshot? expected)
    {
        EnsureLegacyChoiceFormat(extension, sid);
        if (ReadChoice(extension) != expected)
            throw new InvalidOperationException("関連付けが別の処理で変更されました。再実行してください。");
    }

    private static void WriteChoiceWithCurrentHash(PendingChange change, string sid, string progId)
    {
        for (int attempt = 0; attempt < MaxTimestampAttempts; attempt++)
        {
            EnsureLegacyChoiceFormat(change.Extension, sid);
            DateTime timestamp = GetStableTimestamp();
            string hash = UserChoiceHash.Generate(change.Extension, sid, progId, timestamp);
            using (RegistryKey key = CreateNewChoice(change.Extension))
            {
                change.HasChanges = true;
                change.OwnsChoice = true;
                change.WrittenProgId = progId;
                change.WrittenHash = hash;
                key.SetValue("ProgId", progId, RegistryValueKind.String);
                key.SetValue("Hash", hash, RegistryValueKind.String);
                if (SameMinute(timestamp, GetLastWriteUtc(key))) return;
            }
            DeleteOwnedChoice(change);
        }
        throw new InvalidOperationException("関連付けの時刻が安定せず、ハッシュを設定できませんでした。再実行してください。");
    }

    private static RegistryKey CreateNewChoice(string extension)
    {
        int result = RegCreateKeyExW(Registry.CurrentUser.Handle, FileExtsPath + extension + @"\UserChoice",
            0, null, 0, KeyReadWrite, IntPtr.Zero, out SafeRegistryHandle nativeKey, out int disposition);
        if (result != 0)
        {
            nativeKey.Dispose();
            throw new Win32Exception(result, $"Windows が関連付けキーの作成を拒否しました ({result})。");
        }
        if (disposition != 1)
        {
            nativeKey.Dispose();
            throw new InvalidOperationException("関連付けキーが別の処理で作成されました。上書きしていません。");
        }
        return RegistryKey.FromHandle(nativeKey);
    }

    private static void DeleteChoice(string extension)
    {
        // この一つのキーだけを削除します。再帰削除や ACL の変更は行いません。
        int result = RegDeleteKeyW(Registry.CurrentUser.Handle, FileExtsPath + extension + @"\UserChoice");
        if (result != 0 && result != ErrorFileNotFound && result != ErrorPathNotFound)
            throw new Win32Exception(result, $"Windows が関連付けキーの変更を拒否しました ({result})。");
    }

    private static void DeleteOwnedChoice(PendingChange change)
    {
        if (!change.OwnsChoice)
        {
            using var unexpected = Registry.CurrentUser.OpenSubKey(FileExtsPath + change.Extension + @"\UserChoice");
            if (unexpected is not null)
                throw new InvalidOperationException("別の処理が作成した関連付けを保護するため、復元を中止しました。");
            return;
        }
        using (var key = Registry.CurrentUser.OpenSubKey(FileExtsPath + change.Extension + @"\UserChoice"))
        {
            if (key is not null)
            {
                if (key.SubKeyCount != 0)
                    throw new InvalidOperationException("関連付けに別の処理の変更があるため、復元を中止しました。");
                foreach (string name in key.GetValueNames())
                {
                    string? expected = name.Equals("ProgId", StringComparison.OrdinalIgnoreCase) ? change.WrittenProgId
                        : name.Equals("Hash", StringComparison.OrdinalIgnoreCase) ? change.WrittenHash : null;
                    if (expected is null || key.GetValueKind(name) != RegistryValueKind.String
                        || !string.Equals(key.GetValue(name) as string, expected, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("関連付けに別の処理の変更があるため、復元を中止しました。");
                    }
                }
            }
        }
        DeleteChoice(change.Extension);
        change.OwnsChoice = false;
    }

    private static void RollBack(PendingChange change, string sid)
    {
        EnsureLegacyChoiceFormat(change.Extension, sid);
        DeleteOwnedChoice(change);
        if (change.Previous is not null)
        {
            // 再作成すると更新時刻が変わるので、古い Hash はそのまま復元しません。
            WriteChoiceWithCurrentHash(change, sid, change.Previous.ProgId);
        }
        NotifyShell();
        if (!VerifyEffectiveDefault(change.Extension, change.PreviousEffectiveProgId))
            throw new InvalidOperationException("Windows が以前の既定のアプリを返していません。");
    }

    private static DateTime GetStableTimestamp()
    {
        DateTime now = DateTime.UtcNow;
        double remainingMilliseconds = 60000 - now.TimeOfDay.TotalMilliseconds % 60000;
        if (remainingMilliseconds < 1500)
        {
            // 分の境界の直前だけ待ち、生成時刻とレジストリ更新時刻のずれを避けます。
            Thread.Sleep((int)Math.Ceiling(remainingMilliseconds) + 25);
            now = DateTime.UtcNow;
        }
        return now;
    }

    private static bool SameMinute(DateTime left, DateTime right) => left.Ticks / TimeSpan.TicksPerMinute == right.Ticks / TimeSpan.TicksPerMinute;

    private static DateTime GetLastWriteUtc(RegistryKey key)
    {
        int result = RegQueryInfoKeyW(key.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out long timestamp);
        if (result != 0) throw new Win32Exception(result, "関連付けキーの更新時刻を確認できませんでした。");
        return DateTime.FromFileTimeUtc(timestamp);
    }

    /// <summary>Windows が現在利用する実効既定の ProgID を、変更せずに取得します。</summary>
    public static string? QueryEffectiveDefault(string extension)
    {
        Type comType = Type.GetTypeFromCLSID(new Guid("591209c7-767b-42b2-9fba-44ee4615f2c7"), throwOnError: true)!;
        object registration = Activator.CreateInstance(comType) ?? throw new InvalidOperationException("Windows の既定のアプリを確認できませんでした。");
        try
        {
            int result = ((IApplicationAssociationRegistration)registration).QueryCurrentDefault(extension, 0, 1, out string? current);
            if (result == NoAssociationHResult) return null;
            if (result < 0) Marshal.ThrowExceptionForHR(result);
            return string.IsNullOrWhiteSpace(current) ? null : current;
        }
        finally
        {
            if (Marshal.IsComObject(registration)) Marshal.FinalReleaseComObject(registration);
        }
    }

    private static bool VerifyEffectiveDefault(string extension, string? expected)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (string.Equals(QueryEffectiveDefault(extension), expected, StringComparison.OrdinalIgnoreCase)) return true;
            if (attempt < 2) Thread.Sleep(150);
        }
        return false;
    }

    private static void NotifyShell() => SHChangeNotify(0x08000000, 0x1000, IntPtr.Zero, IntPtr.Zero);

    private static bool IsExpectedFailure(Exception exception) => exception is Win32Exception or IOException
        or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException
        or COMException or ArgumentException or NotSupportedException or System.Security.Cryptography.CryptographicException;

    private sealed record ChoiceSnapshot(string ProgId, string Hash, DateTime LastWriteUtc);

    private sealed class PendingChange(string extension)
    {
        public string Extension { get; } = extension;
        public ChoiceSnapshot? Previous { get; set; }
        public string? PreviousEffectiveProgId { get; set; }
        public bool HasChanges { get; set; }
        public bool OwnsChoice { get; set; }
        public string? WrittenProgId { get; set; }
        public string? WrittenHash { get; set; }
    }

    [ComImport, Guid("4e530b0a-e611-4c77-a3ac-9031d022281b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationAssociationRegistration
    {
        [PreserveSig]
        int QueryCurrentDefault([MarshalAs(UnmanagedType.LPWStr)] string query, int associationType, int associationLevel,
            [MarshalAs(UnmanagedType.LPWStr)] out string? association);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegDeleteKeyW(SafeRegistryHandle key, string subkey);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegCreateKeyExW(SafeRegistryHandle key, string subkey, int reserved, string? keyClass,
        int options, int access, IntPtr securityAttributes, out SafeRegistryHandle result, out int disposition);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryInfoKeyW(SafeRegistryHandle key, IntPtr keyClass, IntPtr classLength, IntPtr reserved,
        IntPtr subkeyCount, IntPtr maxSubkeyLength, IntPtr maxClassLength, IntPtr valueCount,
        IntPtr maxValueNameLength, IntPtr maxValueLength, IntPtr securityDescriptorLength, out long lastWriteTime);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
}

using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ImageViewer.Models;

namespace ImageViewer.Helpers;

/// <summary>
/// ユーザーごとの画像ビューア設定を保存します。
/// </summary>
public class ViewerSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static string DefaultFilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ImageViewer",
        "settings.json");

    public string FilePath { get; }

    public ViewerSettingsStore(string? filePath = null)
    {
        FilePath = Path.GetFullPath(filePath ?? DefaultFilePath);
    }

    /// <summary>ほかのプロセスが使用中のとき、読めるようになるまで待つ時間。</summary>
    private static readonly TimeSpan ReadRetryTime = TimeSpan.FromMilliseconds(500);

    /// <exception cref="JsonException">設定の内容が壊れている場合。</exception>
    /// <exception cref="IOException">待っても設定を読めなかった場合。設定が壊れているとは限りません。</exception>
    public ViewerSettings Load()
    {
        string json;
        try
        {
            json = ReadAllText();
        }
        catch (FileNotFoundException)
        {
            return new ViewerSettings();
        }
        catch (DirectoryNotFoundException)
        {
            return new ViewerSettings();
        }

        return JsonSerializer.Deserialize<ViewerSettings>(json, JsonOptions)
            ?? throw new JsonException("画像ビューアの設定が空です。");
    }

    /// <summary>ウイルス対策ソフトや同期ソフトが一時的に開いているときは、少し待って読み直します。</summary>
    private string ReadAllText()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                // 置き換えて保存するほかのウィンドウの妨げにならないよう、共有を許して開きます。
                using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            // ERROR_SHARING_VIOLATION と ERROR_LOCK_VIOLATION。
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33 && stopwatch.Elapsed < ReadRetryTime)
            {
                Thread.Sleep(25);
            }
        }
    }

    /// <summary>
    /// 保存済みの設定を読み直し、変えた項目だけを書き換えて保存します。ほかのウィンドウで変えた項目は、そのまま残ります。
    /// 設定を読めないときは、初期設定で上書きしないよう、保存せずに例外を返します。
    /// 内容が壊れているときは、壊れたファイルの写しを残してから、初期設定をもとに保存します。
    /// </summary>
    /// <returns>保存した設定。</returns>
    public ViewerSettings Update(Action<ViewerSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        using var gate = new Mutex(false, MutexName);
        bool entered = false;
        try
        {
            // 待ちきれないときも、設定の変更そのものは保存します。
            try { entered = gate.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { entered = true; }
            ViewerSettings settings;
            try { settings = Load(); }
            catch (JsonException)
            {
                KeepBrokenFile();
                settings = new ViewerSettings();
            }
            change(settings);
            Save(settings);
            return settings;
        }
        finally
        {
            if (entered) gate.ReleaseMutex();
        }
    }

    // 同じ設定ファイルを使うプロセスとウィンドウの間で、読み直しから保存までを 1 つずつ行います。
    private string MutexName => @"Local\ImageViewer.Settings." + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(FilePath.ToUpperInvariant())))[..32];

    private void KeepBrokenFile()
    {
        if (new FileInfo(FilePath).Length == 0) return;
        File.Copy(FilePath, $"{FilePath}.broken-{DateTime.Now:yyyyMMdd-HHmmss-fff}", overwrite: true);
    }

    public void Save(ViewerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var json = JsonSerializer.Serialize(settings, JsonOptions);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);

        // 同じディレクトリで書き込みを完了してから置換し、中途半端な設定を残しません。
        var temporaryPath = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(
                temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
                {
                    writer.Write(json);
                }

                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, FilePath, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException)
            {
                // クリーンアップの失敗で元の保存エラーを隠さないようにします。
            }
            catch (UnauthorizedAccessException)
            {
                // クリーンアップの失敗で元の保存エラーを隠さないようにします。
            }
        }
    }
}

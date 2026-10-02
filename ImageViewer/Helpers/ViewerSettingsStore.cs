using System.IO;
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

    public ViewerSettings Load()
    {
        string json;
        try
        {
            json = File.ReadAllText(FilePath);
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

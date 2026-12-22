using System.Diagnostics;

namespace DemoRecorder;

/// <summary>コマの一覧（ffmpeg の concat 形式）を、30 fps の MP4 にまとめます。WebP への変換は docs/media/convert-to-webp.ps1 が行います。</summary>
internal static class Encoder
{
    public static async Task ToMp4Async(string ffmpeg, string frameList, string output)
    {
        var info = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
            "-f", "concat", "-safe", "0", "-i", frameList,
            "-vf", "fps=30,format=yuv420p",
            "-c:v", "libx264", "-crf", "14", "-preset", "medium", "-an",
            output,
        }) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg を起動できません。");
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"ffmpeg が失敗しました（終了コード {process.ExitCode}）: {await error}");
    }
}

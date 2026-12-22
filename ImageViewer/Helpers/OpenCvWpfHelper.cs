using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;

namespace ImageViewer.Helpers;

/// <summary>
/// OpenCVのMatとWPFのBitmapSource間の相互変換をサポートするヘルパークラス。
/// </summary>
public static class OpenCvWpfHelper
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(
        [MarshalAs(UnmanagedType.LPWStr)] string lpszLongPath,
        [MarshalAs(UnmanagedType.LPWStr)] StringBuilder lpszShortPath,
        uint cchBuffer);

    /// <summary>
    /// 指定されたロングパスからショートパス（8.3形式）を取得します。
    /// </summary>
    /// <param name="longPath">変換元のロングパス</param>
    /// <returns>ショートパス。失敗した場合は元のパス</returns>
    public static string GetShortPath(string longPath)
    {
        if (string.IsNullOrEmpty(longPath))
            return longPath;

        var builder = new StringBuilder(260);
        uint result = GetShortPathName(longPath, builder, (uint)builder.Capacity);
        if (result > builder.Capacity)
        {
            builder.EnsureCapacity((int)result);
            result = GetShortPathName(longPath, builder, result);
        }

        return result > 0 ? builder.ToString() : longPath;
    }

    /// <summary>
    /// ファイルパスから画像ファイルをMatとしてロードします。
    /// ショートパスを使用して読み込みを試み、失敗した場合はバイト配列として読み込んでデコードします。
    /// </summary>
    /// <param name="filePath">画像ファイルのパス</param>
    /// <returns>読み込まれたMatオブジェクト</returns>
    public static Mat LoadImage(string filePath)
    {
        if (string.IsNullOrEmpty(filePath))
            throw new ArgumentNullException(nameof(filePath));

        ImreadModes mode = GetReadMode(ReadSignature(filePath));
        string shortPath = GetShortPath(filePath);
        Mat? mat = null;
        try { mat = Cv2.ImRead(shortPath, mode); }
        catch (ArgumentException)
        {
            // Windows の文字コード（日本語環境では CP932）にない文字を含むパスは、OpenCV に渡せません。
            // 8.3 形式の名前がないドライブでは、ショートパスにもその文字が残ります。
        }
        if (mat == null || mat.Empty())
        {
            mat?.Dispose();
            byte[] bytes = File.ReadAllBytes(filePath);
            mat = Cv2.ImDecode(bytes, mode);
        }
        return mat;
    }

    /// <summary>先読み中も元ファイルの変更・削除を妨げないよう、圧縮データを読んでからデコードします。</summary>
    internal static Mat LoadSharedImage(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        byte[] encoded = new byte[checked((int)stream.Length)];
        stream.ReadExactly(encoded);
        stream.Dispose();
        return Cv2.ImDecode(encoded, GetReadMode(encoded));
    }

    /// <summary>
    /// OpenCVはUnchangedで読むとEXIFの回転情報を無視し、それ以外のモードではアルファチャンネルを読み込みません。
    /// そのため、アルファチャンネルを持たないJPEGだけを、回転を適用するモードで読みます。
    /// </summary>
    /// <param name="data">画像データの先頭。拡張子が実際の形式と違うことがあるため、中身で判断します。</param>
    internal static ImreadModes GetReadMode(ReadOnlySpan<byte> data) =>
        data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF
            ? ImreadModes.AnyColor | ImreadModes.AnyDepth : ImreadModes.Unchanged;

    private static byte[] ReadSignature(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] signature = new byte[3];
        return signature[..stream.ReadAtLeast(signature, signature.Length, throwOnEndOfStream: false)];
    }

    /// <summary>
    /// OpenCVのMatからWPFのBitmapSourceを生成します。
    /// 浮動小数点や16bitなどのピクセル深度、および1/3/4チャンネル以外のチャンネル数の画像も、
    /// WPFで表示可能な8bit（Gray8, Bgr24, Bgra32）に自動で正規化・変換してコピーします。
    /// </summary>
    /// <param name="mat">変換元のMatオブジェクト</param>
    /// <returns>生成されたBitmapSource</returns>
    public static BitmapSource ToBitmapSource(Mat mat)
    {
        if (mat == null)
            throw new ArgumentNullException(nameof(mat));
        if (mat.IsDisposed)
            throw new ObjectDisposedException(nameof(mat));

        // 8-bit の通常画像はそのまま WPF にコピーできます。Mat を2枚複製せず、
        // 深度やチャンネル数の変換が必要な場合だけ作業用 Mat を確保します。
        Mat? normalized = null;
        Mat? converted = null;
        try
        {
            Mat pixels = mat;
            if (mat.Depth() != MatType.CV_8U)
            {
                double scale = mat.Depth() switch
                {
                    var depth when depth == MatType.CV_16U => 255.0 / 65535.0,
                    var depth when depth == MatType.CV_16S => 255.0 / 32767.0,
                    var depth when depth == MatType.CV_32F || depth == MatType.CV_64F => 255.0,
                    _ => 1.0,
                };
                normalized = new Mat();
                mat.ConvertTo(normalized, MatType.CV_8U, scale);
                pixels = normalized;
            }

            int channels = pixels.Channels();
            if (channels != 1 && channels != 3 && channels != 4)
            {
                using var singleChannel = new Mat();
                Cv2.ExtractChannel(pixels, singleChannel, 0);
                converted = new Mat();
                Cv2.CvtColor(singleChannel, converted, ColorConversionCodes.GRAY2BGR);
                pixels = converted;
                channels = 3;
            }

            PixelFormat pixelFormat = channels switch
            {
                1 => PixelFormats.Gray8,
                3 => PixelFormats.Bgr24,
                4 => PixelFormats.Bgra32,
                _ => throw new NotSupportedException($"サポートされていないチャンネル数です: {channels}"),
            };
            int stride = checked((int)pixels.Step());
            // ROI の最終行には親 Mat の行末までの領域がない場合があります。
            int bufferSize = checked(stride * (pixels.Height - 1) + pixels.Width * channels);
            var bitmapSource = BitmapSource.Create(pixels.Width, pixels.Height, 96, 96,
                pixelFormat, null, pixels.Data, bufferSize, stride);
            bitmapSource.Freeze();
            return bitmapSource;
        }
        finally
        {
            converted?.Dispose();
            normalized?.Dispose();
        }
    }
}

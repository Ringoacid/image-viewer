using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace ImageViewer.Helpers.Ocr;

/// <summary>
/// ダウンロードした ONNX Runtime と DirectML を、ONNX Runtime の API を初めて使う前に読み込みます。
/// </summary>
internal static class OcrNativeLibrary
{
    private static readonly Lock Gate = new();
    private static string? loadedDirectory;
    private static IntPtr onnxRuntimeHandle;

    /// <summary>DirectML.dll を読み込めた場合は true。読み込めない環境では CPU で実行します。</summary>
    public static bool IsDirectMLLoaded { get; private set; }

    public static void Load(string directory)
    {
        directory = Path.GetFullPath(directory);
        lock (Gate)
        {
            if (loadedDirectory is not null)
            {
                // 読み込んだネイティブ DLL はプロセスの終了まで解放できません。
                if (!string.Equals(loadedDirectory, directory, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("別の場所の ONNX Runtime がすでに読み込まれています。アプリを再起動してください。");
                return;
            }

            // System32 にも古い DirectML.dll があるため、ONNX Runtime より先にフルパスで読み込みます。
            // 同じモジュール名の DLL が読み込み済みであれば、ONNX Runtime はそれを使います。
            IsDirectMLLoaded = NativeLibrary.TryLoad(Path.Combine(directory, OcrPackage.DirectMLFileName), out _);
            onnxRuntimeHandle = NativeLibrary.Load(Path.Combine(directory, OcrPackage.OnnxRuntimeFileName));

            // ONNX Runtime の既定のリゾルバーはアプリのフォルダーを探すため、読み込んだ DLL を返すものに置き換えます。
            OrtEnv.DisableDllImportResolver = true;
            NativeLibrary.SetDllImportResolver(typeof(OrtEnv).Assembly, Resolve);
            loadedDirectory = directory;
        }
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        => libraryName is "onnxruntime" or "onnxruntime.dll" ? onnxRuntimeHandle : IntPtr.Zero;
}

# Third-party notices / サードパーティのライセンス表示

Animated Image Viewer (アニメーション画像ビューアー) is released under the [MIT License](LICENSE). It includes or uses the components below.
The full Japanese notice, including license texts, is in [ImageViewer/ThirdPartyNotices.md](ImageViewer/ThirdPartyNotices.md), which ships with the app as `ThirdPartyNotices.md`.
License files bundled with the app are in [ImageViewer/ThirdPartyLicenses/](ImageViewer/ThirdPartyLicenses/).

Image Viewer は [MIT License](LICENSE) で公開しています。次の部品を同梱、または利用しています。ライセンスの全文を含む日本語の表示は [ImageViewer/ThirdPartyNotices.md](ImageViewer/ThirdPartyNotices.md) にあり、配布物にも `ThirdPartyNotices.md` として入っています。

## Bundled with the app / 配布物に含むもの

| Component | Version | License | Notes |
| --- | --- | --- | --- |
| .NET runtime and WPF (self-contained) | 10.0 | MIT | Bundled because the app is published self-contained. Third-party notices: https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT and https://github.com/dotnet/wpf/blob/main/THIRD-PARTY-NOTICES.TXT |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | © .NET Foundation and Contributors |
| SkiaSharp / SkiaSharp.NativeAssets.Win32 | 4.159.0 | MIT (Skia: BSD-3-Clause) | `ThirdPartyLicenses/SkiaSharp-LICENSE.txt`, `ThirdPartyLicenses/SkiaSharp.NativeAssets.Win32-THIRD-PARTY-NOTICES.txt` |
| OpenCvSharp4 / OpenCvSharp4.runtime.win | 4.13.0 | Apache-2.0 | © 2008 shimat |
| OpenCV (inside `OpenCvSharpExtern.dll`) | 4.13 | Apache-2.0 | OpenCV links image codecs such as libjpeg-turbo, libpng, libtiff, libwebp, OpenJPEG and zlib under their own permissive licenses. See https://github.com/opencv/opencv/tree/4.x/3rdparty |
| Microsoft.ML.OnnxRuntime.Managed | 1.24.4 | MIT | Managed wrapper only. `ThirdPartyLicenses/OnnxRuntime-LICENSE.txt` |
| System.Numerics.Tensors | (dependency) | MIT | Part of .NET |

## Ported source code / 移植したソース

| Component | License | Where |
| --- | --- | --- |
| Mozilla `WindowsUserChoice.cpp` (UserChoice hash) | **MPL-2.0** | `ImageViewer/Helpers/Associations/UserChoiceHash.cs`. The GitHub edition ships the source of this file as `ThirdPartySources/UserChoiceHash.cs` together with `ThirdPartyLicenses/MPL-2.0.txt`, so recipients get the MPL-covered source. The Microsoft Store edition does not include this code. Original: https://github.com/mozilla/gecko-dev/blob/master/browser/components/shell/WindowsUserChoice.cpp |
| Clipper 6.4.2 `ClipperOffset` (round join only) | Boost Software License 1.0 | `PaddleOcrEngine.Unclip`. © 2010-2017 Angus Johnson |
| PaddleOCR / RapidOCR pre- and post-processing (reimplemented in C#) | Apache-2.0 | `ImageViewer/Helpers/Ocr/` |

MPL-2.0 applies file by file. Only `UserChoiceHash.cs` is under MPL-2.0; the rest of Animated Image Viewer stays under the MIT License.

MPL-2.0 はファイル単位で効きます。MPL-2.0 なのは `UserChoiceHash.cs` だけで、ほかは MIT License のままです。GitHub 版の配布物には、このファイルのソースと MPL-2.0 の全文を同梱しています。Microsoft Store 版には、このコードを含めません。

## Downloaded on demand (not bundled) / 使うときにダウンロードするもの（同梱しない）

These files are downloaded only when the user chooses to download a text recognition model. They are verified with SHA-256 before use.

| File | Source | License |
| --- | --- | --- |
| `onnxruntime.dll` | Microsoft.ML.OnnxRuntime.DirectML 1.24.4 (NuGet.org) | MIT |
| `DirectML.dll` | Microsoft.AI.DirectML 1.15.4 (NuGet.org) | Microsoft Software License Terms for DirectML (redistributable) |
| PP-OCRv6 tiny / small / medium (ONNX) | RapidAI/RapidOCR on ModelScope (converted from PaddleOCR) | Apache-2.0 |
| PaddleOCR-VL-1.6 Q4_K_M (GGUF) | LunarOilRig/PaddleOCR-VL-1.6-GGUF-Q4 on Hugging Face (community quantization of PaddlePaddle/PaddleOCR-VL-1.6) | Apache-2.0 |
| llama.cpp b12503 (Vulkan, Windows x64) | ggml-org/llama.cpp on GitHub | MIT (`libomp.dll`: Apache-2.0 WITH LLVM-exception) |

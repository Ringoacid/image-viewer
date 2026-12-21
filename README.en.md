# Image Viewer

[日本語](README.md)

A fast image viewer for Windows. Browse the images in a folder in the same order as File Explorer, read the text in an image on your own PC and copy it right from the image, and step through animated GIF and WebP files frame by frame.

> The user interface is currently in Japanese only.

![The text recognition panel](docs/store/screenshots/02-ocr.png)

## Features

- Views 22 formats, including JPEG, PNG, GIF, WebP, TIFF and BMP. Follows the EXIF orientation of photos.
- Previous / next image in the order File Explorer shows them (sorted or grouped), full screen, zoom and pan.
- Text recognition (OCR) for many languages, including Japanese and English. Select text directly on the image and copy it. Uses the GPU (DirectML or Vulkan) when available and falls back to the CPU.
- Animated GIF / WebP playback with pause, seek, and single-frame stepping.
- Save rotation and flips (JPEG keeps its pixels and only the EXIF orientation changes), move to the Recycle Bin.
- Light and dark themes. An optional resident mode makes later launches faster.

## Install

| Channel | How |
| --- | --- |
| Installer (GitHub Releases) | Run `ImageViewerSetup_<version>.exe`. During setup you can choose which file types should open with Image Viewer by default. |
| Portable (GitHub Releases) | Extract `ImageViewer-win-x64.zip` and run `ImageViewer.exe`. |
| Microsoft Store | Coming. The Store edition does not change default apps by itself and has no in-app update check; the Store delivers updates. |

All packages include the .NET runtime and run on Windows 10/11 (x64). The GitHub builds are not code-signed yet, so Windows SmartScreen may ask for confirmation when you run a downloaded file.

## Text recognition models

The models are not included in the app. They are downloaded only when you click "Download" in the text recognition panel or in Settings. Files come from NuGet.org, ModelScope, Hugging Face and GitHub, are verified with SHA-256, and are stored in `%LOCALAPPDATA%\ImageViewer\ocr`.

| Model | Download | Notes |
| --- | --- | --- |
| PP-OCRv6 small (default) | about 47 MB | Multilingual including Japanese. Under a second per image |
| PP-OCRv6 tiny | about 22 MB | Smallest. Does not support Japanese |
| PP-OCRv6 medium | about 154 MB | Multilingual including Japanese. Larger than small |
| PaddleOCR-VL-1.6 | about 936 MB | A large vision-language model (4-bit). Takes a few seconds per image. Needs the Microsoft Visual C++ Redistributable (x64) |

You can delete the downloaded files from Settings at any time.

## Privacy

The app never sends your images or the recognized text anywhere. It connects to the internet only to download text recognition models and, in the GitHub edition, to check for updates. See the [privacy policy](docs/PRIVACY.md).

## Build from source

Requires Windows and the .NET 10 SDK. Run from the repository root in PowerShell.

```powershell
dotnet build ImageViewer.sln -c Release
dotnet run --project ImageViewer/ImageViewer.csproj
dotnet run --project tests/ViewerChecks/ViewerChecks.csproj -c Release
./release.ps1                                        # portable package
./release.ps1 -BuildInstaller                        # installer (Inno Setup 6)
./packaging/msix/build-msix.ps1 -SignWithTestCertificate   # Microsoft Store edition (MSIX, Windows SDK)
```

The Store edition is built with `-p:Distribution=Store`. See [docs/DISTRIBUTION.md](docs/DISTRIBUTION.md) (Japanese) for the differences between the editions.

## License

Image Viewer is released under the [MIT License](LICENSE). `UserChoiceHash.cs`, which is used only to set default apps in the GitHub edition, is ported from Mozilla code and is under the Mozilla Public License 2.0. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for the components the app uses.

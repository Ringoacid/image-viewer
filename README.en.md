# Animated Image Viewer

Japanese name: アニメーション画像ビューアー

[日本語](README.md)

An image viewer for Windows that lets you scrub animated GIF and WebP files with a seek bar, pause them, and step one frame forward or back. The current frame number and time are always shown, so you can stop at exactly the moment you want to inspect. It is also light and fast: images you double-click in File Explorer appear right away.

> The user interface is currently in Japanese only.

<!-- Top animated WebP: when the recording arrives, replace the still image below with this one (see docs/media/README.md)
![Playing an animated GIF, pausing it, stepping frame by frame and seeking](docs/media/01-animation.webp)
-->

![Stepping through a paused animated GIF frame by frame](docs/store/screenshots/03-animation.png)

## Features

- **Animated GIF / WebP**: play and pause, jump anywhere with the seek bar, step one frame forward or back, frame number and time.
- **Light and fast**: With the resident mode on, an 8000×6000 JPEG you have not opened before appears in about 0.5 seconds (Windows Photos: about 0.9 seconds). Even without the resident mode, an 8000×6000 PNG (about 100 MB) appears in about 0.85 seconds (Photos: about 1.3 seconds). While it waits in the background, the app keeps only a few MB in RAM. Large high-resolution images open at full resolution. See the [benchmark](docs/performance/README.md) (Japanese) for how this was measured.
- Text recognition (OCR) on your own PC: select and copy text right on the image. Many languages, including Japanese and English.
- Views 22 formats, including JPEG, PNG, GIF, WebP, TIFF and BMP. Follows the EXIF orientation of photos.
- Previous / next image in the order File Explorer shows them (sorted or grouped), full screen, zoom and pan.
- Save rotation and flips (JPEG keeps its pixels and only the EXIF orientation changes), move to the Recycle Bin.
- Light and dark themes.

<!-- Animated WebP goes here: docs/media/02-quick-open.webp
![A large image opening right after a double-click in File Explorer](docs/media/02-quick-open.webp)
-->

<!-- Animated WebP goes here: docs/media/03-folder-browsing.webp
![Flipping through the images in a folder with the arrow keys](docs/media/03-folder-browsing.webp)
-->

<!-- Animated WebP goes here: docs/media/04-ocr-select-copy.webp
![Recognizing the text in an image, then selecting and copying it](docs/media/04-ocr-select-copy.webp)
-->

<!-- Animated WebP goes here: docs/media/05-zoom-fullscreen.webp
![Zooming and panning, then full screen with the playback bar showing and hiding](docs/media/05-zoom-fullscreen.webp)
-->

<!-- Animated WebP goes here: docs/media/06-rotate-save.webp (optional)
![Rotating an image and saving its orientation](docs/media/06-rotate-save.webp)
-->

## Install

| Channel | How |
| --- | --- |
| Installer (GitHub Releases) | Run `ImageViewerSetup_<version>.exe`. During setup you can choose which file types should open with Animated Image Viewer by default. |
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

Animated Image Viewer is released under the [MIT License](LICENSE). `UserChoiceHash.cs`, which is used only to set default apps in the GitHub edition, is ported from Mozilla code and is under the Mozilla Public License 2.0. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for the components the app uses.

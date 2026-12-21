"""MSIX のロゴ画像を ImageViewer/Assets/app.svg から描きます。

Microsoft Edge のヘッドレス モードで SVG を指定の大きさに描き、Pillow で透明の余白を整えます。
生成した PNG は packaging/msix/Assets/ にコミットしているので、アイコンを変えたときだけ実行します。

    python -I packaging/msix/render-assets.py
"""
import pathlib
import subprocess
import sys
import tempfile

from PIL import Image

ROOT = pathlib.Path(__file__).resolve().parents[2]
SVG = ROOT / "ImageViewer" / "Assets" / "app.svg"
OUT = pathlib.Path(__file__).resolve().parent / "Assets"
EDGE = pathlib.Path(r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe")

# (ファイル名, 幅, 高さ, アイコンの大きさの割合)
TARGETS = [
    ("Square44x44Logo.scale-100.png", 44, 44, 1.0),
    ("Square44x44Logo.scale-200.png", 88, 88, 1.0),
    ("Square150x150Logo.scale-100.png", 150, 150, 0.66),
    ("Square150x150Logo.scale-200.png", 300, 300, 0.66),
    ("Wide310x150Logo.scale-100.png", 310, 150, 0.66),
    ("Wide310x150Logo.scale-200.png", 620, 300, 0.66),
    ("StoreLogo.scale-100.png", 50, 50, 1.0),
    ("StoreLogo.scale-200.png", 100, 100, 1.0),
]
# タスクバーやスタートの一覧で使う、プレートなしの画像。
for size in (16, 24, 32, 48, 256):
    TARGETS.append((f"Square44x44Logo.targetsize-{size}_altform-unplated.png", size, size, 1.0))
    TARGETS.append((f"Square44x44Logo.targetsize-{size}.png", size, size, 1.0))


MASTER_SIZE = 1024


def render_svg(size: int, workdir: pathlib.Path) -> Image.Image:
    html = workdir / f"icon-{size}.html"
    html.write_text(
        "<!doctype html><html><body style='margin:0;background:transparent'>"
        f"<img src='{SVG.as_uri()}' width='{size}' height='{size}' style='display:block'></body></html>",
        encoding="utf-8",
    )
    png = workdir / f"icon-{size}.png"
    subprocess.run(
        [str(EDGE), "--headless=new", f"--user-data-dir={workdir / 'profile'}", "--no-first-run", "--disable-gpu", "--hide-scrollbars", "--force-device-scale-factor=1",
         "--default-background-color=00000000", f"--window-size={size},{size}",
         f"--screenshot={png}", html.as_uri()],
        check=True, capture_output=True, timeout=60,
    )
    return Image.open(png).convert("RGBA").crop((0, 0, size, size))


def main() -> int:
    OUT.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as tmp:
        work = pathlib.Path(tmp)
        # 一度だけ大きく描き、各サイズへ縮小します。
        master = render_svg(MASTER_SIZE, work)
        for name, width, height, ratio in TARGETS:
            icon_size = max(1, round(min(width, height) * ratio))
            icon = master.resize((icon_size, icon_size), Image.Resampling.LANCZOS)
            canvas = Image.new("RGBA", (width, height), (0, 0, 0, 0))
            canvas.paste(icon, ((width - icon_size) // 2, (height - icon_size) // 2), icon)
            canvas.save(OUT / name)
            print(f"{name}: {width}x{height}")
    return 0


if __name__ == "__main__":
    sys.exit(main())

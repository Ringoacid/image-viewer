"""README 用のアニメーション WebP を録画するときに開くサンプル画像を作ります。

どの画像もこのスクリプトが図形と文字から描くもので、写真や他人の作品は使っていません。
文字には Windows に入っている Noto Sans JP（SIL Open Font License）を使います。

    python -I docs/media/make-recording-samples.py [出力先のフォルダー] [--skip-large | --jpg-only]

出力先を省くと、リポジトリの外の C:\\Users\\<ユーザー名>\\Videos\\animated-image-viewer-readme\\samples に書きます。
出力は次のとおりです（--skip-large を付けると 8000×6000 の画像を作らず、--jpg-only を付けると JPEG だけを作ります）。

    animation.gif / animation.webp    動く図形と、コマ番号・時刻が大きく出る 96 コマ（9.6 秒）
    large/large-8000x6000.jpg|png     速さを見せる大きな静止画
    folder/01〜06                     ← → での切り替えを見せる 6 枚（1600×1000、PNG）
    ocr/ocr-notice.png                文字の読み取りを見せる、日本語と英語の貼り紙
"""
import argparse
import colorsys
import math
import pathlib
import sys

import numpy as np
from PIL import Image, ImageDraw, ImageFont

FONT = r"C:\Windows\Fonts\NotoSansJP-VF.ttf"

# アニメーションの設定。コマ番号と時刻の表示を、録画で読める大きさにします
ANIM_W, ANIM_H = 960, 640
ANIM_FRAMES = 96
ANIM_FRAME_MS = 100


# Noto Sans JP が入っていない Windows では、日本語版 Windows に入っている游ゴシックとメイリオを使います。
FALLBACK_FONTS = {
    "Regular": [r"C:\Windows\Fonts\YuGothR.ttc", r"C:\Windows\Fonts\meiryo.ttc"],
    "Bold": [r"C:\Windows\Fonts\YuGothB.ttc", r"C:\Windows\Fonts\meiryob.ttc"],
}


def font(size: int, weight: str = "Regular") -> ImageFont.FreeTypeFont:
    if pathlib.Path(FONT).exists():
        f = ImageFont.truetype(FONT, size)
        try:
            f.set_variation_by_name(weight)
        except (OSError, ValueError):
            pass
        return f
    for path in FALLBACK_FONTS["Regular" if weight == "Regular" else "Bold"]:
        if pathlib.Path(path).exists():
            return ImageFont.truetype(path, size)
    raise FileNotFoundError("日本語のフォント（Noto Sans JP、游ゴシック、メイリオ）が見つかりません。")


def hsv(h: float, s: float, v: float) -> tuple[int, int, int]:
    r, g, b = colorsys.hsv_to_rgb(h % 1.0, s, v)
    return int(r * 255), int(g * 255), int(b * 255)


def centered(d: ImageDraw.ImageDraw, cx: float, cy: float, text: str, f: ImageFont.FreeTypeFont, fill) -> None:
    d.text((cx, cy), text, font=f, fill=fill, anchor="mm")


def animation_frames() -> list[Image.Image]:
    """跳ねるボール、まわる点、色が変わる背景を描いた、コマ番号つきの絵です。

    背景の色相が 1 周するので、コマ送りでもシークでも、いま何コマ目かが見て分かります。
    """
    w, h, n = ANIM_W, ANIM_H, ANIM_FRAMES
    big = font(150, "Bold")
    mid = font(46, "Bold")
    small = font(30, "Medium")
    frames = []
    for i in range(n):
        t = i / n
        img = Image.new("RGB", (w, h), hsv(t, 0.18, 0.97))
        d = ImageDraw.Draw(img)
        floor = 520
        d.rectangle((0, floor, w, h), fill=hsv(t + 0.5, 0.35, 0.55))

        # 跳ねるボール（左から右へ 1 往復）
        x = 120 + (0.5 - 0.5 * math.cos(t * math.pi * 2)) * (w - 240)
        y = floor - 60 - abs(math.sin(t * math.pi * 4)) * 90
        squash = 1.0 + (0.35 if y > floor - 70 else 0.0)
        rx, ry = 50 * squash, 50 / squash
        d.ellipse((x - 80, floor - 12, x + 80, floor + 12), fill=hsv(t + 0.5, 0.45, 0.4))
        d.ellipse((x - rx, y - ry, x + rx, y + ry), fill=hsv(t + 0.55, 0.75, 0.95), outline=(40, 40, 60), width=5)

        # 画面の中央でまわる点
        cx, cy = w / 2, 190
        for k in range(8):
            a = t * math.pi * 4 + k * math.pi / 4
            px, py = cx + math.cos(a) * 340, cy + math.sin(a) * 105
            r = 12 + 6 * math.sin(a + t * math.pi * 2)
            d.ellipse((px - r, py - r, px + r, py + r), fill=hsv(t + k / 8, 0.7, 0.9))

        # コマ番号と時刻
        centered(d, cx, 190, f"{i + 1:02d}", big, (30, 36, 56))
        centered(d, cx, 60, f"フレーム {i + 1} / {n}", mid, (30, 36, 56))
        centered(d, cx, 295, f"{i * ANIM_FRAME_MS / 1000:.1f} 秒", mid, (30, 36, 56))
        d.text((24, h - 44), "サンプル画像（スクリプトで描いたものです）", font=small, fill=(245, 245, 250))
        frames.append(img)
    return frames


def write_animation(out: pathlib.Path) -> None:
    frames = animation_frames()
    gif = [f.convert("P", palette=Image.Palette.ADAPTIVE, colors=128, dither=Image.Dither.NONE) for f in frames]
    gif[0].save(out / "animation.gif", save_all=True, append_images=gif[1:], duration=ANIM_FRAME_MS, loop=0, optimize=False)
    frames[0].save(
        out / "animation.webp", save_all=True, append_images=frames[1:], duration=ANIM_FRAME_MS, loop=0,
        quality=92, method=4,
    )


def write_large(out: pathlib.Path, png: bool = True) -> None:
    """8000×6000 の絵です。細かいノイズと目盛りを入れ、拡大したときに細部が見えるようにします。"""
    w, h = 8000, 6000
    rng = np.random.default_rng(2026)
    y, x = np.mgrid[0:h, 0:w].astype(np.float32)
    r = 30 + 150 * (x / w)
    g = 60 + 130 * (y / h)
    b = 170 - 90 * (x / w) + 40 * np.sin(x / 300.0) * np.cos(y / 220.0)
    px = np.stack([r, g, b], axis=-1)
    px += rng.normal(0, 9, size=px.shape).astype(np.float32)
    img = Image.fromarray(np.clip(px, 0, 255).astype(np.uint8), "RGB")
    d = ImageDraw.Draw(img)
    # 同心円と、500 px ごとの目盛り
    for k in range(1, 9):
        rr = k * 380
        d.ellipse((w / 2 - rr, h / 2 - rr, w / 2 + rr, h / 2 + rr), outline=(255, 255, 255), width=6)
    label = font(70, "Medium")
    for gx in range(0, w, 500):
        d.line((gx, 0, gx, h), fill=(255, 255, 255), width=2)
        d.text((gx + 12, 12), f"x={gx}", font=label, fill=(255, 255, 255))
    for gy in range(0, h, 500):
        d.line((0, gy, w, gy), fill=(255, 255, 255), width=2)
        d.text((12, gy + 12), f"y={gy}", font=label, fill=(255, 255, 255))
    centered(d, w / 2, h / 2 - 220, "8000 × 6000", font(620, "Bold"), (255, 255, 255))
    centered(d, w / 2, h / 2 + 330, "拡大しても細部が残る、大きなサンプル画像", font(210, "Bold"), (255, 235, 150))
    (out / "large").mkdir(parents=True, exist_ok=True)
    img.save(out / "large" / "large-8000x6000.jpg", quality=92)
    if png:
        img.save(out / "large" / "large-8000x6000.png", compress_level=6)


def write_folder(out: pathlib.Path) -> None:
    """フォルダーの切り替えを見せる 6 枚です。番号、名前、形が一目で違うようにします。"""
    folder = out / "folder"
    folder.mkdir(parents=True, exist_ok=True)
    w, h = 1600, 1000
    items = [
        ("01-あか", "あか", 0.00, "circle"),
        ("02-だいだい", "だいだい", 0.08, "triangle"),
        ("03-きいろ", "きいろ", 0.15, "square"),
        ("04-みどり", "みどり", 0.33, "star"),
        ("05-あお", "あお", 0.58, "diamond"),
        ("06-むらさき", "むらさき", 0.78, "ring"),
    ]
    total = len(items)
    for index, (stem, name, hue, shape) in enumerate(items, start=1):
        img = Image.new("RGB", (w, h), hsv(hue, 0.22, 0.97))
        d = ImageDraw.Draw(img)
        fill, edge = hsv(hue, 0.78, 0.92), hsv(hue, 0.9, 0.45)
        cx, cy, s = w / 2, 430, 260
        if shape == "circle":
            d.ellipse((cx - s, cy - s, cx + s, cy + s), fill=fill, outline=edge, width=10)
        elif shape == "triangle":
            d.polygon([(cx, cy - s), (cx + s * 1.1, cy + s * 0.85), (cx - s * 1.1, cy + s * 0.85)], fill=fill, outline=edge, width=10)
        elif shape == "square":
            d.rounded_rectangle((cx - s, cy - s, cx + s, cy + s), radius=40, fill=fill, outline=edge, width=10)
        elif shape == "star":
            pts = []
            for k in range(10):
                a = -math.pi / 2 + k * math.pi / 5
                rr = s * 1.15 if k % 2 == 0 else s * 0.5
                pts.append((cx + math.cos(a) * rr, cy + math.sin(a) * rr))
            d.polygon(pts, fill=fill, outline=edge, width=10)
        elif shape == "diamond":
            d.polygon([(cx, cy - s * 1.15), (cx + s, cy), (cx, cy + s * 1.15), (cx - s, cy)], fill=fill, outline=edge, width=10)
        else:
            d.ellipse((cx - s, cy - s, cx + s, cy + s), outline=fill, width=90)
        centered(d, cx, 790, f"{index} / {total}", font(150, "Bold"), (30, 36, 56))
        centered(d, cx, 920, name, font(70, "Medium"), (30, 36, 56))
        img.save(folder / f"{stem}.png")


def write_ocr(out: pathlib.Path) -> None:
    """文字の読み取りを見せる、日本語と英語の貼り紙です。縦書きは使いません。"""
    folder = out / "ocr"
    folder.mkdir(parents=True, exist_ok=True)
    w, h = 1800, 1250
    img = Image.new("RGB", (w, h), (247, 244, 235))
    d = ImageDraw.Draw(img)
    d.rectangle((0, 0, w, 160), fill=(176, 72, 40))
    d.text((90, 36), "駅前ベーカリー　年末のお知らせ", font=font(70, "Bold"), fill="white")
    lines = [
        ("営業時間", 54, "Bold", (40, 30, 26)),
        ("12月29日（火）から1月3日（日）は、午前8時から午後3時までです。", 40, "Regular", (50, 40, 34)),
        ("1月4日（月）は定休日です。", 40, "Regular", (50, 40, 34)),
        ("", 20, "Regular", (0, 0, 0)),
        ("予約できるもの", 54, "Bold", (40, 30, 26)),
        ("・食パン（1.5斤）　・くるみパン　・シナモンロール", 40, "Regular", (50, 40, 34)),
        ("・ご予約は 12月26日までに店頭でお願いします", 40, "Regular", (50, 40, 34)),
        ("", 20, "Regular", (0, 0, 0)),
        ("Station Bakery — Year-end Notice", 46, "Bold", (40, 30, 26)),
        ("Open 8:00-15:00 from Dec 29 to Jan 3. Closed on Jan 4.", 38, "Regular", (50, 40, 34)),
    ]
    y = 230
    for text, size, weight, color in lines:
        if text:
            d.text((90, y), text, font=font(size, weight), fill=color)
        y += int(size * 1.7)
    d.rounded_rectangle((1280, 880, 1700, 1160), radius=24, outline=(176, 72, 40), width=6)
    d.text((1320, 925), "電話", font=font(40, "Bold"), fill=(176, 72, 40))
    d.text((1320, 1000), "000-0000-0000", font=font(48, "Bold"), fill=(176, 72, 40))
    img.save(folder / "ocr-notice.png")


def main() -> int:
    parser = argparse.ArgumentParser(description="README 用の録画に使うサンプル画像を作ります。")
    parser.add_argument("out", nargs="?", help="出力先のフォルダー")
    parser.add_argument("--skip-large", action="store_true", help="8000×6000 の画像を作りません")
    parser.add_argument("--jpg-only", action="store_true", help="8000×6000 の画像は JPEG だけを作ります（PNG は約 100 MB で、作るのに時間がかかります）")
    args = parser.parse_args()
    if args.out:
        out = pathlib.Path(args.out)
    else:
        out = pathlib.Path.home() / "Videos" / "animated-image-viewer-readme" / "samples"
    out.mkdir(parents=True, exist_ok=True)
    write_animation(out)
    write_folder(out)
    write_ocr(out)
    if not args.skip_large:
        write_large(out, png=not args.jpg_only)
    for p in sorted(out.rglob("*")):
        if p.is_file():
            print(f"{p.relative_to(out)}: {p.stat().st_size / 1e6:.2f} MB")
    print(f"Wrote sample images to {out}")
    return 0


if __name__ == "__main__":
    sys.exit(main())

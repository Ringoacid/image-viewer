"""ストアのスクリーンショットに使うサンプル画像を作ります。

どの画像もこのスクリプトが図形と文字から描くもので、写真や他人の作品は使っていません。
文字には Windows に入っている Noto Sans JP（SIL Open Font License）を使います。

    python -I docs/store/make-sample-images.py <出力先のフォルダー>
"""
import math
import pathlib
import random
import sys

from PIL import Image, ImageDraw, ImageFilter, ImageFont

FONT = r"C:\Windows\Fonts\NotoSansJP-VF.ttf"


def font(size: int, weight: str = "Regular") -> ImageFont.FreeTypeFont:
    f = ImageFont.truetype(FONT, size)
    try:
        f.set_variation_by_name(weight)
    except (OSError, ValueError):
        pass
    return f


def landscape(path: pathlib.Path) -> None:
    """夕暮れの山と湖の、写真に見立てた絵です。"""
    w, h = 2400, 1600
    img = Image.new("RGB", (w, h))
    px = img.load()
    for y in range(h):
        t = y / h
        r = int(255 * (1 - t) * 0.95 + 40 * t)
        g = int(150 * (1 - t) + 50 * t)
        b = int(110 * (1 - t) + 120 * t)
        for x in range(w):
            px[x, y] = (r, g, b)
    d = ImageDraw.Draw(img)
    d.ellipse((1500, 380, 1820, 700), fill=(255, 224, 170))
    rnd = random.Random(7)
    layers = [((92, 62, 110), 760, 220), ((62, 44, 88), 880, 160), ((38, 30, 64), 1000, 110)]
    for color, base, amp in layers:
        pts = [(0, h)]
        phase = rnd.random() * 6
        for x in range(0, w + 20, 20):
            y = base - amp * (0.6 * math.sin(x / 260 + phase) + 0.4 * math.sin(x / 97 + phase * 2)) - rnd.random() * 12
            pts.append((x, y))
        pts.append((w, h))
        d.polygon(pts, fill=color)
    lake = Image.new("RGB", (w, 420), (30, 40, 80))
    ld = ImageDraw.Draw(lake)
    for i in range(60):
        y = rnd.randint(0, 420)
        x = rnd.randint(1300, 2000)
        ld.line((x, y, x + rnd.randint(40, 220), y), fill=(250, 200, 150), width=3)
    lake = lake.filter(ImageFilter.GaussianBlur(2))
    img.paste(lake, (0, h - 420))
    img.save(path, quality=92)


def memo(path: pathlib.Path) -> None:
    """文字認識の例に使う、日本語と英語のお知らせの紙です。"""
    w, h = 1800, 1250
    img = Image.new("RGB", (w, h), (246, 243, 234))
    d = ImageDraw.Draw(img)
    d.rectangle((0, 0, w, 150), fill=(35, 78, 140))
    d.text((80, 38), "図書館だより　12月号", font=font(64, "Bold"), fill="white")
    lines = [
        ("年末年始の開館時間", 52, "Bold", (30, 30, 30)),
        ("12月28日（月）から1月4日（月）までは休館します。", 40, "Regular", (40, 40, 40)),
        ("返却ポストは休館中も使えます。", 40, "Regular", (40, 40, 40)),
        ("", 20, "Regular", (0, 0, 0)),
        ("新しく入った本", 52, "Bold", (30, 30, 30)),
        ("・はじめての天体観測　・冬のスープ料理 100", 40, "Regular", (40, 40, 40)),
        ("・Python で学ぶデータ分析", 40, "Regular", (40, 40, 40)),
        ("", 20, "Regular", (0, 0, 0)),
        ("Library News — Holiday Hours", 46, "Bold", (30, 30, 30)),
        ("Closed from Dec 28 to Jan 4. The book drop stays open.", 38, "Regular", (40, 40, 40)),
    ]
    y = 220
    for text, size, weight, color in lines:
        if text:
            d.text((90, y), text, font=font(size, weight), fill=color)
        y += int(size * 1.7)
    d.rounded_rectangle((1340, 900, 1700, 1160), radius=24, outline=(35, 78, 140), width=6)
    d.text((1380, 950), "TEL", font=font(40, "Bold"), fill=(35, 78, 140))
    d.text((1380, 1020), "000-0000", font=font(48, "Bold"), fill=(35, 78, 140))
    img.save(path)


def animation(path: pathlib.Path) -> None:
    """跳ねるボールのアニメーション GIF（24 コマ）です。"""
    w, h, n = 960, 640, 24
    frames = []
    for i in range(n):
        img = Image.new("RGB", (w, h), (232, 244, 255))
        d = ImageDraw.Draw(img)
        d.rectangle((0, 520, w, h), fill=(120, 190, 120))
        t = i / n
        x = 120 + t * 720
        y = 500 - abs(math.sin(t * math.pi * 2)) * 360
        squash = 1.25 if y > 470 else 1.0
        rx, ry = 50 * squash, 50 / squash
        d.ellipse((x - 70, 515, x + 70, 535), fill=(90, 150, 90))
        d.ellipse((x - rx, y - ry, x + rx, y + ry), fill=(235, 90, 70), outline=(150, 40, 30), width=4)
        d.text((30, 24), f"{i + 1:02d} / {n}", font=font(36, "Bold"), fill=(60, 80, 110))
        frames.append(img.convert("P", palette=Image.Palette.ADAPTIVE, colors=64))
    frames[0].save(path, save_all=True, append_images=frames[1:], duration=60, loop=0, optimize=False)


def tiles(path: pathlib.Path) -> None:
    """幾何学模様の絵です。"""
    w, h = 2000, 1400
    img = Image.new("RGB", (w, h), (20, 24, 38))
    d = ImageDraw.Draw(img)
    rnd = random.Random(3)
    palette = [(255, 196, 61), (241, 91, 76), (74, 189, 172), (90, 140, 230), (245, 245, 240)]
    size = 100
    for gy in range(0, h, size):
        for gx in range(0, w, size):
            c = rnd.choice(palette)
            k = rnd.randint(0, 3)
            if k == 0:
                d.pieslice((gx, gy, gx + 2 * size, gy + 2 * size), 180, 270, fill=c)
            elif k == 1:
                d.ellipse((gx + 15, gy + 15, gx + size - 15, gy + size - 15), fill=c)
            elif k == 2:
                d.polygon([(gx, gy + size), (gx + size, gy + size), (gx + size, gy)], fill=c)
            else:
                d.rectangle((gx + 30, gy + 30, gx + size - 30, gy + size - 30), fill=c)
    img.save(path)


def main() -> int:
    out = pathlib.Path(sys.argv[1] if len(sys.argv) > 1 else "sample-images")
    out.mkdir(parents=True, exist_ok=True)
    landscape(out / "01-夕暮れの湖.jpg")
    memo(out / "02-図書館だより.png")
    animation(out / "03-bouncing-ball.gif")
    tiles(out / "04-tiles.png")
    print(f"Wrote sample images to {out}")
    return 0


if __name__ == "__main__":
    sys.exit(main())

"""起動の速さを測るための大きな画像（8000×6000）を作ります。

写真の代わりに、なだらかな色の変化と細かいノイズを描きます（ノイズがあると圧縮が効きにくく、実際の写真に近い大きさになります）。
中央には測定で表示を見分けるための赤紫の円を描きます。

    python -I docs/performance/make-large-images.py <出力先のフォルダー>
"""
import pathlib
import sys

import numpy as np
from PIL import Image

W, H = 8000, 6000
MARK = (230, 0, 200)  # 中央の円の色。measure-open-time.ps1 と合わせる


def main() -> int:
    out = pathlib.Path(sys.argv[1] if len(sys.argv) > 1 else "large-images")
    out.mkdir(parents=True, exist_ok=True)
    rng = np.random.default_rng(42)
    y, x = np.mgrid[0:H, 0:W].astype(np.float32)
    r = 40 + 150 * (x / W)
    g = 70 + 120 * (y / H)
    b = 160 - 80 * (x / W) + 40 * np.sin(x / 300.0) * np.cos(y / 200.0)
    img = np.stack([r, g, b], axis=-1)
    img += rng.normal(0, 10, size=img.shape).astype(np.float32)
    cx, cy, radius = W / 2, H / 2, min(W, H) * 0.3
    inside = (x - cx) ** 2 + (y - cy) ** 2 < radius ** 2
    img[inside] = np.array(MARK, dtype=np.float32) + rng.normal(0, 4, size=(int(inside.sum()), 3)).astype(np.float32)
    pixels = np.clip(img, 0, 255).astype(np.uint8)
    picture = Image.fromarray(pixels, "RGB")
    picture.save(out / "large-8000x6000.jpg", quality=92)
    picture.save(out / "large-8000x6000.png", compress_level=6)
    for p in sorted(out.glob("large-*")):
        print(f"{p.name}: {p.stat().st_size / 1e6:.1f} MB")
    return 0


if __name__ == "__main__":
    sys.exit(main())

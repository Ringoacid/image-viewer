"""4つのSVG案を明暗背景・実寸サイズで比較するPNGを作る。"""
from pathlib import Path
import json
import xml.etree.ElementTree as ET
from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent
PROPOSALS = json.loads((ROOT / 'proposals.json').read_text(encoding='utf-8'))
FONT = 'C:/Windows/Fonts/YuGothM.ttc'
BOLD = 'C:/Windows/Fonts/YuGothB.ttc'

def font(size, bold=False):
    return ImageFont.truetype(BOLD if bold else FONT, size)

def icon(item, size):
    return Image.open(ROOT / 'preview' / f"{Path(item['file']).stem}-{size}.png").convert('RGBA')

def lines(draw, text, x, y, max_width, face, fill, leading):
    line = ''
    for char in text:
        if line and draw.textlength(line + char, font=face) > max_width:
            draw.text((x, y), line, font=face, fill=fill)
            y += leading
            line = char
        else:
            line += char
    if line:
        draw.text((x, y), line, font=face, fill=fill)
    return y + leading

for item in PROPOSALS:
    tree = ET.parse(ROOT / item['file'])
    root = tree.getroot()
    assert root.attrib['viewBox'] == '0 0 256 256'
    assert root.find('{http://www.w3.org/2000/svg}title') is not None
    assert root.find('{http://www.w3.org/2000/svg}desc') is not None

board = Image.new('RGBA', (1440, 1140), '#F1F4F5')
draw = ImageDraw.Draw(board)
draw.text((56, 34), 'IMAGE VIEWER  /  ICON STUDIES', font=font(17, True), fill='#4B6570')
draw.text((54, 68), 'オリジナルアイコン  4つの方向性', font=font(34, True), fill='#172E43')
draw.text((56, 127), 'すべて編集可能な SVG  ·  画像の「閲覧」をモチーフに制作', font=font(18), fill='#50616D')

for index, item in enumerate(PROPOSALS):
    x = 56 + (index % 2) * 676
    y = 188 + (index // 2) * 442
    draw.rounded_rectangle((x, y, x + 652, y + 418), radius=22, fill='#FFFFFF')
    draw.rounded_rectangle((x + 22, y + 22, x + 206, y + 224), radius=16, fill='#EEF2F3')
    board.alpha_composite(icon(item, 256).resize((176, 176), Image.Resampling.LANCZOS), (x + 26, y + 35))
    draw.text((x + 230, y + 25), f"{item['id']}  {item['name']}", font=font(25, True), fill='#172E43')
    if item['recommended']:
        draw.rounded_rectangle((x + 230, y + 71, x + 314, y + 98), radius=13, fill='#DCF5EC')
        draw.text((x + 242, y + 71), 'おすすめ', font=font(14, True), fill='#216553')
    else:
        draw.text((x + 230, y + 73), 'SVG / 256 × 256', font=font(15), fill='#647680')
    lines(draw, item['tagline'], x + 230, y + 112, 390, font(17, True), '#243E4F', 28)
    lines(draw, item['description'], x + 230, y + 153, 391, font(15), '#536672', 25)
    for n, color in enumerate(item['palette']):
        draw.rounded_rectangle((x + 230 + n*26, y + 230, x + 248 + n*26, y + 248), radius=6, fill=color, outline='#DCE2E5')
    draw.text((x + 24, y + 262), '実寸プレビュー', font=font(13, True), fill='#536672')
    for group, bg, text_color in [(0, '#EEF2F3', '#536672'), (1, '#202A36', '#B8C4CD')]:
        rx = x + 22 + group * 307
        ry = y + 290
        draw.rounded_rectangle((rx, ry, rx + 292, ry + 108), radius=12, fill=bg)
        draw.text((rx + 12, ry + 10), 'LIGHT' if group == 0 else 'DARK', font=font(11, True), fill=text_color)
        for j, size in enumerate([16, 24, 32, 48]):
            cx = rx + 45 + j*65
            board.alpha_composite(icon(item, size), (cx - size//2, ry + 63 - size//2))
            draw.text((cx - 10, ry + 84), str(size), font=font(11), fill=text_color)

draw.text((56, 1100), 'PNGは比較用プレビューです。採用・編集用の原本は各SVG。', font=font(14), fill='#647680')
board.convert('RGB').save(ROOT / 'comparison.png')
print('Validated 4 SVG files; wrote comparison.png (1440 × 1140)')

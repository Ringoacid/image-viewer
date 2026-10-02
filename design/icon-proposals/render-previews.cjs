// SVG をプレビュー用 PNG に描画する。元の SVG は変更しない。
const fs = require('node:fs/promises');
const path = require('node:path');
const sharp = require('sharp');

async function main() {
  const dir = __dirname;
  const proposals = JSON.parse(await fs.readFile(path.join(dir, 'proposals.json'), 'utf8'));
  await fs.mkdir(path.join(dir, 'preview'), { recursive: true });
  for (const proposal of proposals) {
    const input = path.join(dir, proposal.file);
    const source = await fs.readFile(input);
    if (/<(?:image|script|foreignObject|text)\b|https?:\/\/(?!www\.w3\.org)/i.test(source.toString())) {
      throw new Error(`External or non-vector content in ${proposal.file}`);
    }
    for (const size of [16, 24, 32, 48, 64, 128, 256, 512]) {
      const output = path.join(dir, 'preview', `${proposal.file.replace('.svg', '')}-${size}.png`);
      await sharp(source, { density: 192 }).resize(size, size).png().toFile(output);
    }
    const stats = await sharp(path.join(dir, 'preview', `${proposal.file.replace('.svg', '')}-256.png`)).stats();
    if (stats.isOpaque) throw new Error(`No transparent outer margin in ${proposal.file}`);
    console.log(`Rendered ${proposal.file}: 16, 24, 32, 48, 64, 128, 256, 512 px`);
  }
}

main().catch(error => { console.error(error); process.exitCode = 1; });

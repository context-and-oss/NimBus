// Generates the 1200x630 Open Graph / social sharing card (site/social-card.png)
// from the front page. Zero external requests; uses system fonts.
// Run from website/: node scripts/generate-social-card.mjs [--out path/to/social-card.png]
import { mkdir, readFile } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

const repoRoot = fileURLToPath(new URL("../../", import.meta.url));
const args = process.argv.slice(2);
const outIdx = args.indexOf("--out");
const outPath = outIdx >= 0 && args[outIdx + 1]
  ? path.resolve(args[outIdx + 1])
  : path.join(repoRoot, "site", "social-card.png");

// The card shows the front page's own headline and drawing, so that the two cannot drift apart.
const site = name => readFile(path.join(repoRoot, "site", name), "utf8");
const [page, ...styles] = await Promise.all(["index.html", "css/tokens.css", "css/base.css", "css/opening.css"].map(site));
const headline = page.match(/<h1 id="hero-title">[\s\S]*?<\/h1>/)[0];
const drawing = page.match(/<svg class="hero-art"[\s\S]*?<\/svg>/)[0];
const brand = page.match(/<a class="brand"[\s\S]*?<\/a>/)[0];

const html = `<!doctype html>
<html lang="en" data-theme="light">
<head>
<meta charset="utf-8" />
<style>${styles.join("\n")}</style>
<style>
  body { width: 1200px; height: 630px; overflow: hidden; }
  .card { position: relative; width: 1200px; height: 630px; padding: 48px 56px; border-bottom: 10px solid var(--cta); }
  .card .brand { gap: 12px; font-size: 40px; }
  .card .brand svg { width: 52px; height: 52px; }
  .card h1 { width: 540px; margin: 52px 0 0; font-size: 76px; line-height: 1; letter-spacing: -0.058em; }
  .card .hero-art { position: absolute; top: 62px; right: 14px; width: 660px; }
  .card .art-type { font-size: 21px; }
</style>
</head>
<body>
  <div class="card front">${brand}${headline}${drawing}</div>
</body>
</html>`;

await mkdir(path.dirname(outPath), { recursive: true });
const browser = await chromium.launch();
try {
  const page = await browser.newPage({ viewport: { width: 1200, height: 630 }, deviceScaleFactor: 1, reducedMotion: "reduce" });
  await page.setContent(html, { waitUntil: "load" });
  await page.screenshot({ path: outPath, type: "png" });
  console.log(`Wrote 1200x630 social card to ${outPath}`);
} finally {
  await browser.close();
}

// Generates the 1200x630 Open Graph / social sharing card (site/social-card.png)
// in the NimBus Control Room palette. Zero external requests; uses system fonts.
// Run from website/: node scripts/generate-social-card.mjs [--out path/to/social-card.png]
import { mkdir } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

const repoRoot = fileURLToPath(new URL("../../", import.meta.url));
const args = process.argv.slice(2);
const outIdx = args.indexOf("--out");
const outPath = outIdx >= 0 && args[outIdx + 1]
  ? path.resolve(args[outIdx + 1])
  : path.join(repoRoot, "site", "social-card.png");

const html = `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8" />
<style>
  * { box-sizing: border-box; margin: 0; padding: 0; }
  html, body {
    width: 1200px;
    height: 630px;
    overflow: hidden;
    background: #0f0e0b;
    color: #f4f2ea;
    font-family: "Segoe UI Variable Display", "Segoe UI", system-ui, -apple-system, BlinkMacSystemFont, sans-serif;
    -webkit-font-smoothing: antialiased;
  }
  .card {
    position: relative;
    width: 1200px;
    height: 630px;
    padding: 56px 68px 52px;
    display: flex;
    flex-direction: column;
    justify-content: space-between;
    background:
      radial-gradient(900px 420px at 92% 8%, rgba(232, 116, 60, 0.14), transparent 65%),
      #0f0e0b;
    border-bottom: 10px solid #e8743c;
  }
  .top {
    display: flex;
    align-items: center;
    justify-content: space-between;
  }
  .brand {
    display: flex;
    align-items: center;
    gap: 18px;
  }
  .brand-mark {
    width: 60px;
    height: 60px;
    border-radius: 14px;
    border: 2px solid #413b31;
    background: #161410;
    display: grid;
    place-items: center;
  }
  .brand-name {
    font-size: 46px;
    font-weight: 800;
    letter-spacing: -0.025em;
    color: #f4f2ea;
  }
  .kicker {
    font-size: 22px;
    font-weight: 700;
    letter-spacing: 0.08em;
    text-transform: uppercase;
    color: #f39567;
  }
  .hero {
    display: flex;
    flex-direction: column;
    gap: 20px;
    margin-top: 6px;
  }
  h1 {
    font-size: 82px;
    font-weight: 800;
    line-height: 1.06;
    letter-spacing: -0.03em;
    color: #f4f2ea;
  }
  .sub {
    font-size: 30px;
    line-height: 1.32;
    color: #b8b2a3;
    font-weight: 500;
  }
  .strip {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 16px;
    padding: 20px 26px;
    border-radius: 14px;
    background: #161410;
    border: 2px solid #413b31;
  }
  .pill {
    flex: 1;
    display: flex;
    align-items: center;
    justify-content: center;
    padding: 14px 16px;
    border-radius: 10px;
    font-size: 26px;
    font-weight: 700;
    letter-spacing: -0.01em;
    white-space: nowrap;
  }
  .p-fl { background: #381712; border: 2px solid #e55a47; color: #fcbcb1; }
  .p-df { background: #31230b; border: 2px solid #e5a832; color: #f8d890; }
  .p-mv { background: #142336; border: 2px solid #5e9ee6; color: #b2d4fa; }
  .p-ok { background: #112a1d; border: 2px solid #3fb376; color: #a4e8c2; }
  .arrow {
    font-size: 32px;
    font-weight: 800;
    color: #e8743c;
    flex-shrink: 0;
  }
</style>
</head>
<body>
  <div class="card">
    <div class="top">
      <div class="brand">
        <div class="brand-mark">
          <svg xmlns="http://www.w3.org/2000/svg" width="46" height="46" viewBox="0 0 36 36" fill="none">
            <path d="M5 22c0-3.5 2.8-6.3 6.3-6.3.7 0 1.4.1 2 .3.8-3.7 4.1-6.5 8-6.5 4.2 0 7.6 3.2 8.1 7.2 2.7.4 4.8 2.7 4.8 5.5 0 3.1-2.5 5.5-5.5 5.5H11.3C7.8 27.7 5 25 5 22z" stroke="#f4f2ea" stroke-width="2.6" stroke-linejoin="round" />
            <circle cx="29" cy="11" r="3.4" fill="#e8743c" />
          </svg>
        </div>
        <span class="brand-name">NimBus</span>
      </div>
      <span class="kicker">Open-source .NET · Azure Service Bus</span>
    </div>

    <div class="hero">
      <h1>One message fails.<br />The rest can keep moving.</h1>
      <p class="sub">Track messages and recover failed work in order from one web console.</p>
    </div>

    <div class="strip">
      <div class="pill p-fl">01 Failed</div>
      <div class="pill p-df">02, 03 Wait</div>
      <span class="arrow" aria-hidden="true">→</span>
      <div class="pill p-mv">Retry works or skip</div>
      <span class="arrow" aria-hidden="true">→</span>
      <div class="pill p-ok">02 → 03 In order</div>
    </div>
  </div>
</body>
</html>`;

await mkdir(path.dirname(outPath), { recursive: true });
const browser = await chromium.launch();
try {
  const page = await browser.newPage({ viewport: { width: 1200, height: 630 }, deviceScaleFactor: 1 });
  await page.setContent(html, { waitUntil: "load" });
  await page.screenshot({ path: outPath, type: "png" });
  console.log(`Wrote 1200x630 social card to ${outPath}`);
} finally {
  await browser.close();
}

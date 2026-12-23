// From website/ after npm ci and npx playwright install chromium.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { access, readFile } from "node:fs/promises";
import { createRequire } from "node:module";
import http from "node:http";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

const require = createRequire(import.meta.url);
const sidebars = require("../sidebars.js");

const repoRoot = fileURLToPath(new URL("../../", import.meta.url));
const siteNextDir = path.join(repoRoot, "site-next");
const siteDir = path.join(repoRoot, "site");
const pagesWorkflowPath = path.join(repoRoot, ".github", "workflows", "pages.yml");

const BASE_PREFIX = "/NimBus";
const MIME_TYPES = {
  ".html": "text/html; charset=utf-8",
  ".css": "text/css; charset=utf-8",
  ".js": "text/javascript; charset=utf-8",
  ".svg": "image/svg+xml",
  ".png": "image/png",
  ".ico": "image/x-icon",
};

// Explicit list of existing site/ pages and assets retained at the switch.
const RETAINED_FROM_SITE = new Set([
  "platform.html",
  "features.html",
  "getting-started.html",
  "demo/index.html",
  "social-card.png",
]);

function collectPublishedDocIds(items, ids = new Set()) {
  for (const item of items) {
    if (typeof item === "string") {
      ids.add(item);
    } else if (item.type === "doc") {
      ids.add(item.id);
    } else if (item.type === "category") {
      if (item.link?.type === "doc") ids.add(item.link.id);
      collectPublishedDocIds(item.items, ids);
    }
  }
  return ids;
}

const PUBLISHED_DOC_IDS = collectPublishedDocIds(sidebars.docs);

let browser;
let server;
let origin;

async function exists(filePath) {
  try {
    await access(filePath);
    return true;
  } catch {
    return false;
  }
}

// Strict parser & validator for .github/workflows/pages.yml so site-next cannot leak into production.
export function assertPagesWorkflowSafe(workflow) {
  const lines = workflow.replace(/\r\n/g, "\n").split("\n");

  function extractPaths(triggerName) {
    const startIdx = lines.findIndex(l => l === `  ${triggerName}:`);
    assert.ok(startIdx !== -1, `${triggerName}: trigger block not found in pages.yml`);
    let inPaths = false;
    const paths = [];
    for (let i = startIdx + 1; i < lines.length; i++) {
      const line = lines[i];
      if (/^  \S/.test(line) || /^\S/.test(line)) break;
      if (/^\s*#/.test(line) || !line.trim()) continue;
      if (line === "    paths:") {
        inPaths = true;
        continue;
      }
      if (inPaths) {
        if (/^    \S/.test(line)) break;
        const m = line.match(/^      - ["']?([^"']+)["']?\s*$/);
        assert.ok(m, `unexpected path entry in ${triggerName}.paths: ${line}`);
        paths.push(m[1]);
      }
    }
    return paths;
  }

  const pushPaths = extractPaths("push");
  assert.deepEqual(
    pushPaths,
    [
      "site/**",
      "docs/**",
      "website/**",
      ".github/workflows/pages.yml",
      "!docs/plan/**",
      "!docs/spec/**",
    ],
    "on.push.paths must match the exact allowed production paths (no site-next or broadened globs)"
  );

  const prPaths = extractPaths("pull_request");
  assert.deepEqual(
    prPaths,
    [
      "site/**",
      "site-next/**",
      "docs/**",
      "website/**",
      ".github/workflows/pages.yml",
      "!docs/plan/**",
      "!docs/spec/**",
    ],
    "on.pull_request.paths must match the exact expected PR test paths"
  );

  // Extract jobs.build.steps as structured objects.
  const buildIdx = lines.findIndex(l => l === "  build:");
  const deployIdx = lines.findIndex(l => l === "  deploy:");
  assert.ok(buildIdx !== -1 && deployIdx !== -1 && buildIdx < deployIdx, "build and deploy jobs must exist");

  const stepsIdx = lines.findIndex((l, idx) => idx > buildIdx && idx < deployIdx && l === "    steps:");
  assert.ok(stepsIdx !== -1, "build.steps not found");

  const steps = [];
  let cur = null;
  let inRunBlock = false;
  let inWithBlock = false;

  for (let i = stepsIdx + 1; i < deployIdx; i++) {
    const line = lines[i];
    if (!line.trim() || /^\s*#/.test(line)) continue;
    if (/^      - /.test(line)) {
      cur = { header: line.slice(8).trim(), runLines: [], withMap: {}, ifExpr: null, uses: null, name: null };
      steps.push(cur);
      inRunBlock = false;
      inWithBlock = false;
      if (cur.header.startsWith("uses:")) cur.uses = cur.header.slice(5).trim();
      if (cur.header.startsWith("name:")) cur.name = cur.header.slice(5).trim();
      continue;
    }
    assert.ok(cur, `unexpected line before first step: ${line}`);

    if (inRunBlock && /^          /.test(line)) {
      cur.runLines.push(line.trim());
      continue;
    }
    if (inWithBlock && /^          /.test(line)) {
      const kv = line.trim().match(/^([^:]+):\s*(.*)$/);
      if (kv) cur.withMap[kv[1].trim()] = kv[2].trim().replace(/^["']|["']$/g, "");
      continue;
    }

    inRunBlock = false;
    inWithBlock = false;
    const trimmed = line.trim();
    if (trimmed === "run: |") {
      inRunBlock = true;
    } else if (trimmed.startsWith("run:")) {
      cur.runLines.push(trimmed.slice(4).trim());
    } else if (trimmed === "with:") {
      inWithBlock = true;
    } else if (trimmed.startsWith("if:")) {
      cur.ifExpr = trimmed.slice(3).trim();
    } else if (trimmed.startsWith("uses:")) {
      cur.uses = trimmed.slice(5).trim();
    } else if (trimmed.startsWith("name:")) {
      cur.name = trimmed.slice(5).trim();
    }
  }

  // No build step may copy or touch site-next.
  for (const step of steps) {
    const combined = [...step.runLines, ...Object.values(step.withMap)].join("\n");
    assert.equal(combined.includes("site-next"), false, `build step must not copy or reference site-next: ${step.name || step.uses}`);
  }

  // Exactly one step may write into _site, and its commands must match the exact allowlist.
  const siteWriters = steps.filter(step => step.runLines.some(cmd => /\b_site\b/.test(cmd) || /\bcp\b/.test(cmd)));
  assert.equal(siteWriters.length, 1, `expected exactly 1 assemble/copy step, found ${siteWriters.length}`);
  assert.deepEqual(
    siteWriters[0].runLines,
    ["mkdir _site", "cp -r site/. _site/", "cp -r website/build _site/docs"],
    "Assemble step must run only the exact allowed copy commands"
  );

  // Configure-pages and upload-pages-artifact must be excluded on PRs, and upload path must be exactly _site.
  const configureStep = steps.find(s => s.uses?.startsWith("actions/configure-pages"));
  assert.ok(configureStep, "actions/configure-pages step not found");
  assert.equal(configureStep.ifExpr, "github.event_name != 'pull_request'", "configure-pages must be skipped on PRs");

  const uploadSteps = steps.filter(s => s.uses?.startsWith("actions/upload-pages-artifact"));
  assert.equal(uploadSteps.length, 1, "expected exactly 1 upload-pages-artifact step");
  assert.equal(uploadSteps[0].ifExpr, "github.event_name != 'pull_request'", "upload-pages-artifact must be skipped on PRs");
  assert.equal(uploadSteps[0].withMap.path, "_site", "upload-pages-artifact path must be exactly _site");

  // Deploy job must be excluded on PRs.
  const deployLines = lines.slice(deployIdx + 1);
  const deployIf = deployLines.find(l => l.startsWith("    if:"))?.slice(7).trim();
  assert.equal(deployIf, "github.event_name != 'pull_request'", "deploy job must be skipped on PRs");
}

// Serve site-next/ mounted under /NimBus/, returning site-next/404.html with HTTP 404
// for unknown paths at any depth (matching GitHub Pages behaviour).
async function startServer() {
  server = http.createServer(async (req, res) => {
    const reqUrl = new URL(req.url, "http://127.0.0.1");
    let pathname = decodeURIComponent(reqUrl.pathname);

    if (pathname === BASE_PREFIX) {
      res.writeHead(302, { Location: `${BASE_PREFIX}/` });
      res.end();
      return;
    }

    if (pathname.startsWith(`${BASE_PREFIX}/`)) {
      const rel = pathname.slice(BASE_PREFIX.length + 1) || "index.html";
      const candidate = path.resolve(siteNextDir, rel);
      const isInside = candidate === siteNextDir || candidate.startsWith(`${siteNextDir}${path.sep}`);
      if (isInside && await exists(candidate)) {
        try {
          const body = await readFile(candidate);
          const ext = path.extname(candidate).toLowerCase();
          res.writeHead(200, { "Content-Type": MIME_TYPES[ext] ?? "application/octet-stream" });
          res.end(body);
          return;
        } catch {
          // Fall through to 404 if candidate is a directory without index.html
        }
      }
    }

    const notFoundPath = path.join(siteNextDir, "404.html");
    if (await exists(notFoundPath)) {
      const body = await readFile(notFoundPath);
      res.writeHead(404, { "Content-Type": "text/html; charset=utf-8" });
      res.end(body);
      return;
    }

    res.writeHead(404, { "Content-Type": "text/plain; charset=utf-8" });
    res.end("Not found");
  });

  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  const { port } = server.address();
  origin = `http://127.0.0.1:${port}`;
}

before(async () => {
  await startServer();
  browser = await chromium.launch();
});

after(async () => {
  await browser?.close();
  await new Promise(resolve => server?.close(resolve));
});

async function openPage(t, urlPath, options = {}) {
  const { allowNotFound = false, initScript = null, ...contextOptions } = options;
  const page = await browser.newPage(contextOptions);
  t.after(() => page.close());

  if (initScript) {
    await page.addInitScript(initScript);
  }

  const externalRequests = [];
  const failedAssets = [];

  await page.route("**/*", route => {
    const reqUrl = new URL(route.request().url());
    if (reqUrl.origin !== origin && reqUrl.protocol !== "data:") {
      externalRequests.push(reqUrl.href);
      return route.abort();
    }
    return route.continue();
  });

  page.on("response", response => {
    const reqUrl = new URL(response.url());
    if (response.status() >= 400 && !(allowNotFound && reqUrl.pathname === urlPath)) {
      failedAssets.push(`${response.status()} ${reqUrl.pathname}`);
    }
  });

  const response = await page.goto(`${origin}${urlPath}`);
  page.setDefaultTimeout(3000);
  return { page, response, externalRequests, failedAssets };
}

test("pages.yml keeps site-next unpublished while testing it on pull requests", async () => {
  const workflow = await readFile(pagesWorkflowPath, "utf8");
  assertPagesWorkflowSafe(workflow);
});

test("site-next README is concise and documents local preview and removal at switch", async () => {
  const readme = await readFile(path.join(siteNextDir, "README.md"), "utf8");
  const lines = readme.trimEnd().split(/\r?\n/);
  assert.ok(lines.length <= 14, `README should be ~10 lines, got ${lines.length}`);
  assert.match(readme, /\/NimBus\//, "README should show local preview with the /NimBus/ prefix");
  assert.match(readme, /switch/i, "README should explain that site-next disappears with the switch");
});

test("CSS has no unused tokens, scopes syntax selectors, uses system fonts, and keeps old-browser fallbacks", async t => {
  for (const [urlPath, allowNotFound] of [
    [`${BASE_PREFIX}/`, false],
    [`${BASE_PREFIX}/missing/nested/page`, true],
  ]) {
    const { externalRequests, failedAssets } = await openPage(t, urlPath, { allowNotFound });
    assert.deepEqual(externalRequests, [], `${urlPath} must not request external hosts`);
    assert.deepEqual(failedAssets, [], `${urlPath} must not have broken local assets`);
  }

  const tokensCss = await readFile(path.join(siteNextDir, "css", "tokens.css"), "utf8");
  const baseCss = await readFile(path.join(siteNextDir, "css", "base.css"), "utf8");
  for (const css of [tokensCss, baseCss]) {
    assert.equal(/@font-face/i.test(css), false, "CSS must not load custom web fonts");
    assert.equal(/https?:\/\//i.test(css), false, "CSS must not reference external URLs");
  }

  // Plain fallback for old browsers + currentColor focus fallback.
  assert.match(tokensCss, /html\s*\{[^}]*background:\s*#f4f2ea/i, "tokens.css must declare a plain light ground fallback");
  assert.match(tokensCss, /html\s*\{[^}]*color:\s*#1a1814/i, "tokens.css must declare a plain dark ink fallback");
  assert.match(baseCss, /var\(--focus-ring,\s*currentColor\)/, "focus outline must fall back to currentColor without light-dark()");

  // No global overflow-x clipping on body.
  assert.equal(/body\s*\{[^}]*overflow-x\s*:\s*(clip|hidden)/i.test(baseCss), false, "body must not globally clip overflow-x");

  // Every token declared in tokens.css must be used in tokens.css or base.css.
  const declared = [...tokensCss.matchAll(/(--[a-z0-9-]+)\s*:/gi)].map(m => m[1]);
  const combined = `${tokensCss}\n${baseCss}`;
  const unused = declared.filter(name => !combined.includes(`var(${name}`));
  assert.deepEqual(unused, [], `unused CSS tokens in tokens.css: ${unused.join(", ")}`);

  // Syntax highlight selectors must be scoped under .code-panel.
  for (const cls of ["kw", "ty", "st", "cm"]) {
    assert.equal(new RegExp(`(^|\\n)\\.${cls}\\s*\\{`).test(baseCss), false, `.${cls} must be scoped to .code-panel`);
    assert.match(baseCss, new RegExp(`\\.code-panel\\s+\\.${cls}\\s*\\{`), `.code-panel .${cls} must be defined`);
  }

  // Code inside <pre><code> must use --font-mono (not UA generic monospace).
  const { page } = await openPage(t, `${BASE_PREFIX}/`);
  const fonts = await page.evaluate(() => ({
    inlineCode: getComputedStyle(document.querySelector(".inline-code")).fontFamily,
    preCode: getComputedStyle(document.querySelector(".code-panel pre code")).fontFamily,
  }));
  assert.equal(fonts.preCode, fonts.inlineCode, "<pre><code> must inherit --font-mono rather than UA generic monospace");
  assert.notEqual(fonts.preCode, "monospace");

  // Code panel <pre> is a named scrollable region and uses an inset focus outline.
  const preInfo = await page.evaluate(() => {
    const pre = document.querySelector(".code-panel pre");
    pre.focus();
    const labelledBy = pre.getAttribute("aria-labelledby");
    const heading = labelledBy ? document.getElementById(labelledBy)?.textContent?.trim() : "";
    return {
      role: pre.getAttribute("role"),
      heading,
      outlineOffset: getComputedStyle(pre).outlineOffset,
    };
  });
  assert.equal(preInfo.role, "region");
  assert.ok(preInfo.heading && preInfo.heading.length > 0, "code <pre> region must be named by its heading");
  assert.equal(preInfo.outlineOffset, "-2px", "focused <pre> must use an inset outline so the panel does not clip it");
});

test("theme switch stays hidden when light-dark() is unsupported", async t => {
  const { page } = await openPage(t, `${BASE_PREFIX}/`, {
    initScript: () => {
      const orig = CSS.supports.bind(CSS);
      CSS.supports = (prop, val) => {
        if (String(prop).includes("light-dark") || String(val).includes("light-dark")) return false;
        return orig(prop, val);
      };
    },
  });
  assert.equal(await page.locator("#themeToggle").isVisible(), false, "theme toggle must stay hidden when light-dark() is unsupported");
});

for (const jsEnabled of [true, false]) {
  test(`no sideways scrolling or clipped descendants at 320, 390, 768 and 1440px (js=${jsEnabled})`, async t => {
    for (const [urlPath, allowNotFound] of [
      [`${BASE_PREFIX}/`, false],
      [`${BASE_PREFIX}/missing/nested/page`, true],
    ]) {
      const { page, response } = await openPage(t, urlPath, {
        allowNotFound,
        viewport: { width: 1440, height: 900 },
        javaScriptEnabled: jsEnabled,
      });
      assert.equal(response.status(), allowNotFound ? 404 : 200);
      assert.ok(await page.locator("main").isVisible(), `${urlPath} must render <main>`);
      for (const width of [320, 390, 768, 1440]) {
        await page.setViewportSize({ width, height: 900 });
        const check = await page.evaluate(() => {
          const vw = window.innerWidth;
          const clipped = [];
          for (const el of document.querySelectorAll("body *")) {
            if (el.closest(".skip-link") && document.activeElement !== el.closest(".skip-link")) continue;
            if (el.closest("pre, .scroll-x") && !el.matches("pre, .scroll-x")) continue;
            const style = getComputedStyle(el);
            if (style.display === "none" || style.visibility === "hidden") continue;
            const rect = el.getBoundingClientRect();
            if (rect.width === 0 || rect.height === 0) continue;
            if (rect.right > vw + 0.5 || rect.left < -0.5) {
              clipped.push({ tag: el.tagName.toLowerCase(), cls: el.className, left: Math.round(rect.left), right: Math.round(rect.right), vw });
            }
          }
          return { scrollWidth: document.documentElement.scrollWidth, innerWidth: vw, clipped };
        });
        assert.ok(
          check.scrollWidth <= check.innerWidth,
          `${urlPath} overflowed at ${width}px (js=${jsEnabled}): ${check.scrollWidth} > ${check.innerWidth}`
        );
        assert.deepEqual(check.clipped, [], `${urlPath} had elements extending past ${width}px (js=${jsEnabled})`);
      }
    }
  });
}

// Compute WCAG 2.1 contrast for every visible text-bearing element and focus indicator in a theme.
async function checkContrast(page, label, focusSelectors = []) {
  const result = await page.evaluate(selectors => {
    function parseColor(str) {
      if (!str || str === "transparent") return { r: 0, g: 0, b: 0, a: 0 };
      const m = str.match(/rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:[,/\s]+([\d.]+))?\s*\)/i);
      if (!m) return null;
      return { r: Number(m[1]), g: Number(m[2]), b: Number(m[3]), a: m[4] === undefined ? 1 : Number(m[4]) };
    }

    function composite(fg, bg) {
      const a = fg.a + bg.a * (1 - fg.a);
      if (a === 0) return { r: 0, g: 0, b: 0, a: 0 };
      return {
        r: (fg.r * fg.a + bg.r * bg.a * (1 - fg.a)) / a,
        g: (fg.g * fg.a + bg.g * bg.a * (1 - fg.a)) / a,
        b: (fg.b * fg.a + bg.b * bg.a * (1 - fg.a)) / a,
        a,
      };
    }

    function effectiveBackground(el) {
      const chain = [];
      let cur = el;
      while (cur) {
        const raw = getComputedStyle(cur).backgroundColor;
        const bg = parseColor(raw);
        if (!bg) return { error: `unparsed backgroundColor: ${raw}` };
        if (bg.a > 0) chain.push(bg);
        cur = cur.parentElement;
      }
      let resultColor = { r: 255, g: 255, b: 255, a: 1 };
      for (let i = chain.length - 1; i >= 0; i--) {
        resultColor = composite(chain[i], resultColor);
      }
      return resultColor;
    }

    function luminance({ r, g, b }) {
      const lin = [r, g, b].map(v => {
        const s = v / 255;
        return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
      });
      return 0.2126 * lin[0] + 0.7152 * lin[1] + 0.0722 * lin[2];
    }

    function ratio(fg, bg) {
      const l1 = luminance(fg);
      const l2 = luminance(bg);
      return (Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05);
    }

    const bad = [];
    const seen = new Set();
    let measuredCount = 0;

    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    let node;
    while ((node = walker.nextNode())) {
      if (!node.nodeValue || !node.nodeValue.trim()) continue;
      const el = node.parentElement;
      if (!el || seen.has(el)) continue;
      seen.add(el);

      const style = getComputedStyle(el);
      if (style.display === "none" || style.visibility === "hidden" || Number(style.opacity) === 0) continue;
      if (el.closest(".skip-link") && document.activeElement !== el.closest(".skip-link")) continue;
      if (el.getAttribute("aria-hidden") === "true" && el.classList.contains("brand-dot")) continue;
      const rect = el.getBoundingClientRect();
      if (rect.width === 0 || rect.height === 0) continue;

      const fgRaw = parseColor(style.color);
      const bg = effectiveBackground(el);
      if (!fgRaw || bg.error) {
        bad.push({ tag: el.tagName.toLowerCase(), cls: el.className, error: bg.error || `unparsed color: ${style.color}` });
        continue;
      }

      measuredCount++;
      const fg = fgRaw.a < 1 ? composite(fgRaw, bg) : fgRaw;
      const fontSize = parseFloat(style.fontSize);
      const fontWeight = parseInt(style.fontWeight, 10) || 400;
      const isLarge = fontSize >= 24 || (fontSize >= 18.66 && fontWeight >= 700);
      const threshold = isLarge ? 3.0 : 4.5;
      const cr = ratio(fg, bg);
      if (cr < threshold) {
        bad.push({
          tag: el.tagName.toLowerCase(),
          cls: el.className,
          text: el.textContent.trim().slice(0, 40),
          fg: style.color,
          bg: `rgb(${Math.round(bg.r)}, ${Math.round(bg.g)}, ${Math.round(bg.b)})`,
          ratio: Number(cr.toFixed(2)),
          threshold,
        });
      }
    }

    // Check focus ring non-text contrast (>= 3.0:1 against adjacent parent background).
    let focusMeasured = 0;
    const focusColorRaw = getComputedStyle(document.documentElement).getPropertyValue("--focus-ring").trim();
    for (const sel of selectors) {
      const el = document.querySelector(sel);
      if (!el) continue;
      const probe = document.createElement("span");
      probe.style.color = focusColorRaw ? "var(--focus-ring)" : "currentColor";
      el.parentElement.appendChild(probe);
      const ringColor = parseColor(getComputedStyle(probe).color);
      probe.remove();
      const parentBg = effectiveBackground(el.parentElement);
      if (!ringColor || parentBg.error) {
        bad.push({ sel, error: parentBg.error || `unparsed focus colour: ${focusColorRaw}` });
        continue;
      }
      focusMeasured++;
      const cr = ratio(ringColor, parentBg);
      if (cr < 3.0) {
        bad.push({
          sel,
          kind: "focus-ring",
          fg: `rgb(${ringColor.r}, ${ringColor.g}, ${ringColor.b})`,
          bg: `rgb(${Math.round(parentBg.r)}, ${Math.round(parentBg.g)}, ${Math.round(parentBg.b)})`,
          ratio: Number(cr.toFixed(2)),
          threshold: 3.0,
        });
      }
    }

    return { measuredCount, focusMeasured, bad };
  }, focusSelectors);

  assert.ok(result.measuredCount >= 10, `${label}: expected at least 10 measured text elements, got ${result.measuredCount}`);
  assert.equal(result.focusMeasured, focusSelectors.length, `${label}: all focus indicators must be measured`);
  assert.deepEqual(result.bad, [], `${label}: WCAG AA contrast failures`);
}

for (const colorScheme of ["dark", "light"]) {
  test(`every text, state mark, and focus indicator passes computed WCAG AA in ${colorScheme} theme`, async t => {
    const { page } = await openPage(t, `${BASE_PREFIX}/`, { colorScheme, viewport: { width: 1280, height: 900 } });

    for (const state of ["moving", "deferred", "failed", "completed"]) {
      const mark = page.locator(`.state-mark[data-state="${state}"]`);
      assert.ok(await mark.isVisible(), `state mark ${state} must be visible`);
    }

    await checkContrast(page, `index (${colorScheme})`, [".nav-links a", "#themeToggle", ".btn-primary", ".btn-secondary"]);

    await page.locator(".skip-link").focus();
    await checkContrast(page, `index focused skip-link (${colorScheme})`);

    const { page: page404 } = await openPage(t, `${BASE_PREFIX}/missing/nested/page`, {
      allowNotFound: true,
      colorScheme,
      viewport: { width: 1280, height: 900 },
    });
    await checkContrast(page404, `404 (${colorScheme})`, [".nav-links a", "#themeToggle", ".btn-primary"]);
  });
}

test("theme follows system without JS, initializes before CSS, persists both overrides, and can return to system", async t => {
  // Without JavaScript: system decides and the toggle button stays hidden.
  for (const [colorScheme, expectedBg] of [
    ["dark", "rgb(15, 14, 11)"],
    ["light", "rgb(244, 242, 234)"],
  ]) {
    const { page } = await openPage(t, `${BASE_PREFIX}/`, { colorScheme, javaScriptEnabled: false });
    const bg = await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor);
    assert.equal(bg, expectedBg, `no-JS ${colorScheme} background`);
    assert.equal(await page.locator("#themeToggle").isVisible(), false, "theme toggle stays hidden without JS");
    assert.ok(await page.locator("main h1").isVisible(), "main content is readable without JS");
    assert.ok(await page.locator(".code-panel pre").isVisible(), "code block is readable without JS");
  }

  // Verify both directions of override: dark->light->system AND light->dark->system.
  for (const scenario of [
    {
      system: "dark",
      override: "light",
      overrideBg: "rgb(244, 242, 234)",
      initialLabel: "Switch to light theme",
      overrideLabel: "Switch to dark theme",
      changedSystem: "light",
      changedSystemBg: "rgb(244, 242, 234)",
    },
    {
      system: "light",
      override: "dark",
      overrideBg: "rgb(15, 14, 11)",
      initialLabel: "Switch to dark theme",
      overrideLabel: "Switch to light theme",
      changedSystem: "dark",
      changedSystemBg: "rgb(15, 14, 11)",
    },
  ]) {
    const { page } = await openPage(t, `${BASE_PREFIX}/`, { colorScheme: scenario.system });
    const toggle = page.locator("#themeToggle");
    assert.ok(await toggle.isVisible());
    assert.equal(await toggle.getAttribute("aria-label"), scenario.initialLabel);
    assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), null);
    assert.equal(await page.evaluate(() => localStorage.getItem("nimbus-theme")), null);

    // Confirm synchronous theme-init.js precedes the first stylesheet in <head>.
    const initBeforeCss = await page.evaluate(() => {
      const children = [...document.head.children];
      const initIdx = children.findIndex(
        el => el.tagName === "SCRIPT" && el.getAttribute("src")?.endsWith("theme-init.js") && !el.defer && !el.async
      );
      const cssIdx = children.findIndex(el => el.tagName === "LINK" && el.getAttribute("rel") === "stylesheet");
      return initIdx !== -1 && cssIdx !== -1 && initIdx < cssIdx;
    });
    assert.ok(initBeforeCss, "synchronous theme-init.js must precede stylesheets in <head>");

    // Switch to override and verify storage, accessible name, and persistence across reload.
    await toggle.click();
    assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), scenario.override);
    assert.equal(await page.evaluate(() => localStorage.getItem("nimbus-theme")), scenario.override);
    assert.equal(await toggle.getAttribute("aria-label"), scenario.overrideLabel);
    assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), scenario.overrideBg);

    await page.reload();
    assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), scenario.override);
    assert.equal(await toggle.getAttribute("aria-label"), scenario.overrideLabel);
    assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), scenario.overrideBg);

    // Switch back to system theme -> clears stored override so system decides again.
    await toggle.click();
    assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), null);
    assert.equal(await page.evaluate(() => localStorage.getItem("nimbus-theme")), null);
    assert.equal(await toggle.getAttribute("aria-label"), scenario.initialLabel);

    // Changing OS preference now automatically updates the page and toggle label.
    await page.emulateMedia({ colorScheme: scenario.changedSystem });
    await page.waitForFunction(
      expected => document.getElementById("themeToggle")?.getAttribute("aria-label") === expected,
      scenario.overrideLabel
    );
    assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), scenario.changedSystemBg);
    assert.equal(await toggle.getAttribute("aria-label"), scenario.overrideLabel);
  }
});

test("keyboard navigation reaches skip link, enters main content, reaches nav links, and operates theme switch", async t => {
  const { page } = await openPage(t, `${BASE_PREFIX}/`, { colorScheme: "dark" });

  await page.keyboard.press("Tab");
  const skip = page.locator(".skip-link");
  assert.ok(await skip.evaluate(el => el === document.activeElement), "first Tab focuses skip link");
  const skipBox = await skip.boundingBox();
  assert.ok(skipBox && skipBox.y >= 0, "focused skip link moves into view");

  // Activate Skip link and confirm Tab enters main content directly.
  await page.keyboard.press("Enter");
  assert.equal(new URL(page.url()).hash, "#main");
  await page.keyboard.press("Tab");
  const inMain = await page.evaluate(() => Boolean(document.activeElement?.closest("main")));
  assert.ok(inMain, "Tab after activating Skip link must enter <main> content");

  // Reload to verify Tab order through nav links and theme toggle.
  await page.goto(`${origin}${BASE_PREFIX}/`);
  await page.keyboard.press("Tab");
  let reachedToggle = false;
  const focusedNavLinks = [];
  for (let i = 0; i < 15; i++) {
    await page.keyboard.press("Tab");
    const active = await page.evaluate(() => {
      const el = document.activeElement;
      return { id: el?.id || "", tag: el?.tagName, text: el?.textContent?.trim() || "", inNav: Boolean(el?.closest("nav")) };
    });
    if (active.inNav && active.tag === "A") focusedNavLinks.push(active.text);
    if (active.id === "themeToggle") {
      reachedToggle = true;
      break;
    }
  }
  assert.ok(focusedNavLinks.length >= 5, `expected nav links reachable via Tab, got ${focusedNavLinks.join(", ")}`);
  assert.ok(reachedToggle, "theme toggle must be reachable via Tab");

  await page.keyboard.press("Enter");
  assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), "light");
  assert.equal(await page.locator("#themeToggle").getAttribute("aria-label"), "Switch to dark theme");
  await page.keyboard.press("Space");
  assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), null);
  assert.equal(await page.locator("#themeToggle").getAttribute("aria-label"), "Switch to light theme");
});

test("reduced motion disables smooth scrolling and transitions", async t => {
  const { page } = await openPage(t, `${BASE_PREFIX}/`, { reducedMotion: "reduce" });
  const metrics = await page.evaluate(() => ({
    scrollBehavior: getComputedStyle(document.documentElement).scrollBehavior,
    btnTransition: parseFloat(getComputedStyle(document.querySelector(".btn")).transitionDuration),
    toggleTransition: parseFloat(getComputedStyle(document.querySelector("#themeToggle")).transitionDuration),
  }));
  assert.equal(metrics.scrollBehavior, "auto");
  assert.ok(metrics.btnTransition <= 0.001, `expected reduced transition on .btn, got ${metrics.btnTransition}s`);
  assert.ok(metrics.toggleTransition <= 0.001, `expected reduced transition on #themeToggle, got ${metrics.toggleTransition}s`);
});

test("404.html works two levels deep under /NimBus/ with absolute styles, script, and links", async t => {
  const { page, response, externalRequests, failedAssets } = await openPage(t, `${BASE_PREFIX}/missing/nested/page`, {
    allowNotFound: true,
    colorScheme: "dark",
  });
  assert.equal(response.status(), 404);
  assert.deepEqual(externalRequests, []);
  assert.deepEqual(failedAssets, [], "all CSS/JS/icon assets on 404 must load with 200");

  assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), "rgb(15, 14, 11)");
  assert.ok(await page.locator("#themeToggle").isVisible(), "theme toggle works on deep 404");

  const check404 = await page.evaluate(() => {
    const robots = document.querySelector('meta[name="robots"]')?.getAttribute("content");
    const canonical = document.querySelector('link[rel="canonical"]');
    const localHrefs = [
      ...[...document.querySelectorAll("link[href]")].map(el => el.getAttribute("href")),
      ...[...document.querySelectorAll("script[src]")].map(el => el.getAttribute("src")),
      ...[...document.querySelectorAll("a[href]")].map(el => el.getAttribute("href")),
    ].filter(h => h && !h.startsWith("https://") && !h.startsWith("#"));
    return { robots, hasCanonical: Boolean(canonical), localHrefs };
  });
  assert.equal(check404.robots, "noindex");
  assert.equal(check404.hasCanonical, false, "404 should not declare a canonical URL");
  assert.ok(check404.localHrefs.length >= 8);
  for (const href of check404.localHrefs) {
    assert.ok(href.startsWith(`${BASE_PREFIX}/`), `404 local URL must start with /NimBus/: ${href}`);
  }
});

test("header and footer match in links and computed style across index and 404", async t => {
  async function snapshotChrome(urlPath, allowNotFound) {
    const { page } = await openPage(t, urlPath, { allowNotFound, colorScheme: "dark" });
    const links = await page.evaluate(() => ({
      nav: [...document.querySelectorAll("nav.site-nav a")].map(a => `${a.textContent.trim()} -> ${a.href}`),
      footer: [...document.querySelectorAll("footer.site-footer a")].map(a => `${a.textContent.trim()} -> ${a.href}`),
    }));
    const looks = {};
    for (const width of [320, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      looks[`${width}px`] = await page.evaluate(() => {
        const read = (sel, props) => {
          const el = document.querySelector(sel);
          const s = getComputedStyle(el);
          return props.map(p => `${sel} ${p}: ${s[p]}`);
        };
        return [
          ...read("nav.site-nav", ["backgroundColor", "borderBottomColor"]),
          ...read(".brand", ["fontSize", "fontWeight", "color"]),
          ...read(".nav-links", ["flexWrap", "order"]),
          ...read(".nav-links a", ["fontSize", "fontWeight", "color"]),
          ...read("footer.site-footer", ["backgroundColor", "borderTopColor", "fontSize", "color"]),
        ];
      });
    }
    return { links, looks };
  }

  const indexChrome = await snapshotChrome(`${BASE_PREFIX}/`, false);
  const notFoundChrome = await snapshotChrome(`${BASE_PREFIX}/missing/nested/page`, true);
  assert.deepEqual(notFoundChrome.links, indexChrome.links, "header and footer links must match");
  assert.deepEqual(notFoundChrome.looks, indexChrome.looks, "header and footer styling must match");
});

test("metadata, canonical, sharing tags, claims-aligned sample text, and every link target exist", async t => {
  const { page } = await openPage(t, `${BASE_PREFIX}/`);
  const meta = await page.evaluate(() => {
    const get = sel => document.querySelector(sel)?.getAttribute("content") ?? document.querySelector(sel)?.getAttribute("href");
    return {
      title: document.title,
      description: get('meta[name="description"]'),
      canonical: get('link[rel="canonical"]'),
      ogType: get('meta[property="og:type"]'),
      ogSiteName: get('meta[property="og:site_name"]'),
      ogTitle: get('meta[property="og:title"]'),
      ogDescription: get('meta[property="og:description"]'),
      ogUrl: get('meta[property="og:url"]'),
      ogImage: get('meta[property="og:image"]'),
      twitterCard: get('meta[name="twitter:card"]'),
      mainText: document.querySelector("main").innerText,
      codeText: document.querySelector(".code-panel pre").innerText,
    };
  });

  assert.ok(meta.title.includes("NimBus"), "title must mention NimBus");
  assert.ok(meta.description && meta.description.length > 40, "description must be present");
  assert.equal(meta.canonical, "https://context-and-oss.github.io/NimBus/");
  assert.equal(meta.ogType, "website");
  assert.equal(meta.ogSiteName, "NimBus");
  assert.ok(meta.ogTitle);
  assert.ok(meta.ogDescription);
  assert.equal(meta.ogUrl, "https://context-and-oss.github.io/NimBus/");
  assert.equal(meta.ogImage, "https://context-and-oss.github.io/NimBus/social-card.png");
  assert.equal(meta.twitterCard, "summary_large_image");
  assert.ok(RETAINED_FROM_SITE.has("social-card.png") && await exists(path.join(siteDir, "social-card.png")));

  // Claims-aligned copy and valid SDK handler marker in the sample excerpt.
  assert.match(meta.mainText, /inspired by the WebApp/i, "state palette must be described as inspired by the WebApp");
  assert.match(meta.mainText, /waiting for earlier work in its session to finish or be skipped/i, "Deferred copy must match v5.15.1 behaviour");
  assert.match(meta.codeText, /using NimBus\.SDK\.Extensions;/, "Program.cs excerpt must import NimBus.SDK.Extensions");
  assert.match(meta.codeText, /AddHandlersFromAssemblyContaining<AccountCreatedHandler>/, "subscriber excerpt must scan the handler marker");

  // Verify every internal link resolves to site-next/, an explicitly retained site/ asset, or a published docs route.
  for (const [urlPath, allowNotFound] of [
    [`${BASE_PREFIX}/`, false],
    [`${BASE_PREFIX}/missing/nested/page`, true],
  ]) {
    const { page: p } = await openPage(t, urlPath, { allowNotFound });
    const links = await p.evaluate(() =>
      [...document.querySelectorAll("a[href]")].map(a => ({
        raw: a.getAttribute("href"),
        resolved: a.href,
      }))
    );

    for (const { raw, resolved } of links) {
      if (raw.startsWith("#")) {
        const id = raw.slice(1);
        assert.ok(await p.locator(`[id="${id}"]`).count(), `${urlPath}: missing anchor target ${raw}`);
        continue;
      }
      const target = new URL(resolved);
      if (target.origin !== origin) {
        assert.ok(target.hostname === "github.com", `${urlPath}: unexpected external link host ${target.href}`);
        continue;
      }
      assert.ok(target.pathname.startsWith(`${BASE_PREFIX}/`), `${urlPath}: local link outside /NimBus/: ${raw}`);
      const rel = target.pathname.slice(BASE_PREFIX.length + 1);
      if (rel === "" || rel === "index.html") {
        assert.ok(await exists(path.join(siteNextDir, "index.html")));
      } else if (rel === "docs/") {
        assert.ok(PUBLISHED_DOC_IDS.has("README"), "docs portal root must be published");
      } else if (rel.startsWith("docs/")) {
        const docSlug = rel.slice("docs/".length).replace(/\/$/, "");
        assert.ok(PUBLISHED_DOC_IDS.has(docSlug), `${urlPath}: doc route not published in website/sidebars.js: ${raw}`);
      } else {
        const cleanRel = rel.endsWith("/") ? `${rel}index.html` : rel;
        const inSiteNext = await exists(path.join(siteNextDir, cleanRel));
        const inRetainedSite = RETAINED_FROM_SITE.has(cleanRel) && await exists(path.join(siteDir, cleanRel));
        assert.ok(inSiteNext || inRetainedSite, `${urlPath}: link target must exist in site-next/ or RETAINED_FROM_SITE: ${raw}`);
      }
    }
  }
});

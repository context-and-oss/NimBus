// From website/ after npm ci and npx playwright install chromium.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import { access, mkdir, mkdtemp, readdir, readFile, rm, symlink, writeFile } from "node:fs/promises";
import { createRequire } from "node:module";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

const require = createRequire(import.meta.url);
const sidebars = require("../sidebars.js");

const repoRoot = fileURLToPath(new URL("../../", import.meta.url));
const siteDir = path.join(repoRoot, "site");
const pagesWorkflowPath = path.join(repoRoot, ".github", "workflows", "pages.yml");

const BASE_PREFIX = "/NimBus";
const STAGE_MARKER = '<meta name="nimbus-stage" content="unpublished" />';
const EXPECTED_OG_IMAGE_ALT =
  "NimBus — One message fails. The rest can keep moving. Track messages and recover failed work in order from one web console.";
const MIME_TYPES = {
  ".html": "text/html; charset=utf-8",
  ".css": "text/css; charset=utf-8",
  ".js": "text/javascript; charset=utf-8",
  ".svg": "image/svg+xml",
  ".png": "image/png",
  ".webp": "image/webp",
  ".ico": "image/x-icon",
};

function collectSidebarDocIds(items, ids = new Set()) {
  for (const item of items) {
    if (typeof item === "string") ids.add(item);
    else if (item.type === "doc") ids.add(item.id);
    else if (item.type === "category") {
      if (item.link?.type === "doc") ids.add(item.link.id);
      collectSidebarDocIds(item.items, ids);
    }
  }
  return ids;
}

const SIDEBAR_DOC_IDS = collectSidebarDocIds(sidebars.docs);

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

async function listFilesWithExt(dir, ext) {
  const out = [];
  for (const entry of await readdir(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) out.push(...(await listFilesWithExt(full, ext)));
    else if (entry.name.endsWith(ext)) out.push(full);
  }
  return out;
}

function findBash() {
  if (process.platform !== "win32") return "bash";
  const gitExec = execFileSync("git", ["--exec-path"], { encoding: "utf8" }).trim();
  return path.resolve(gitExec, "../../..", "bin", "bash.exe");
}

function extractVerifyScript(workflow) {
  const lines = workflow.replace(/\r\n/g, "\n").split("\n");
  const stepIdx = lines.findIndex(l => l.trim() === "- name: Verify _site has no unpublished stage content");
  assert.ok(stepIdx !== -1, "Verify _site has no unpublished stage content step not found in pages.yml");
  const runIdx = lines.findIndex((l, i) => i > stepIdx && l.trim() === "run: |");
  assert.ok(runIdx !== -1, "Verify step must have a run: | block");
  const scriptLines = [];
  for (let i = runIdx + 1; i < lines.length; i++) {
    if (/^          /.test(lines[i])) scriptLines.push(lines[i].slice(10));
    else break;
  }
  assert.ok(scriptLines.length > 0, "Verify step script is empty");
  return { stepIdx, endIdx: runIdx + scriptLines.length, script: scriptLines.join("\n") };
}

// Serve site/ mounted under /NimBus/, returning site/404.html with HTTP 404
// for unknown paths at any depth (matching GitHub Pages behaviour).
async function startServer() {
  server = http.createServer(async (req, res) => {
    const pathname = decodeURIComponent(new URL(req.url, "http://127.0.0.1").pathname);
    if (pathname === BASE_PREFIX) {
      res.writeHead(302, { Location: `${BASE_PREFIX}/` });
      res.end();
      return;
    }
    if (pathname.startsWith(`${BASE_PREFIX}/`)) {
      const rel = pathname.slice(BASE_PREFIX.length + 1) || "index.html";
      const candidate = path.resolve(siteDir, rel);
      if ((candidate === siteDir || candidate.startsWith(`${siteDir}${path.sep}`)) && await exists(candidate)) {
        try {
          const body = await readFile(candidate);
          res.writeHead(200, { "Content-Type": MIME_TYPES[path.extname(candidate).toLowerCase()] ?? "application/octet-stream" });
          res.end(body);
          return;
        } catch {
          // Directory without index.html falls through to 404.
        }
      }
    }
    const notFound = path.join(siteDir, "404.html");
    const body = (await exists(notFound)) ? await readFile(notFound) : "Not found";
    res.writeHead(404, { "Content-Type": "text/html; charset=utf-8" });
    res.end(body);
  });
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  origin = `http://127.0.0.1:${server.address().port}`;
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
  if (initScript) await page.addInitScript(initScript);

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

const nextFrame = page => page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => resolve())));

test("no HTML page under site carries the unpublished stage marker and staging or retired files are gone", async () => {
  const htmlFiles = await listFilesWithExt(siteDir, ".html");
  assert.ok(htmlFiles.length >= 7, `expected published pages under site/, found ${htmlFiles.length}`);
  for (const file of htmlFiles) {
    const content = await readFile(file, "utf8");
    assert.equal(content.includes("nimbus-stage"), false, `${path.relative(repoRoot, file)} must not carry nimbus-stage`);
    assert.equal(
      /href=["'][^"']*parts\.html/i.test(content),
      false,
      `${path.relative(repoRoot, file)} must not link to parts.html`
    );
  }
  for (const retired of [
    "site-next",
    "site/parts.html",
    "site/home.css",
    "site/home.js",
    "site/network.svg",
    "site/screenshots/event details.png",
  ]) {
    assert.equal(await exists(path.join(repoRoot, retired)), false, `${retired} must be removed`);
  }
  assert.equal(await exists(path.join(siteDir, "overview.css")), true, "site/overview.css must stay for legacy pages");
});

test("pages.yml deploys site, tests assembled _site, and rejects unpublished stage content before upload", async t => {
  const workflow = await readFile(pagesWorkflowPath, "utf8");
  const lines = workflow.replace(/\r\n/g, "\n").split("\n");

  // Push paths stay exact (no site-next or broadened glob such as site*/).
  const pushBlock = workflow.match(/  push:\r?\n[\s\S]*?(?=\r?\n  pull_request:)/)?.[0] ?? "";
  const pushPaths = [...pushBlock.matchAll(/^      - ["']?([^"'\r\n]+)["']?\s*$/gm)].map(m => m[1]);
  assert.deepEqual(
    pushPaths,
    ["site/**", "docs/**", "website/**", ".github/workflows/pages.yml", "!docs/plan/**", "!docs/spec/**"],
    "on.push.paths must match the exact allowed production paths"
  );

  // Pull request paths no longer include site-next/**.
  const prBlock = workflow.match(/  pull_request:\r?\n[\s\S]*?(?=\r?\n  workflow_dispatch:)/)?.[0] ?? "";
  const prPaths = [...prBlock.matchAll(/^      - ["']?([^"'\r\n]+)["']?\s*$/gm)].map(m => m[1]);
  assert.equal(prPaths.includes("site-next/**"), false, "on.pull_request.paths must not include site-next/**");
  assert.ok(prPaths.includes("site/**"), "on.pull_request.paths must include site/**");

  // Assemble -> Test assembled site -> Verify guard -> configure-pages -> upload-pages-artifact.
  const assembleIdx = lines.findIndex(l => l.trim() === "- name: Assemble the site");
  const assembledTestIdx = lines.findIndex(l => l.trim() === "- name: Test the assembled site");
  const { stepIdx, endIdx, script } = extractVerifyScript(workflow);
  assert.ok(assembleIdx !== -1 && assembledTestIdx > assembleIdx && stepIdx > assembledTestIdx, "assembled site test must run after Assemble and before Verify");

  const uploadMatches = [...workflow.matchAll(/uses:\s*actions\/upload-pages-artifact@\S+/g)];
  assert.equal(uploadMatches.length, 1, "expected exactly one upload-pages-artifact step");
  const uploadIdx = lines.findIndex(l => l.includes("actions/upload-pages-artifact@"));
  assert.ok(endIdx < uploadIdx, "Verify step must run before upload-pages-artifact");

  // Only configure-pages and upload-pages-artifact may follow the Verify step in build.
  const deployStart = lines.findIndex((l, i) => i > uploadIdx && /^  deploy:/.test(l));
  const afterVerifySteps = lines
    .slice(endIdx + 1, deployStart)
    .filter(l => /^      - /.test(l))
    .map(l => l.slice(8).trim());
  assert.equal(afterVerifySteps.length, 2, `only configure-pages and upload-pages-artifact may follow Verify, found: ${afterVerifySteps.join(", ")}`);
  assert.match(afterVerifySteps[0], /^uses:\s*actions\/configure-pages@/);
  assert.match(afterVerifySteps[1], /^uses:\s*actions\/upload-pages-artifact@/);

  // Upload path must be exactly _site and excluded on PRs; deploy job excluded on PRs.
  const uploadBlock = lines.slice(uploadIdx, deployStart).join("\n");
  assert.match(uploadBlock, /if:\s*github\.event_name != 'pull_request'/);
  const uploadPath = uploadBlock.match(/^\s*path:\s*["']?([^"'\r\n]+?)["']?\s*$/m)?.[1];
  assert.equal(uploadPath, "_site", "upload-pages-artifact path must be _site");
  assert.match(workflow.slice(workflow.indexOf("\n  deploy:")), /if:\s*github\.event_name != 'pull_request'/);

  // Outside comments, "site-next" may appear only inside the Verify step guard.
  for (let i = 0; i < lines.length; i++) {
    if (/^\s*#/.test(lines[i]) || !lines[i].includes("site-next")) continue;
    const allowed = i >= stepIdx && i <= endIdx;
    assert.ok(allowed, `unexpected site-next reference at pages.yml:${i + 1}: ${lines[i].trim()}`);
  }

  // Execute the Verify step shell script itself against clean and contaminated _site folders.
  const bash = findBash();
  const tmp = await mkdtemp(path.join(os.tmpdir(), "nimbus-pages-guard-"));
  t.after(() => rm(tmp, { recursive: true, force: true }));

  const runCheck = () => spawnSync(bash, ["-c", script], { cwd: tmp, encoding: "utf8" });

  await mkdir(path.join(tmp, "_site", "docs"), { recursive: true });
  await writeFile(path.join(tmp, "_site", "index.html"), "<!doctype html><title>Live</title>");
  const clean = runCheck();
  assert.equal(clean.status, 0, `clean _site should pass, got: ${clean.stdout}${clean.stderr}`);

  // One marked page nested anywhere under _site must fail.
  await writeFile(path.join(tmp, "_site", "docs", "leaked.html"), `<!doctype html><head>${STAGE_MARKER}</head>`);
  const marked = runCheck();
  assert.notEqual(marked.status, 0, "marked page under _site must fail");
  assert.match(marked.stdout + marked.stderr, /::error::/);
  await rm(path.join(tmp, "_site", "docs", "leaked.html"));

  // A _site/site-next folder (even without an HTML marker) must fail.
  await mkdir(path.join(tmp, "_site", "site-next"), { recursive: true });
  await writeFile(path.join(tmp, "_site", "site-next", "notes.txt"), "staging");
  const folder = runCheck();
  assert.notEqual(folder.status, 0, "_site/site-next directory must fail");
  assert.match(folder.stdout + folder.stderr, /::error::/);
  await rm(path.join(tmp, "_site", "site-next"), { recursive: true, force: true });

  // A _site/parts.html staging file must fail.
  await writeFile(path.join(tmp, "_site", "parts.html"), "<!doctype html><title>Parts</title>");
  const partsFile = runCheck();
  assert.notEqual(partsFile.status, 0, "_site/parts.html must fail");
  assert.match(partsFile.stdout + partsFile.stderr, /::error::/);
  await rm(path.join(tmp, "_site", "parts.html"));

  // A symlink (or directory junction on Windows) inside _site pointing to a marked page must fail.
  const outside = path.join(tmp, "staged-outside");
  await mkdir(outside, { recursive: true });
  await writeFile(path.join(outside, "page.html"), `<!doctype html><head>${STAGE_MARKER}</head>`);
  const linkPath = path.join(tmp, "_site", "preview");
  await symlink(outside, linkPath, process.platform === "win32" ? "junction" : "dir");
  const linked = runCheck();
  assert.notEqual(linked.status, 0, "symlink inside _site to a marked page must fail");
  assert.match(linked.stdout + linked.stderr, /::error::/);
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

  const cssFiles = await listFilesWithExt(path.join(siteDir, "css"), ".css");
  const cssTexts = await Promise.all(cssFiles.map(f => readFile(f, "utf8")));
  const tokensCss = await readFile(path.join(siteDir, "css", "tokens.css"), "utf8");
  const baseCss = await readFile(path.join(siteDir, "css", "base.css"), "utf8");
  for (const css of cssTexts) {
    assert.equal(/@font-face/i.test(css), false, "CSS must not load custom web fonts");
    assert.equal(/https?:\/\//i.test(css), false, "CSS must not reference external URLs");
  }

  assert.match(tokensCss, /html\s*\{[^}]*background:\s*#f4f2ea/i);
  assert.match(tokensCss, /html\s*\{[^}]*color:\s*#1a1814/i);
  assert.match(baseCss, /var\(--focus-ring,\s*currentColor\)/);
  assert.equal(/body\s*\{[^}]*overflow-x\s*:\s*(clip|hidden)/i.test(baseCss), false);

  // Match complete token names only so var(--border-strong) never counts as --border.
  const declared = [...tokensCss.matchAll(/(--[a-z0-9-]+)\s*:/gi)].map(m => m[1]);
  const used = new Set([...cssTexts.join("\n").matchAll(/var\(\s*(--[a-z0-9-]+)\s*[,)]/gi)].map(m => m[1]));
  assert.deepEqual(declared.filter(name => !used.has(name)), [], "tokens.css must have no unused tokens");

  for (const cls of ["kw", "ty", "st", "cm"]) {
    assert.equal(new RegExp(`(^|\\n)\\.${cls}\\s*\\{`).test(baseCss), false, `.${cls} must be scoped to .code-panel`);
    assert.match(baseCss, new RegExp(`\\.code-panel\\s+\\.${cls}\\s*\\{`));
  }

  const { page } = await openPage(t, `${BASE_PREFIX}/`);
  const codeCheck = await page.evaluate(() => {
    const inlineFont = getComputedStyle(document.querySelector(".inline-code")).fontFamily;
    const pre = document.querySelector(".code-panel pre");
    const preCodeFont = getComputedStyle(pre.querySelector("code")).fontFamily;
    const labelledBy = pre.getAttribute("aria-labelledby");
    return {
      inlineFont,
      preCodeFont,
      role: pre.getAttribute("role"),
      heading: labelledBy ? document.getElementById(labelledBy)?.textContent?.trim() : "",
    };
  });
  assert.equal(codeCheck.preCodeFont, codeCheck.inlineFont);
  assert.notEqual(codeCheck.preCodeFont, "monospace");
  assert.equal(codeCheck.role, "region");
  assert.ok(codeCheck.heading.length > 0);
});

test("theme switch stays hidden when light-dark() is unsupported", async t => {
  for (const [urlPath, allowNotFound] of [
    [`${BASE_PREFIX}/`, false],
    [`${BASE_PREFIX}/missing/nested/page`, true],
  ]) {
    const { page } = await openPage(t, urlPath, {
      allowNotFound,
      initScript: () => {
        const orig = CSS.supports.bind(CSS);
        CSS.supports = (prop, val) =>
          String(prop).includes("light-dark") || String(val).includes("light-dark") ? false : orig(prop, val);
      },
    });
    assert.equal(await page.locator("#themeToggle").isVisible(), false, `${urlPath}: toggle stays hidden`);
  }
});

for (const jsEnabled of [true, false]) {
  test(`no sideways scrolling or viewport overflow at 320, 390, 768 and 1440px (js=${jsEnabled})`, async t => {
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
      assert.ok(await page.locator("main").isVisible());
      for (const width of [320, 390, 768, 1440]) {
        await page.setViewportSize({ width, height: 900 });
        if (jsEnabled) await nextFrame(page);
        const check = await page.evaluate(() => {
          const vw = window.innerWidth;
          const outside = [];
          for (const el of document.querySelectorAll("body *")) {
            if (el.closest(".skip-link") && document.activeElement !== el.closest(".skip-link")) continue;
            if (el.closest("pre, .scroll-x") && !el.matches("pre, .scroll-x")) continue;
            if (el.matches(".shot-picture img") && getComputedStyle(el.parentElement).overflowX === "hidden") continue;
            const style = getComputedStyle(el);
            if (style.display === "none" || style.visibility === "hidden") continue;
            const rect = el.getBoundingClientRect();
            if (rect.width === 0 || rect.height === 0) continue;
            if (rect.right > vw + 0.5 || rect.left < -0.5) {
              outside.push({ tag: el.tagName.toLowerCase(), cls: el.className, left: Math.round(rect.left), right: Math.round(rect.right), vw });
            }
          }
          return { scrollWidth: document.documentElement.scrollWidth, innerWidth: vw, outside };
        });
        assert.ok(check.scrollWidth <= check.innerWidth, `${urlPath} overflowed at ${width}px`);
        assert.deepEqual(check.outside, [], `${urlPath} extended past ${width}px viewport: ${JSON.stringify(check.outside)}`);
        if (!jsEnabled && !allowNotFound) {
          for (const href of ["demo/", "getting-started.html", "platform.html", "features.html", "docs/"]) {
            assert.ok(await page.locator(`a[href="${href}"]:visible`).count(), `${width}px no-JS visible link ${href}`);
          }
          assert.ok(await page.locator("#demo-video").isVisible(), `${width}px no-JS #demo-video visible`);
          assert.ok(await page.locator("#features").isVisible(), `${width}px no-JS #use-cases section visible`);
          assert.ok(await page.locator("#use-cases").count() > 0, `${width}px no-JS #use-cases anchor exists`);
          const docsBtn = page.locator('.hero-actions a[href="docs/"]');
          assert.ok(
            await docsBtn.evaluate(link => {
              const s = getComputedStyle(link);
              const contentH = link.getBoundingClientRect().height - parseFloat(s.paddingTop) - parseFloat(s.paddingBottom) - parseFloat(s.borderTopWidth) - parseFloat(s.borderBottomWidth);
              return contentH < 1.5 * parseFloat(s.lineHeight);
            }),
            `${width}px no-JS primary docs link stays on one line`
          );
          assert.equal(await page.locator("button:visible").count(), 0, `${width}px no-JS must show zero visible buttons`);
        }
      }
    }
  });
}

// Compute WCAG 2.1 contrast for visible text and for really focused elements' actual outlines.
async function checkContrast(page, label, focusSelectors = []) {
  const textResult = await page.evaluate(() => {
    function parseColor(str) {
      if (!str || str === "transparent") return { r: 0, g: 0, b: 0, a: 0 };
      const m = str.match(/rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:[,/\s]+([\d.]+))?\s*\)/i);
      return m ? { r: Number(m[1]), g: Number(m[2]), b: Number(m[3]), a: m[4] === undefined ? 1 : Number(m[4]) } : null;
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
    function effectiveBg(el) {
      const chain = [];
      for (let cur = el; cur; cur = cur.parentElement) {
        const raw = getComputedStyle(cur).backgroundColor;
        const bg = parseColor(raw);
        if (!bg) return { error: `unparsed backgroundColor: ${raw}` };
        if (bg.a > 0) chain.push(bg);
      }
      return chain.reduceRight((acc, c) => composite(c, acc), { r: 255, g: 255, b: 255, a: 1 });
    }
    function luminance({ r, g, b }) {
      const lin = [r, g, b].map(v => {
        const s = v / 255;
        return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
      });
      return 0.2126 * lin[0] + 0.7152 * lin[1] + 0.0722 * lin[2];
    }
    const ratio = (a, b) => (Math.max(luminance(a), luminance(b)) + 0.05) / (Math.min(luminance(a), luminance(b)) + 0.05);

    const bad = [];
    const seen = new Set();
    let measured = 0;
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      if (!node.nodeValue?.trim()) continue;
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
      const bg = effectiveBg(el);
      if (!fgRaw || bg.error) {
        bad.push({ tag: el.tagName.toLowerCase(), error: bg.error || `unparsed color: ${style.color}` });
        continue;
      }
      measured++;
      const fg = fgRaw.a < 1 ? composite(fgRaw, bg) : fgRaw;
      const size = parseFloat(style.fontSize);
      const weight = parseInt(style.fontWeight, 10) || 400;
      const threshold = size >= 24 || (size >= 18.66 && weight >= 700) ? 3.0 : 4.5;
      const cr = ratio(fg, bg);
      if (cr < threshold) {
        bad.push({ tag: el.tagName.toLowerCase(), cls: el.className, text: el.textContent.trim().slice(0, 35), ratio: Number(cr.toFixed(2)), threshold });
      }
    }
    return { measured, bad };
  });

  assert.ok(textResult.measured >= 10, `${label}: expected >= 10 measured text elements`);
  assert.deepEqual(textResult.bad, [], `${label}: text WCAG AA failures`);

  // Tab through the page so Chromium applies real :focus-visible outlines, then measure each target's actual outline.
  if (focusSelectors.length > 0) {
    const remaining = new Set(focusSelectors);
    const focusBad = [];
    await page.locator(".skip-link").focus();
    for (let i = 0; i < 40 && remaining.size > 0; i++) {
      await page.keyboard.press("Tab");
      const active = await page.evaluate(targets => {
        const el = document.activeElement;
        const matched = targets.find(sel => el?.matches(sel));
        if (!matched) return null;
        const s = getComputedStyle(el);
        const parse = str => {
          const m = str?.match(/rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:[,/\s]+([\d.]+))?\s*\)/i);
          return m ? { r: Number(m[1]), g: Number(m[2]), b: Number(m[3]), a: m[4] === undefined ? 1 : Number(m[4]) } : null;
        };
        const composite = (fg, bg) => {
          const a = fg.a + bg.a * (1 - fg.a);
          return a === 0 ? { r: 0, g: 0, b: 0, a: 0 } : {
            r: (fg.r * fg.a + bg.r * bg.a * (1 - fg.a)) / a,
            g: (fg.g * fg.a + bg.g * bg.a * (1 - fg.a)) / a,
            b: (fg.b * fg.a + bg.b * bg.a * (1 - fg.a)) / a,
            a,
          };
        };
        const effBg = start => {
          const chain = [];
          for (let cur = start; cur; cur = cur.parentElement) {
            const bg = parse(getComputedStyle(cur).backgroundColor);
            if (bg && bg.a > 0) chain.push(bg);
          }
          return chain.reduceRight((acc, c) => composite(c, acc), { r: 255, g: 255, b: 255, a: 1 });
        };
        const lum = ({ r, g, b }) =>
          [r, g, b].map(v => ((v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4))
            .reduce((acc, v, idx) => acc + v * [0.2126, 0.7152, 0.0722][idx], 0);
        const offset = parseFloat(s.outlineOffset);
        const fgRaw = parse(s.outlineColor);
        const bg = effBg(offset < 0 ? el : el.parentElement);
        const fg = fgRaw && fgRaw.a > 0 ? (fgRaw.a < 1 ? composite(fgRaw, bg) : fgRaw) : null;
        const cr = fg ? (Math.max(lum(fg), lum(bg)) + 0.05) / (Math.min(lum(fg), lum(bg)) + 0.05) : 0;
        return { matched, style: s.outlineStyle, width: parseFloat(s.outlineWidth), offset, alpha: fgRaw?.a ?? 0, cr: Number(cr.toFixed(2)) };
      }, [...remaining]);

      if (active) {
        remaining.delete(active.matched);
        if (active.style === "none" || active.width < 2 || active.alpha === 0 || active.cr < 3.0) focusBad.push(active);
        if (active.matched === ".code-panel pre" && active.offset >= 0) focusBad.push({ ...active, error: "expected inset outline" });
      }
    }
    assert.deepEqual([...remaining], [], `${label}: focus targets never reached via Tab`);
    assert.deepEqual(focusBad, [], `${label}: actual focus outline failures`);
  }
}

for (const colorScheme of ["dark", "light"]) {
  test(`every text, state mark, and real focus outline passes computed WCAG AA in ${colorScheme} theme`, async t => {
    const { page } = await openPage(t, `${BASE_PREFIX}/`, { colorScheme, viewport: { width: 1440, height: 900 } });
    for (const state of ["moving", "deferred", "failed", "completed"]) {
      assert.ok(await page.locator(`.leg-mark[data-tone="${state}"]`).isVisible(), `legend state mark ${state}`);
    }
    await checkContrast(page, `index running (${colorScheme})`, [".nav-links a", "#themeToggle", ".btn-primary", ".btn-secondary", "#btnFail", "#btnResubmit"]);
    await page.locator("#btnFail").click();
    await checkContrast(page, `index failed (${colorScheme})`);
    await page.locator(".skip-link").focus();
    await checkContrast(page, `index skip-link (${colorScheme})`);

    // Focus the link directly before the first .code-panel pre and Tab into it so :focus-visible applies,
    // verifying real outline style, width, opacity, inset offset, and WCAG contrast >= 3.0.
    await page.locator("#code .code-panel-head a").first().focus();
    await page.keyboard.press("Tab");
    const preFocus = await page.evaluate(() => {
      const el = document.activeElement;
      if (!el?.matches(".code-panel pre")) return { matched: false };
      const s = getComputedStyle(el);
      const parse = str => {
        const m = str?.match(/rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:[,/\s]+([\d.]+))?\s*\)/i);
        return m ? { r: Number(m[1]), g: Number(m[2]), b: Number(m[3]), a: m[4] === undefined ? 1 : Number(m[4]) } : null;
      };
      const composite = (fg, bg) => {
        const a = fg.a + bg.a * (1 - fg.a);
        return a === 0 ? { r: 0, g: 0, b: 0, a: 0 } : {
          r: (fg.r * fg.a + bg.r * bg.a * (1 - fg.a)) / a,
          g: (fg.g * fg.a + bg.g * bg.a * (1 - fg.a)) / a,
          b: (fg.b * fg.a + bg.b * bg.a * (1 - fg.a)) / a,
          a,
        };
      };
      const effBg = start => {
        const chain = [];
        for (let cur = start; cur; cur = cur.parentElement) {
          const bg = parse(getComputedStyle(cur).backgroundColor);
          if (bg && bg.a > 0) chain.push(bg);
        }
        return chain.reduceRight((acc, c) => composite(c, acc), { r: 255, g: 255, b: 255, a: 1 });
      };
      const lum = ({ r, g, b }) =>
        [r, g, b].map(v => ((v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4))
          .reduce((acc, v, idx) => acc + v * [0.2126, 0.7152, 0.0722][idx], 0);
      const offset = parseFloat(s.outlineOffset);
      const fgRaw = parse(s.outlineColor);
      const bg = effBg(offset < 0 ? el : el.parentElement);
      const fg = fgRaw && fgRaw.a > 0 ? (fgRaw.a < 1 ? composite(fgRaw, bg) : fgRaw) : null;
      const cr = fg ? (Math.max(lum(fg), lum(bg)) + 0.05) / (Math.min(lum(fg), lum(bg)) + 0.05) : 0;
      return {
        matched: true,
        style: s.outlineStyle,
        width: parseFloat(s.outlineWidth),
        offset,
        alpha: fgRaw?.a ?? 0,
        cr: Number(cr.toFixed(2)),
      };
    });
    assert.equal(preFocus.matched, true, `index (${colorScheme}): Tab from code panel header link reaches .code-panel pre`);
    assert.ok(
      preFocus.style !== "none" && preFocus.width >= 2 && preFocus.alpha > 0 && preFocus.cr >= 3.0 && preFocus.offset < 0,
      `index (${colorScheme}): .code-panel pre inset outline failed contrast/opacity check: ${JSON.stringify(preFocus)}`
    );

    const { page: page404 } = await openPage(t, `${BASE_PREFIX}/missing/nested/page`, {
      allowNotFound: true,
      colorScheme,
      viewport: { width: 1280, height: 900 },
    });
    await checkContrast(page404, `404 (${colorScheme})`, [".nav-links a", "#themeToggle", ".btn-primary"]);
  });
}

test("theme follows system without JS, initializes before CSS, persists both overrides, and can return to system", async t => {
  for (const [urlPath, allowNotFound] of [
    [`${BASE_PREFIX}/`, false],
    [`${BASE_PREFIX}/missing/nested/page`, true],
  ]) {
    for (const [colorScheme, expectedBg] of [
      ["dark", "rgb(15, 14, 11)"],
      ["light", "rgb(244, 242, 234)"],
    ]) {
      const { page } = await openPage(t, urlPath, { allowNotFound, colorScheme, javaScriptEnabled: false });
      assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), expectedBg);
      assert.equal(await page.locator("#themeToggle").isVisible(), false);
      assert.ok(await page.locator("main h1").isVisible());
      if (!allowNotFound) {
        assert.ok(await page.locator(".code-panel pre").first().isVisible());
      }
    }
  }

  for (const [urlPath, allowNotFound] of [
    [`${BASE_PREFIX}/`, false],
    [`${BASE_PREFIX}/missing/nested/page`, true],
  ]) {
    for (const s of [
      { sys: "dark", ov: "light", ovBg: "rgb(244, 242, 234)", initLbl: "Switch to light theme", ovLbl: "Switch to dark theme", nextSys: "light", nextBg: "rgb(244, 242, 234)" },
      { sys: "light", ov: "dark", ovBg: "rgb(15, 14, 11)", initLbl: "Switch to dark theme", ovLbl: "Switch to light theme", nextSys: "dark", nextBg: "rgb(15, 14, 11)" },
    ]) {
      const { page } = await openPage(t, urlPath, { allowNotFound, colorScheme: s.sys });
      const toggle = page.locator("#themeToggle");
      assert.ok(await toggle.isVisible());
      assert.equal(await toggle.getAttribute("aria-label"), s.initLbl);

      const initBeforeCss = await page.evaluate(() => {
        const ch = [...document.head.children];
        const i = ch.findIndex(el => el.tagName === "SCRIPT" && el.getAttribute("src")?.endsWith("theme-init.js") && !el.defer && !el.async);
        const c = ch.findIndex(el => el.tagName === "LINK" && el.getAttribute("rel") === "stylesheet");
        return i !== -1 && c !== -1 && i < c;
      });
      assert.ok(initBeforeCss, `${urlPath}: synchronous theme-init.js must precede stylesheets`);

      await toggle.click();
      assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), s.ov);
      assert.equal(await page.evaluate(() => localStorage.getItem("nimbus-theme")), s.ov);
      assert.equal(await toggle.getAttribute("aria-label"), s.ovLbl);
      assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), s.ovBg);

      await page.reload();
      assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), s.ov);
      assert.equal(await toggle.getAttribute("aria-label"), s.ovLbl);

      await toggle.click();
      assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), null);
      assert.equal(await page.evaluate(() => localStorage.getItem("nimbus-theme")), null);
      assert.equal(await toggle.getAttribute("aria-label"), s.initLbl);

      await page.emulateMedia({ colorScheme: s.nextSys });
      await page.waitForFunction(exp => document.getElementById("themeToggle")?.getAttribute("aria-label") === exp, s.ovLbl);
      assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), s.nextBg);
    }
  }
});

test("keyboard navigation reaches skip link, enters main content, reaches nav links, operates theme switch, and closes mobile menu", async t => {
  for (const [urlPath, allowNotFound] of [
    [`${BASE_PREFIX}/`, false],
    [`${BASE_PREFIX}/missing/nested/page`, true],
  ]) {
    const { page } = await openPage(t, urlPath, { allowNotFound, colorScheme: "dark" });

    await page.keyboard.press("Tab");
    const skip = page.locator(".skip-link");
    assert.ok(await skip.evaluate(el => el === document.activeElement));
    const skipBox = await skip.boundingBox();
    assert.ok(skipBox && skipBox.y >= 0);

    await Promise.all([
      page.waitForURL(url => url.pathname === urlPath && url.hash === "#main", { timeout: 3000 }),
      page.keyboard.press("Enter"),
    ]);
    assert.equal(new URL(page.url()).hash, "#main");
    await page.keyboard.press("Tab");
    assert.ok(await page.evaluate(() => Boolean(document.activeElement?.closest("main"))), `${urlPath}: Tab after Skip enters <main>`);

    await page.goto(`${origin}${urlPath}`);
    await page.keyboard.press("Tab");
    let reachedToggle = false;
    let navLinks = 0;
    for (let i = 0; i < 15; i++) {
      await page.keyboard.press("Tab");
      const a = await page.evaluate(() => ({ id: document.activeElement?.id || "", tag: document.activeElement?.tagName, inNav: Boolean(document.activeElement?.closest("nav")) }));
      if (a.inNav && a.tag === "A") navLinks++;
      if (a.id === "themeToggle") {
        reachedToggle = true;
        break;
      }
    }
    assert.ok(navLinks >= 5 && reachedToggle, `${urlPath}: reached nav links and theme toggle`);

    await page.keyboard.press("Enter");
    assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), "light");
    assert.equal(await page.locator("#themeToggle").getAttribute("aria-label"), "Switch to dark theme");
    await page.keyboard.press("Space");
    assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), null);
    assert.equal(await page.locator("#themeToggle").getAttribute("aria-label"), "Switch to light theme");
  }

  // Mobile menu closes on Escape (returning focus to summary), outside click, and focus leaving on front page and 404.
  for (const [urlPath, allowNotFound] of [
    [`${BASE_PREFIX}/`, false],
    [`${BASE_PREFIX}/missing/nested/page`, true],
  ]) {
    const { page } = await openPage(t, urlPath, { allowNotFound, viewport: { width: 390, height: 844 } });
    const summary = page.locator(".nav-menu summary");
    const menu = page.locator(".nav-menu");

    await summary.click();
    assert.equal(await menu.evaluate(el => el.open), true);
    await page.keyboard.press("Escape");
    assert.equal(await menu.evaluate(el => el.open), false, `${urlPath}: Escape closes mobile menu`);
    assert.equal(await page.evaluate(() => document.activeElement?.tagName), "SUMMARY", `${urlPath}: Escape returns focus to summary`);

    await summary.click();
    await page.locator("main").click({ position: { x: 10, y: 10 } });
    assert.equal(await menu.evaluate(el => el.open), false, `${urlPath}: outside click closes mobile menu`);

    await summary.click();
    await page.locator(".nav-menu-list a").first().focus();
    await page.locator("main a").first().focus();
    assert.equal(await menu.evaluate(el => el.open), false, `${urlPath}: focus leaving closes mobile menu`);
  }
});

test("reduced motion disables smooth scrolling and transitions and freezes real state without inventing counts", async t => {
  for (const [urlPath, allowNotFound] of [
    [`${BASE_PREFIX}/`, false],
    [`${BASE_PREFIX}/missing/nested/page`, true],
  ]) {
    const { page } = await openPage(t, urlPath, { allowNotFound, reducedMotion: "reduce", viewport: { width: 1440, height: 900 } });
    const m = await page.evaluate(() => ({
      scroll: getComputedStyle(document.documentElement).scrollBehavior,
      btn: parseFloat(getComputedStyle(document.querySelector(".btn")).transitionDuration),
      toggle: parseFloat(getComputedStyle(document.querySelector("#themeToggle")).transitionDuration),
    }));
    assert.equal(m.scroll, "auto", urlPath);
    assert.ok(m.btn <= 0.001 && m.toggle <= 0.001, urlPath);
  }

  const { page } = await openPage(t, `${BASE_PREFIX}/`, { reducedMotion: "reduce", viewport: { width: 1440, height: 900 } });
  // Step 1: real counters start at 0 (no invented 1s!).
  assert.equal(await page.locator("#lane-1042").getAttribute("data-state"), "moving");
  assert.equal(await page.locator("#count-1041").innerText(), "0");
  assert.equal(await page.locator("#count-1042").innerText(), "0");
  assert.equal(await page.locator("#count-1043").innerText(), "0");
  assert.equal(await page.locator("#btnFail").getAttribute("aria-disabled"), "false");
  assert.equal(await page.locator("#btnResubmit").getAttribute("aria-disabled"), "true");

  // Step 2: failed (static blocked picture)
  await page.locator("#btnFail").click();
  assert.equal(await page.locator("#lane-1042").getAttribute("data-state"), "failed");
  assert.equal(await page.locator("#btnFail").getAttribute("aria-disabled"), "true");
  assert.equal(await page.locator("#btnResubmit").getAttribute("aria-disabled"), "false");

  // Step 3: recovered (static recovered picture immediately in reduced motion)
  await page.locator("#btnResubmit").click();
  assert.equal(await page.locator("#lane-1042").getAttribute("data-state"), "recovered");
  assert.equal(await page.locator("#btnResubmit").getAttribute("aria-disabled"), "true");

  // Reset returns to step 1
  await page.locator("#btnReset").click();
  assert.equal(await page.locator("#lane-1042").getAttribute("data-state"), "moving");
  assert.equal(await page.locator("#count-1042").innerText(), "0");
});

test("opening live flow uses aria-disabled without dropping focus, supports Pause, keeps role=status on sentence only, and works without JS", async t => {
  // Without JS: static failed state with explanation and hidden controls.
  const { page: noJs } = await openPage(t, `${BASE_PREFIX}/`, { javaScriptEnabled: false, viewport: { width: 1440, height: 900 } });
  assert.equal(await noJs.locator("#lane-1042").getAttribute("data-state"), "failed");
  assert.equal(await noJs.locator("#btnFail").isVisible(), false);
  assert.match(await noJs.locator("noscript").textContent(), /JavaScript is off/i);

  // Before flow.js attaches handlers, .sim-buttons reserves height while staying visibility:hidden.
  const { page: blockedFlow } = await openPage(t, `${BASE_PREFIX}/`, {
    viewport: { width: 390, height: 844 },
    initScript: () => {},
  });
  await blockedFlow.route("**/js/flow.js", route => route.abort());
  await blockedFlow.reload();
  const preHydrate = await blockedFlow.locator(".sim-buttons").evaluate(el => ({
    visibility: getComputedStyle(el).visibility,
    height: Math.round(el.getBoundingClientRect().height),
  }));
  assert.equal(preHydrate.visibility, "hidden");
  assert.ok(preHydrate.height >= 44, `pre-hydration .sim-buttons should reserve >= 44px, got ${preHydrate.height}`);

  // Interactive flow with JS enabled.
  const { page } = await openPage(t, `${BASE_PREFIX}/`, { viewport: { width: 1440, height: 900 } });
  const h1Text = await page.locator("h1").innerText();
  assert.match(h1Text, /One message fails\./);
  assert.match(h1Text, /The rest can keep moving\./);
  assert.equal(
    (await page.locator(".lead").innerText()).replace(/\s+/g, " ").trim(),
    "A failed message blocks only its own account's session. After a successful resubmit or skip, NimBus replays the waiting messages in order."
  );
  assert.match(await page.locator(".sim-tag").innerText(), /Simulation/i);
  assert.match(await page.locator("#lane-1042 .acct-num").innerText(), /Account 1042/);
  assert.equal(await page.locator("#sessionText").innerText(), "No session blocked");

  // Polite live announcements live on dedicated #liveAnnouncer alone; #statusStrip and #statusText are not live regions.
  assert.equal(await page.locator("#statusStrip").getAttribute("role"), null);
  assert.equal(await page.locator("#liveAnnouncer").getAttribute("role"), "status");
  assert.equal(await page.locator("#liveAnnouncer").getAttribute("aria-live"), "polite");

  // Unavailable button uses dashed border (not colour alone) alongside aria-disabled.
  const disabledStyle = await page.locator("#btnResubmit").evaluate(el => ({
    ariaDisabled: el.getAttribute("aria-disabled"),
    borderStyle: getComputedStyle(el).borderTopStyle,
  }));
  assert.equal(disabledStyle.ariaDisabled, "true");
  assert.equal(disabledStyle.borderStyle, "dashed");

  // Desktop lead breaks cleanly with no single-word widow on its last line.
  const desktopLead = await page.locator(".lead").evaluate(el => {
    const cs = getComputedStyle(el);
    const lh = parseFloat(cs.lineHeight);
    return { lines: Math.round(el.getBoundingClientRect().height / lh) };
  });
  assert.ok(desktopLead.lines <= 2, `desktop lead should be <= 2 lines, got ${desktopLead.lines}`);

  // Pause / Resume control works via keyboard, freezes counters/messages across resize+theme round-trip, and resumes.
  const btnPause = page.locator("#btnPause");
  assert.ok(await btnPause.isVisible());
  assert.match(await btnPause.innerText(), /Pause/i);
  await btnPause.focus();
  await page.keyboard.press("Enter");
  assert.match(await btnPause.innerText(), /Resume/i);
  const pausedSnap = await page.evaluate(() => ({
    counts: [1041, 1042, 1043, 1044].map(id => document.getElementById(`count-${id}`).textContent),
    first1043Transform: document.querySelector("#rail-1043 .pkt")?.style.transform,
  }));
  await page.waitForTimeout(350);
  await page.setViewportSize({ width: 390, height: 844 });
  await nextFrame(page);
  await page.locator("#themeToggle").click();
  await page.setViewportSize({ width: 1440, height: 900 });
  await nextFrame(page);
  await page.locator("#themeToggle").click();
  const afterRoundTrip = await page.evaluate(() => ({
    counts: [1041, 1042, 1043, 1044].map(id => document.getElementById(`count-${id}`).textContent),
    first1043Transform: document.querySelector("#rail-1043 .pkt")?.style.transform,
  }));
  assert.deepEqual(afterRoundTrip.counts, pausedSnap.counts, "paused resize/theme round-trip must preserve counts");
  assert.equal(afterRoundTrip.first1043Transform, pausedSnap.first1043Transform, "paused pills must not move");
  await btnPause.focus();
  await page.keyboard.press("Space");
  assert.match(await btnPause.innerText(), /Pause/i);

  // Focus stays on clicked button when it becomes aria-disabled="true" (never jumps to body/top).
  await page.locator("#btnFail").focus();
  await page.keyboard.press("Enter");
  assert.equal(await page.locator("#btnFail").getAttribute("aria-disabled"), "true");
  assert.equal(await page.locator("#btnFail").getAttribute("disabled"), null);
  assert.equal(await page.evaluate(() => document.activeElement?.id), "btnFail");
  assert.equal(await page.locator("#lane-1042").getAttribute("data-state"), "failed");
  assert.match(await page.locator("#statusText").innerText(), /\(ERP timeout\)/);

  // Click Resubmit: Reset stays available while replaying, focus stays on btnResubmit.
  await page.locator("#btnResubmit").focus();
  await page.keyboard.press("Enter");
  assert.equal(await page.locator("#btnResubmit").getAttribute("aria-disabled"), "true");
  assert.equal(await page.evaluate(() => document.activeElement?.id), "btnResubmit");
  assert.equal(await page.locator("#lane-1042").getAttribute("data-state"), "replaying");
  assert.equal(await page.locator("#btnReset").getAttribute("aria-disabled"), "false");
  assert.match(await page.locator("#statusText").innerText(), /ERP is back/i);

  // Wait for recovery to complete in order (pass undefined before options!).
  await page.waitForFunction(() => document.getElementById("lane-1042")?.getAttribute("data-state") === "recovered", undefined, { timeout: 5000 });
  assert.match(await page.locator("#statusText").innerText(), /ERP answered again/i);
  assert.equal(await page.locator("#sessionText").innerText(), "No session blocked");

  // After ~3 s auto-resume back to running, #liveAnnouncer clears and #statusText restores silently.
  await page.waitForFunction(() => document.getElementById("lane-1042")?.getAttribute("data-state") === "moving", undefined, { timeout: 5000 });
  assert.equal(await page.locator("#statusText").innerText(), "Each account's session keeps its messages in order.");
  assert.equal(await page.locator("#liveAnnouncer").textContent(), "");
});

test("B4 & width-cache: 821-1440px (20px steps), frozen replay steps, and 1420->1421 / 340->341 cache boundaries", async t => {
  const checkRailContainment = async (page, label) => {
    const issues = await page.evaluate(() => {
      const bad = [];
      for (const rail of document.querySelectorAll(".rail")) {
        if (getComputedStyle(rail.closest(".lane")).display === "none") continue;
        const rr = rail.getBoundingClientRect();
        const rects = [...rail.querySelectorAll(".pkt")]
          .filter(el => Number(getComputedStyle(el).opacity) > 0.05)
          .map(el => ({ text: el.textContent.replace(/\s+/g, " ").trim(), r: el.getBoundingClientRect() }));

        for (const item of rects) {
          if (item.r.left < rr.left - 0.5 || item.r.right > rr.right + 0.5) {
            bad.push({ type: "clipped", rail: rail.id, text: item.text, left: Math.round(item.r.left), right: Math.round(item.r.right), railLeft: Math.round(rr.left), railRight: Math.round(rr.right) });
          }
        }
        rects.sort((a, b) => a.r.left - b.r.left);
        for (let i = 1; i < rects.length; i++) {
          if (rects[i].r.left < rects[i - 1].r.right - 0.5) {
            bad.push({ type: "overlap", rail: rail.id, a: rects[i - 1].text, b: rects[i].text });
          }
        }
      }
      return bad;
    });
    assert.deepEqual(issues, [], `${label} had clipped or overlapping packets: ${JSON.stringify(issues)}`);
  };

  // Sweep 821..1440 in 20px steps plus standard breakpoints and explicit 906->907 (500px rail) and 1420->1421 (865px rail) crossings.
  const sweepWidths = [];
  for (let width = 821; width <= 1440; width += 20) sweepWidths.push(width);
  sweepWidths.push(906, 907, 960, 1024, 1200, 1280, 1420, 1421, 1440);

  const { page } = await openPage(t, `${BASE_PREFIX}/`, { viewport: { width: 1280, height: 900 } });
  await page.locator("#btnFail").click();
  await page.waitForFunction(() => document.querySelectorAll("#rail-1042 .pkt").length === 4, undefined, { timeout: 6000 });

  for (const width of sweepWidths) {
    await page.setViewportSize({ width, height: 900 });
    await nextFrame(page);
    await checkRailContainment(page, `failed @${width}px`);
  }

  // Freeze each confirmed replay step (1/4 .. 4/4) and recovered, reusing the full sweep without timed sleeps.
  await page.locator("#btnResubmit").click();
  for (let step = 1; step <= 4; step++) {
    await page.waitForFunction(
      exp => document.getElementById("badge-1042")?.textContent?.includes(exp),
      `Replaying ${step}/4`,
      { timeout: 4000 }
    );
    await page.locator("#btnPause").click();
    for (const w of sweepWidths) {
      await page.setViewportSize({ width: w, height: 900 });
      await nextFrame(page);
      await checkRailContainment(page, `replay ${step}/4 @${w}px`);
    }
    await page.locator("#btnPause").click();
  }
  await page.waitForFunction(() => document.getElementById("lane-1042")?.getAttribute("data-state") === "recovered", undefined, { timeout: 4000 });
  await page.locator("#btnPause").click();
  for (const w of sweepWidths) {
    await page.setViewportSize({ width: w, height: 900 });
    await nextFrame(page);
    await checkRailContainment(page, `recovered @${w}px`);
  }

  // Containment checks for live running messages across desktop and narrow-phone widths.
  await page.locator("#btnReset").click();
  await page.locator("#btnPause").click();
  for (const w of [1220, 1300, 1220, 336, 390, 336]) {
    await page.setViewportSize({ width: w, height: 900 });
    await nextFrame(page);
    await checkRailContainment(page, `running resize @${w}px`);
  }

  // Exact width-cache regression: 1420 -> 1421px (rails 864.50 -> 865.44, both round to 865) and 340 -> 341px.
  // Compare existing frozen packets after resizing against a freshly measured page at the destination width.
  const snapLivePositions = p =>
    p.evaluate(() => {
      const out = {};
      for (const rail of document.querySelectorAll(".rail")) {
        if (getComputedStyle(rail.closest(".lane")).display === "none") continue;
        const rr = rail.getBoundingClientRect();
        out[rail.id] = {
          railW: Number(rr.width.toFixed(2)),
          pills: [...rail.querySelectorAll(".pkt")].map(el => {
            const r = el.getBoundingClientRect();
            return { left: Number((r.left - rr.left).toFixed(1)), right: Number((r.right - rr.left).toFixed(1)), w: Math.round(r.width) };
          }),
        };
      }
      return out;
    });

  for (const [fromW, toW, checkRailBoundary] of [
    [1420, 1421, true],
    [340, 341, false],
  ]) {
    const { page: resized } = await openPage(t, `${BASE_PREFIX}/`, { reducedMotion: "reduce", viewport: { width: fromW, height: 900 } });
    const before = await snapLivePositions(resized);
    if (checkRailBoundary) {
      assert.ok(before["rail-1042"].railW < 865, `expected rail < 865 at ${fromW}px, got ${before["rail-1042"].railW}`);
    }
    await resized.setViewportSize({ width: toW, height: 900 });
    await nextFrame(resized);
    const after = await snapLivePositions(resized);
    if (checkRailBoundary) {
      assert.ok(after["rail-1042"].railW > 865, `expected rail > 865 at ${toW}px, got ${after["rail-1042"].railW}`);
    }

    const { page: fresh } = await openPage(t, `${BASE_PREFIX}/`, { reducedMotion: "reduce", viewport: { width: toW, height: 900 } });
    await checkRailContainment(resized, `cache resize ${fromW}->${toW}`);
    await checkRailContainment(fresh, `cache fresh @${toW}`);
    const expected = await snapLivePositions(fresh);

    for (const [railId, expData] of Object.entries(expected)) {
      const gotData = after[railId];
      assert.equal(gotData.pills.length, expData.pills.length, `${fromW}->${toW} ${railId} pill count`);
      for (let i = 0; i < expData.pills.length; i++) {
        assert.ok(
          Math.abs(gotData.pills[i].left - expData.pills[i].left) <= 1.5 &&
            Math.abs(gotData.pills[i].right - expData.pills[i].right) <= 1.5,
          `${fromW}->${toW} ${railId}[${i}] stale width cache: got ${JSON.stringify(gotData.pills[i])}, fresh ${JSON.stringify(expData.pills[i])}`
        );
      }
    }
  }

  // SHOULD 3: hidden desktop-only accounts accumulate 0 completions while on phone.
  const { page: phoneFirst } = await openPage(t, `${BASE_PREFIX}/`, { viewport: { width: 390, height: 844 } });
  await phoneFirst.waitForTimeout(1600);
  await phoneFirst.setViewportSize({ width: 1440, height: 900 });
  await nextFrame(phoneFirst);
  const hiddenCounts = await phoneFirst.evaluate(() => [1041, 1045, 1046, 1047].map(id => document.getElementById(`count-${id}`).textContent));
  assert.deepEqual(hiddenCounts, ["0", "0", "0", "0"], "hidden desktop-only lanes must not accumulate completions on phone");
});

test("phone opening fits failed + moving lanes in one screen at 390x844 and 360x740 with stable Simulation badge, 44px controls, and FIFO accessible pills", async t => {
  // Mobile menu works without JavaScript (built on details/summary).
  const { page: noJsPhone } = await openPage(t, `${BASE_PREFIX}/`, {
    javaScriptEnabled: false,
    viewport: { width: 390, height: 844 },
  });
  await noJsPhone.locator(".nav-menu summary").click();
  assert.equal(await noJsPhone.locator(".nav-menu").evaluate(el => el.open), true);
  assert.ok(await noJsPhone.locator(".nav-menu-list a").first().isVisible());

  for (const vp of [
    { width: 390, height: 844 },
    { width: 360, height: 740 },
  ]) {
    const { page } = await openPage(t, `${BASE_PREFIX}/`, { viewport: vp, colorScheme: "light" });
    const beforeFailTop = await page.evaluate(() => ({
      simTop: Math.round(document.querySelector(".sim-tag").getBoundingClientRect().top),
      btnsTop: Math.round(document.querySelector(".sim-buttons").getBoundingClientRect().top),
    }));

    await page.locator("#btnFail").click();
    await page.waitForFunction(
      () => document.querySelectorAll("#rail-1042 .pkt").length === 4,
      undefined,
      { timeout: 6000 }
    );

    const layout = await page.evaluate(() => {
      const navRect = document.querySelector(".site-nav").getBoundingClientRect();
      const leadEl = document.querySelector(".lead");
      const leadLines = Math.round(leadEl.getBoundingClientRect().height / parseFloat(getComputedStyle(leadEl).lineHeight));
      const factItems = [...document.querySelectorAll(".facts li")].map(li => Math.round(li.getBoundingClientRect().top));
      const statusEl = document.querySelector("#statusText");
      const statusLines = Math.round(statusEl.getBoundingClientRect().height / parseFloat(getComputedStyle(statusEl).lineHeight));
      const lane1042Rect = document.getElementById("lane-1042").getBoundingClientRect();
      const lane1043Rect = document.getElementById("lane-1043").getBoundingClientRect();
      const lanesRect = document.getElementById("lanes").getBoundingClientRect();
      const legendRect = document.querySelector(".wall-legend").getBoundingClientRect();
      const railRect = document.getElementById("rail-1042").getBoundingClientRect();
      const simTop = Math.round(document.querySelector(".sim-tag").getBoundingClientRect().top);
      const btnsTop = Math.round(document.querySelector(".sim-buttons").getBoundingClientRect().top);
      const mainBtnHeights = [
        ...document.querySelectorAll(".hero-actions .btn, #btnFail, #btnResubmit"),
      ].map(el => Math.round(el.getBoundingClientRect().height));
      const pills = [...document.querySelectorAll("#rail-1042 .pkt")].map(el => {
        const r = el.getBoundingClientRect();
        return {
          top: Math.round(r.top),
          left: Math.round(r.left),
          right: Math.round(r.right),
          inRail: r.left >= railRect.left - 0.5 && r.right <= railRect.right + 0.5,
          spoken: el.textContent.replace(/\s+/g, " ").trim(),
          seq: el.querySelector(".pkt-seq")?.textContent?.trim(),
        };
      });
      const acctNameEl = document.querySelector("#lane-1042 .acct-name");
      const nameNotTruncated = acctNameEl.scrollWidth <= acctNameEl.clientWidth + 1;
      const factsFontPx = Number(parseFloat(getComputedStyle(document.querySelector(".facts")).fontSize).toFixed(2));
      const below11 = [];
      for (const el of document.querySelectorAll("*")) {
        const s = getComputedStyle(el);
        if (s.display === "none" || s.visibility === "hidden" || el.classList.contains("sr-only") || el.classList.contains("ev-full") || el.classList.contains("pause-label")) continue;
        if (![...el.childNodes].some(n => n.nodeType === 3 && n.textContent.trim().length > 0)) continue;
        const r = el.getBoundingClientRect();
        if (r.width <= 1 || r.height <= 1) continue;
        const fs = Number(parseFloat(s.fontSize).toFixed(2));
        if (fs < 11) below11.push({ tag: el.tagName.toLowerCase(), cls: String(el.className || ""), fs });
      }
      return {
        vh: window.innerHeight,
        navHeight: Math.round(navRect.height),
        leadLines,
        factsSingleRow: new Set(factItems).size === 1,
        factsFontPx,
        below11,
        statusLines,
        simTop,
        btnsTop,
        mainBtnHeights,
        nameNotTruncated,
        lane1042Bottom: Math.round(lane1042Rect.bottom),
        lane1043Bottom: Math.round(lane1043Rect.bottom),
        legendBelowLanes: legendRect.top >= lanesRect.bottom - 2,
        pills,
      };
    });

    assert.ok(layout.navHeight <= 56, `${vp.width}x${vp.height}: single-row nav height ${layout.navHeight}px`);
    assert.ok(layout.leadLines <= 3, `${vp.width}x${vp.height}: lead should be <= 3 lines, got ${layout.leadLines}`);
    assert.equal(layout.factsSingleRow, true, `${vp.width}x${vp.height}: facts should fit on one line`);
    assert.ok(layout.factsFontPx >= 11.5, `${vp.width}x${vp.height}: facts should be ~12px, got ${layout.factsFontPx}px`);
    assert.deepEqual(layout.below11, [], `${vp.width}x${vp.height}: no phone text below 11px: ${JSON.stringify(layout.below11)}`);
    assert.ok(layout.statusLines <= 2, `${vp.width}x${vp.height}: status should be <= 2 lines, got ${layout.statusLines}`);
    assert.equal(layout.simTop, beforeFailTop.simTop, `${vp.width}x${vp.height}: Simulation badge must not jump rows`);
    assert.equal(layout.btnsTop, beforeFailTop.btnsTop, `${vp.width}x${vp.height}: controls must not jump vertically`);
    assert.ok(layout.mainBtnHeights.every(h => h >= 44), `${vp.width}x${vp.height}: main buttons >= 44px: ${layout.mainBtnHeights}`);
    assert.equal(layout.nameNotTruncated, true, `${vp.width}x${vp.height}: Northwind must not truncate`);
    assert.equal(layout.legendBelowLanes, true, `${vp.width}x${vp.height}: legend must sit below lanes`);
    assert.equal(layout.pills.length, 4, `${vp.width}x${vp.height}: expected 4 pills in blocked lane`);
    assert.ok(layout.pills.every(p => p.inRail), `${vp.width}x${vp.height}: every pill must stay inside rail`);
    assert.ok(
      Math.max(...layout.pills.map(p => p.top)) - Math.min(...layout.pills.map(p => p.top)) <= 2,
      `${vp.width}x${vp.height}: blocked pills must stay on one row: ${JSON.stringify(layout.pills)}`
    );
    // Strict FIFO DOM reading order: 01 first, then 02, 03, 04 (visual row-reverse puts 01 rightmost at gate).
    assert.deepEqual(layout.pills.map(p => p.seq), ["01", "02", "03", "04"]);
    assert.ok(layout.pills[0].right > layout.pills[3].right, "01 must sit rightmost at the gate visually");
    assert.match(layout.pills[0].spoken, /Failed/i);
    assert.match(layout.pills[1].spoken, /Deferred/i);
    assert.ok(
      layout.lane1042Bottom <= layout.vh && layout.lane1043Bottom <= layout.vh,
      `${vp.width}x${vp.height}: failed 1042 (${layout.lane1042Bottom}) and moving 1043 (${layout.lane1043Bottom}) must fit in ${layout.vh}px`
    );
  }
});

test("facts line spaces words normally on desktop, hides desktop extra on phone, and keeps dot gaps between facts", async t => {
  for (const wideFont of [false, true]) {
    const label = wideFont ? "wide-font" : "default-font";
    const { page } = await openPage(t, `${BASE_PREFIX}/`, { viewport: { width: 1440, height: 900 } });
    if (wideFont) {
      await page.addStyleTag({
        content: `.facts { font-family: "DejaVu Sans", "Liberation Sans", Georgia, serif !important; letter-spacing: 0.025em !important; }`,
      });
      await nextFrame(page);
    }

    const desktop = await page.evaluate(() => {
      const lis = [...document.querySelectorAll(".facts li")];
      const lastLi = lis[lis.length - 1];
      const text1 = lastLi.childNodes[0];
      const extra = lastLi.querySelector(".facts-desktop-extra");
      const text2 = extra?.childNodes[0];

      const rangeRect = (node, start, end) => {
        const r = document.createRange();
        r.setStart(node, start);
        r.setEnd(node, end);
        return r.getBoundingClientRect();
      };

      const runsRect = rangeRect(text1, 0, "Runs".length);
      const locallyStart = text1.nodeValue.indexOf("locally");
      const locallyRect = rangeRect(text1, locallyStart, locallyStart + "locally".length);
      const withoutStart = text2.nodeValue.indexOf("without");
      const withoutRect = rangeRect(text2, withoutStart, withoutStart + "without".length);
      const azureStart = text2.nodeValue.indexOf("Azure");
      const azureRect = rangeRect(text2, azureStart, azureStart + "Azure".length);

      const mitRect = rangeRect(lis[0].firstChild, 0, lis[0].firstChild.nodeValue.length);
      const dbRect = rangeRect(lis[1].firstChild, 0, lis[1].firstChild.nodeValue.length);
      const li0Rect = lis[0].getBoundingClientRect();
      const li1Rect = lis[1].getBoundingClientRect();
      const li2Rect = lis[2].getBoundingClientRect();
      const afterStyles = lis.map(li => {
        const s = getComputedStyle(li, "::after");
        return { content: s.content, marginLeft: s.marginLeft };
      });

      return {
        spaceWidth: locallyRect.left - runsRect.right,
        spaceWidthInSpan: azureRect.left - withoutRect.right,
        gapLocallyToWithout: withoutRect.left - locallyRect.right,
        sameBaseline: Math.abs(locallyRect.top - withoutRect.top) <= 1,
        textContent: lastLi.textContent,
        innerText: lastLi.innerText,
        extraDisplay: getComputedStyle(extra).display,
        dotTail0: li0Rect.right - mitRect.right,
        dotTail1: li1Rect.right - dbRect.right,
        betweenFactsGap: li1Rect.left - li0Rect.right,
        betweenFactsGap12: li2Rect.left - li1Rect.right,
        afterStyles,
      };
    });

    assert.notEqual(desktop.extraDisplay, "none", `${label}: desktop extra is visible at 1440px`);
    assert.ok(desktop.spaceWidth > 0, `${label}: measured font space width must be > 0`);
    assert.ok(
      Math.abs(desktop.gapLocallyToWithout - desktop.spaceWidth) <= 1,
      `${label}: gap between 'locally' and 'without' (${desktop.gapLocallyToWithout.toFixed(2)}px) should match a normal space (${desktop.spaceWidth.toFixed(2)}px)`
    );
    assert.ok(
      Math.abs(desktop.gapLocallyToWithout - desktop.spaceWidthInSpan) <= 1,
      `${label}: gap between 'locally' and 'without' (${desktop.gapLocallyToWithout.toFixed(2)}px) should match 'without Azure' space (${desktop.spaceWidthInSpan.toFixed(2)}px)`
    );
    assert.equal(desktop.textContent, "Runs locally without Azure", `${label}: accessible text has a single space`);
    assert.equal(desktop.innerText, "Runs locally without Azure", `${label}: copied text has a single space and no newline`);
    assert.equal(desktop.sameBaseline, true, `${label}: 'locally' and 'without' share one line`);
    assert.ok(
      Math.abs(desktop.betweenFactsGap - 10) <= 0.5 && desktop.dotTail0 > 10 && Math.abs(desktop.dotTail0 - desktop.dotTail1) <= 0.5,
      `${label}: dot separators keep 10px spacing on both sides (${JSON.stringify(desktop)})`
    );
    assert.ok(
      Math.abs(desktop.betweenFactsGap12 - 10) <= 0.5,
      `${label}: gap between second and third facts keeps 10px spacing (${desktop.betweenFactsGap12})`
    );
    assert.deepEqual(
      desktop.afterStyles,
      [
        { content: '"·"', marginLeft: "10px" },
        { content: '"·"', marginLeft: "10px" },
        { content: "none", marginLeft: "0px" },
      ],
      `${label}: desktop ::after dot content and 10px margin-left`
    );

    await page.setViewportSize({ width: 390, height: 844 });
    await nextFrame(page);
    const phone = await page.evaluate(() => {
      const lis = [...document.querySelectorAll(".facts li")];
      const lastLi = lis[lis.length - 1];
      const extra = lastLi.querySelector(".facts-desktop-extra");
      const r0 = document.createRange();
      r0.setStart(lis[0].firstChild, 0);
      r0.setEnd(lis[0].firstChild, lis[0].firstChild.nodeValue.length);
      const r1 = document.createRange();
      r1.setStart(lis[1].firstChild, 0);
      r1.setEnd(lis[1].firstChild, lis[1].firstChild.nodeValue.length);
      const li0Rect = lis[0].getBoundingClientRect();
      const li1Rect = lis[1].getBoundingClientRect();
      const li2Rect = lis[2].getBoundingClientRect();
      const afterStyles = lis.map(li => {
        const s = getComputedStyle(li, "::after");
        return { content: s.content, marginLeft: s.marginLeft };
      });
      return {
        extraDisplay: getComputedStyle(extra).display,
        innerText: lastLi.innerText,
        singleRow: new Set(lis.map(li => Math.round(li.getBoundingClientRect().top))).size === 1,
        dotTail0: li0Rect.right - r0.getBoundingClientRect().right,
        dotTail1: li1Rect.right - r1.getBoundingClientRect().right,
        betweenFactsGap: li1Rect.left - li0Rect.right,
        betweenFactsGap12: li2Rect.left - li1Rect.right,
        afterStyles,
      };
    });
    assert.equal(phone.extraDisplay, "none", `${label}: desktop extra is hidden at 390px`);
    assert.equal(phone.innerText, "Runs locally", `${label}: phone fact drops 'without Azure' without trailing space`);
    assert.equal(phone.singleRow, true, `${label}: phone facts stay on one row`);
    assert.ok(
      Math.abs(phone.betweenFactsGap - 6) <= 0.5 && phone.dotTail0 > 6 && Math.abs(phone.dotTail0 - phone.dotTail1) <= 0.5,
      `${label}: phone facts keep 6px dot spacing on both sides (${JSON.stringify(phone)})`
    );
    assert.ok(
      Math.abs(phone.betweenFactsGap12 - 6) <= 0.5,
      `${label}: phone gap between second and third facts keeps 6px spacing (${phone.betweenFactsGap12})`
    );
    assert.deepEqual(
      phone.afterStyles,
      [
        { content: '"·"', marginLeft: "6px" },
        { content: '"·"', marginLeft: "6px" },
        { content: "none", marginLeft: "0px" },
      ],
      `${label}: phone ::after dot content and 6px margin-left`
    );
  }
});

test("404.html works two levels deep under /NimBus/ with absolute styles, script, and links", async t => {
  const { page, response, externalRequests, failedAssets } = await openPage(t, `${BASE_PREFIX}/missing/nested/page`, {
    allowNotFound: true,
    colorScheme: "dark",
  });
  assert.equal(response.status(), 404);
  assert.deepEqual(externalRequests, []);
  assert.deepEqual(failedAssets, []);
  assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), "rgb(15, 14, 11)");
  assert.ok(await page.locator("#themeToggle").isVisible());

  const info = await page.evaluate(() => ({
    robots: document.querySelector('meta[name="robots"]')?.getAttribute("content"),
    hasCanonical: Boolean(document.querySelector('link[rel="canonical"]')),
    local: [
      ...[...document.querySelectorAll("link[href]")].map(el => el.getAttribute("href")),
      ...[...document.querySelectorAll("script[src]")].map(el => el.getAttribute("src")),
      ...[...document.querySelectorAll("a[href]")].map(el => el.getAttribute("href")),
    ].filter(h => h && !h.startsWith("https://") && !h.startsWith("#")),
  }));
  assert.equal(info.robots, "noindex");
  assert.equal(info.hasCanonical, false);
  assert.ok(info.local.length >= 8 && info.local.every(h => h.startsWith(`${BASE_PREFIX}/`)));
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
          const s = getComputedStyle(document.querySelector(sel));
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
  assert.deepEqual(await snapshotChrome(`${BASE_PREFIX}/missing/nested/page`, true), indexChrome);
});

test("metadata, canonical, sharing tags, social card dimensions, and every link target exist", async t => {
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
      ogImageWidth: get('meta[property="og:image:width"]'),
      ogImageHeight: get('meta[property="og:image:height"]'),
      ogImageAlt: get('meta[property="og:image:alt"]'),
      twitterCard: get('meta[name="twitter:card"]'),
    };
  });

  assert.ok(meta.title.includes("NimBus") && meta.description?.length > 40);
  assert.equal(meta.canonical, "https://context-and-oss.github.io/NimBus/");
  assert.equal(meta.ogType, "website");
  assert.equal(meta.ogSiteName, "NimBus");
  assert.ok(meta.ogTitle && meta.ogDescription);
  assert.equal(meta.ogUrl, "https://context-and-oss.github.io/NimBus/");
  assert.equal(meta.ogImage, "https://context-and-oss.github.io/NimBus/social-card.png");
  assert.equal(meta.ogImageWidth, "1200");
  assert.equal(meta.ogImageHeight, "630");
  assert.equal(meta.ogImageAlt, EXPECTED_OG_IMAGE_ALT);
  assert.equal(meta.twitterCard, "summary_large_image");

  const cardPng = await readFile(path.join(siteDir, "social-card.png"));
  assert.deepEqual([...cardPng.subarray(0, 8)], [137, 80, 78, 71, 13, 10, 26, 10], "site/social-card.png must be a valid PNG");
  assert.equal(cardPng.readUInt32BE(16), 1200, "site/social-card.png width must be 1200");
  assert.equal(cardPng.readUInt32BE(20), 630, "site/social-card.png height must be 630");

  for (const [urlPath, allowNotFound] of [
    [`${BASE_PREFIX}/`, false],
    [`${BASE_PREFIX}/missing/nested/page`, true],
  ]) {
    const { page: p } = await openPage(t, urlPath, { allowNotFound });
    const links = await p.evaluate(() =>
      [...document.querySelectorAll("a[href]")].map(a => ({
        raw: a.getAttribute("href"),
        resolved: a.href,
        inRunLocally: Boolean(a.closest("#run-locally")),
        inBehind: Boolean(a.closest("#behind")),
        inFooter: Boolean(a.closest("footer.site-footer")),
      }))
    );
    for (const { raw, resolved, inRunLocally, inBehind, inFooter } of links) {
      if (raw.startsWith("#")) {
        assert.ok(await p.locator(`[id="${raw.slice(1)}"]`).count(), `${urlPath}: missing anchor ${raw}`);
        continue;
      }
      const target = new URL(resolved);
      if (target.origin !== origin) {
        const isApprovedScopedExternal =
          (inRunLocally && target.href === "https://www.youtube.com/watch?v=jZ99gbYZLqU") ||
          (inBehind && target.href === "https://contextand.com/about-us/get-in-touch") ||
          (inFooter && target.href === "https://www.nuget.org/packages?q=Akaule.NimBus");
        assert.ok(
          target.hostname === "github.com" || isApprovedScopedExternal,
          `${urlPath}: unexpected external link ${target.href}`
        );
        continue;
      }
      assert.ok(target.pathname.startsWith(`${BASE_PREFIX}/`), `${urlPath}: local link outside /NimBus/: ${raw}`);
      const rel = target.pathname.slice(BASE_PREFIX.length + 1);
      if (rel === "" || rel === "index.html") {
        assert.ok(await exists(path.join(siteDir, "index.html")));
      } else if (rel === "docs/") {
        assert.ok(SIDEBAR_DOC_IDS.has("README"));
      } else if (rel.startsWith("docs/")) {
        assert.ok(SIDEBAR_DOC_IDS.has(rel.slice("docs/".length).replace(/\/$/, "")), `${urlPath}: doc id not in sidebars.js: ${raw}`);
      } else {
        const cleanRel = rel.endsWith("/") ? `${rel}index.html` : rel;
        assert.ok(await exists(path.join(siteDir, cleanRel)), `${urlPath}: missing target in site/: ${raw}`);
      }
    }
  }
});

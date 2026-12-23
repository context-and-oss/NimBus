// From website/ after npm ci and npx playwright install chromium.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { access, readFile } from "node:fs/promises";
import http from "node:http";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

const repoRoot = fileURLToPath(new URL("../../", import.meta.url));
const siteNextDir = path.join(repoRoot, "site-next");
const siteDir = path.join(repoRoot, "site");
const docsDir = path.join(repoRoot, "docs");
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
  const { allowNotFound = false, ...contextOptions } = options;
  const page = await browser.newPage(contextOptions);
  t.after(() => page.close());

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

  const pushBlock = workflow.match(/push:\r?\n[\s\S]*?(?=\r?\n  pull_request:)/)?.[0];
  assert.ok(pushBlock, "push trigger block not found in pages.yml");
  assert.equal(pushBlock.includes("site-next"), false, "push.paths must not trigger deploy for site-next");

  const prBlock = workflow.match(/pull_request:\r?\n[\s\S]*?(?=\r?\n  workflow_dispatch:)/)?.[0];
  assert.ok(prBlock, "pull_request trigger block not found in pages.yml");
  assert.ok(prBlock.includes('"site-next/**"'), "pull_request.paths must include site-next/**");

  const assembleBlock = workflow.match(/- name: Assemble the site[\s\S]*?(?=\r?\n      - uses:)/)?.[0];
  assert.ok(assembleBlock, "Assemble the site step not found in pages.yml");
  assert.ok(assembleBlock.includes("cp -r site/. _site/"), "Assemble step must copy site/");
  assert.equal(assembleBlock.includes("site-next"), false, "Assemble step must never copy site-next");
});

test("site-next README is concise and documents local preview and removal at switch", async () => {
  const readme = await readFile(path.join(siteNextDir, "README.md"), "utf8");
  const lines = readme.trimEnd().split(/\r?\n/);
  assert.ok(lines.length <= 14, `README should be ~10 lines, got ${lines.length}`);
  assert.match(readme, /\/NimBus\//, "README should show local preview with the /NimBus/ prefix");
  assert.match(readme, /switch/i, "README should explain that site-next disappears with the switch");
});

test("index.html and 404.html make no requests to external hosts and use system fonts only", async t => {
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
  assert.match(tokensCss, /html\s*\{[^}]*background:\s*#f4f2ea/i, "tokens.css must declare a plain light ground fallback for old browsers");
  assert.match(tokensCss, /html\s*\{[^}]*color:\s*#1a1814/i, "tokens.css must declare a plain dark ink fallback for old browsers");
});

for (const jsEnabled of [true, false]) {
  test(`no sideways scrolling at 320, 390, 768 and 1440px (js=${jsEnabled}) on index and 404`, async t => {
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
        const overflow = await page.evaluate(() => ({
          scrollWidth: document.documentElement.scrollWidth,
          innerWidth: window.innerWidth,
        }));
        assert.ok(
          overflow.scrollWidth <= overflow.innerWidth,
          `${urlPath} overflowed at ${width}px (js=${jsEnabled}): ${overflow.scrollWidth} > ${overflow.innerWidth}`
        );
      }
    }
  });
}

// Compute WCAG 2.1 contrast for every visible text-bearing element and state mark in a theme.
async function checkContrast(page, label) {
  const failures = await page.evaluate(() => {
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
        const bg = parseColor(getComputedStyle(cur).backgroundColor);
        if (bg && bg.a > 0) chain.push(bg);
        cur = cur.parentElement;
      }
      let result = { r: 255, g: 255, b: 255, a: 1 };
      for (let i = chain.length - 1; i >= 0; i--) {
        result = composite(chain[i], result);
      }
      return result;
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
    const checked = new Set();
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    let node;
    while ((node = walker.nextNode())) {
      if (!node.nodeValue || !node.nodeValue.trim()) continue;
      const el = node.parentElement;
      if (!el || checked.has(el)) continue;
      checked.add(el);

      const style = getComputedStyle(el);
      if (style.display === "none" || style.visibility === "hidden" || Number(style.opacity) === 0) continue;
      if (el.closest(".skip-link") && document.activeElement !== el.closest(".skip-link")) continue;
      if (el.getAttribute("aria-hidden") === "true" && el.classList.contains("brand-dot")) continue;
      const rect = el.getBoundingClientRect();
      if (rect.width === 0 || rect.height === 0) continue;

      const fgRaw = parseColor(style.color);
      const bg = effectiveBackground(el);
      if (!fgRaw) continue;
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
    return { checkedCount: checked.size, bad };
  });

  assert.ok(failures.checkedCount >= 10, `${label}: expected at least 10 visible text elements checked`);
  assert.deepEqual(failures.bad, [], `${label}: WCAG AA contrast failures`);
}

for (const colorScheme of ["dark", "light"]) {
  test(`every text and state colour passes computed WCAG AA in ${colorScheme} theme`, async t => {
    const { page } = await openPage(t, `${BASE_PREFIX}/`, { colorScheme, viewport: { width: 1280, height: 900 } });

    // Confirm all four state marks are present and visible on the sample page.
    for (const state of ["moving", "deferred", "failed", "completed"]) {
      const mark = page.locator(`.state-mark[data-state="${state}"]`);
      assert.ok(await mark.isVisible(), `state mark ${state} must be visible`);
    }

    await checkContrast(page, `index (${colorScheme})`);

    // Also verify skip link contrast when focused.
    await page.locator(".skip-link").focus();
    await checkContrast(page, `index focused skip-link (${colorScheme})`);

    // Also verify 404 page contrast.
    const { page: page404 } = await openPage(t, `${BASE_PREFIX}/missing/nested/page`, {
      allowNotFound: true,
      colorScheme,
      viewport: { width: 1280, height: 900 },
    });
    await checkContrast(page404, `404 (${colorScheme})`);
  });
}

test("theme follows system without JS, persists choice without flash, and can return to system", async t => {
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

  // With JavaScript: switch dark -> light (remembered across reload without flash) -> back to dark (returns to system).
  const { page } = await openPage(t, `${BASE_PREFIX}/`, { colorScheme: "dark" });
  const toggle = page.locator("#themeToggle");
  assert.ok(await toggle.isVisible(), "theme toggle is visible with JS");
  assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), null);
  assert.equal(await page.evaluate(() => localStorage.getItem("nimbus-theme")), null);

  await toggle.click();
  assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), "light");
  assert.equal(await page.evaluate(() => localStorage.getItem("nimbus-theme")), "light");
  assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), "rgb(244, 242, 234)");

  // Confirm theme-init.js runs synchronously in <head> before stylesheets/body to prevent flash.
  const initInHead = await page.evaluate(() => {
    const headScripts = [...document.head.querySelectorAll("script")];
    return headScripts.some(s => s.getAttribute("src")?.endsWith("theme-init.js") && !s.defer && !s.async);
  });
  assert.ok(initInHead, "theme-init.js must be a synchronous script in <head>");

  await page.reload();
  assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), "light");
  assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), "rgb(244, 242, 234)");

  // Clicking again chooses dark, which matches system -> clears stored override so system decides again.
  await toggle.click();
  assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), null);
  assert.equal(await page.evaluate(() => localStorage.getItem("nimbus-theme")), null);

  // Now changing OS scheme to light must switch the page automatically.
  await page.emulateMedia({ colorScheme: "light" });
  assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), "rgb(244, 242, 234)");
});

test("keyboard navigation reaches skip link, primary links, and theme switch", async t => {
  const { page } = await openPage(t, `${BASE_PREFIX}/`, { colorScheme: "dark" });

  await page.keyboard.press("Tab");
  const skip = page.locator(".skip-link");
  assert.ok(await skip.evaluate(el => el === document.activeElement), "first Tab focuses skip link");
  const skipBox = await skip.boundingBox();
  assert.ok(skipBox && skipBox.y >= 0, "focused skip link moves into view");

  // Tab through header links until theme toggle is reached.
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
  await page.keyboard.press("Space");
  assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), null);

  // Activate skip link via Enter and confirm hash moves to #main.
  await skip.focus();
  await page.keyboard.press("Enter");
  assert.equal(new URL(page.url()).hash, "#main");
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

  // Styled by tokens.css (dark ground, not unstyled white).
  assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), "rgb(15, 14, 11)");
  assert.ok(await page.locator("#themeToggle").isVisible(), "theme toggle works on deep 404");

  // Uses /NimBus/ absolute paths for local links and assets, and noindex.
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

test("metadata, canonical, sharing tags, and every link target exist after the switch", async t => {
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
  assert.ok(await exists(path.join(siteDir, "social-card.png")), "og:image target must exist in site/");

  // Verify every internal link on index.html and 404.html points to an existing target.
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
        assert.ok(
          target.hostname === "github.com",
          `${urlPath}: unexpected external link host ${target.href}`
        );
        continue;
      }
      assert.ok(target.pathname.startsWith(`${BASE_PREFIX}/`), `${urlPath}: local link outside /NimBus/: ${raw}`);
      const rel = target.pathname.slice(BASE_PREFIX.length + 1);
      if (rel === "" || rel === "index.html") {
        assert.ok(await exists(path.join(siteNextDir, "index.html")));
      } else if (rel === "docs/") {
        assert.ok(await exists(docsDir), "docs/ directory must exist");
      } else if (rel.startsWith("docs/")) {
        const docSlug = rel.slice("docs/".length).replace(/\/$/, "");
        const docFound =
          (await exists(path.join(docsDir, `${docSlug}.md`))) ||
          (await exists(path.join(docsDir, docSlug, "index.md")));
        assert.ok(docFound, `${urlPath}: doc target does not exist in docs/: ${raw}`);
      } else {
        const cleanRel = rel.endsWith("/") ? path.join(rel, "index.html") : rel;
        const found = (await exists(path.join(siteNextDir, cleanRel))) || (await exists(path.join(siteDir, cleanRel)));
        assert.ok(found, `${urlPath}: link target does not exist in site-next/ or site/: ${raw}`);
      }
    }
  }
});

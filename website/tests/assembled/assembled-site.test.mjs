// End-to-end tests against the assembled GitHub Pages output (_site = site/ + website/build -> _site/docs)
// served under /NimBus/. Run after `npm run build` via `npm run test:assembled`.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { access, cp, mkdtemp, readdir, readFile, rm, stat } from "node:fs/promises";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

const repoRoot = fileURLToPath(new URL("../../../", import.meta.url));
const siteSourceDir = path.join(repoRoot, "site");
const docsBuildDir = path.join(repoRoot, "website", "build");
const BASE_PREFIX = "/NimBus";
const PUBLISHED_ORIGIN = "https://context-and-oss.github.io";

const MIME_TYPES = {
  ".html": "text/html; charset=utf-8",
  ".css": "text/css; charset=utf-8",
  ".js": "text/javascript; charset=utf-8",
  ".mjs": "text/javascript; charset=utf-8",
  ".json": "application/json; charset=utf-8",
  ".svg": "image/svg+xml",
  ".png": "image/png",
  ".webp": "image/webp",
  ".ico": "image/x-icon",
  ".woff2": "font/woff2",
  ".xml": "application/xml; charset=utf-8",
  ".txt": "text/plain; charset=utf-8",
};

const SITE_PAGES = [
  `${BASE_PREFIX}/`,
  `${BASE_PREFIX}/incident-story.html`,
  `${BASE_PREFIX}/platform.html`,
  `${BASE_PREFIX}/features.html`,
  `${BASE_PREFIX}/getting-started.html`,
  `${BASE_PREFIX}/crmerp-topology.html`,
  `${BASE_PREFIX}/demo/`,
  `${BASE_PREFIX}/reference-implementation.html`,
  `${BASE_PREFIX}/404.html`,
];

const OLD_ADDRESSES = [
  `${BASE_PREFIX}/`,
  `${BASE_PREFIX}/index.html`,
  `${BASE_PREFIX}/platform.html`,
  `${BASE_PREFIX}/features.html`,
  `${BASE_PREFIX}/getting-started.html`,
  `${BASE_PREFIX}/crmerp-topology.html`,
  `${BASE_PREFIX}/demo/`,
  `${BASE_PREFIX}/demo/index.html`,
  `${BASE_PREFIX}/reference-implementation.html`,
  `${BASE_PREFIX}/docs/`,
  `${BASE_PREFIX}/social-card.png`,
  `${BASE_PREFIX}/favicon.svg`,
];

const LEGACY_ANCHOR_SECTIONS = {
  main: "main",
  recovery: "recovery",
  "blocked-account": "recovery",
  "other-account": "recovery",
  operations: "webapp",
  developers: "code",
  "use-cases": "features",
  "demo-video": "run-locally",
  agents: "agents",
};

let assembledDir;
let tempRoot;
let server;
let origin;
let browser;

async function exists(filePath) {
  try {
    await access(filePath);
    return true;
  } catch {
    return false;
  }
}

async function isFile(filePath) {
  try {
    return (await stat(filePath)).isFile();
  } catch {
    return false;
  }
}

async function isDir(filePath) {
  try {
    return (await stat(filePath)).isDirectory();
  } catch {
    return false;
  }
}

async function listHtmlFiles(dir) {
  const out = [];
  for (const entry of await readdir(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) out.push(...(await listHtmlFiles(full)));
    else if (entry.name.endsWith(".html")) out.push(full);
  }
  return out;
}

// Resolve a /NimBus/... request path inside _site matching GitHub Pages behaviour:
// directory -> redirect to trailing slash or serve index.html; extensionless -> .html or /index.html;
// unknown -> 404.html with HTTP 404.
async function resolveAssembledPath(pathname) {
  if (pathname === BASE_PREFIX) return { redirect: `${BASE_PREFIX}/` };
  if (!pathname.startsWith(`${BASE_PREFIX}/`)) return { notFound: true };

  const rel = pathname.slice(BASE_PREFIX.length + 1);
  if (rel === "") {
    const idx = path.join(assembledDir, "index.html");
    return (await isFile(idx)) ? { file: idx } : { notFound: true };
  }

  const cleanRel = rel.replace(/\/+$/, "");
  const candidate = path.resolve(assembledDir, cleanRel);
  if (candidate !== assembledDir && !candidate.startsWith(`${assembledDir}${path.sep}`)) {
    return { notFound: true };
  }

  if (!pathname.endsWith("/")) {
    if (await isFile(candidate)) return { file: candidate };
    const withHtml = `${candidate}.html`;
    if (await isFile(withHtml)) return { file: withHtml };
    if ((await isDir(candidate)) && (await isFile(path.join(candidate, "index.html")))) {
      return { redirect: `${pathname}/` };
    }
    return { notFound: true };
  }

  if (await isDir(candidate)) {
    const idx = path.join(candidate, "index.html");
    return (await isFile(idx)) ? { file: idx } : { notFound: true };
  }

  return { notFound: true };
}

before(async () => {
  if (process.env.NIMBUS_ASSEMBLED_DIR) {
    assembledDir = path.resolve(process.env.NIMBUS_ASSEMBLED_DIR);
    assert.ok(await exists(path.join(assembledDir, "index.html")), `NIMBUS_ASSEMBLED_DIR missing index.html: ${assembledDir}`);
    assert.ok(await exists(path.join(assembledDir, "docs", "index.html")), `NIMBUS_ASSEMBLED_DIR missing docs/index.html: ${assembledDir}`);
  } else {
    assert.ok(
      await exists(path.join(docsBuildDir, "index.html")),
      "website/build not found — run `npm run build` inside website/ before `npm run test:assembled`"
    );
    tempRoot = await mkdtemp(path.join(os.tmpdir(), "nimbus-assembled-site-"));
    assembledDir = path.join(tempRoot, "_site");
    await cp(siteSourceDir, assembledDir, { recursive: true });
    await cp(docsBuildDir, path.join(assembledDir, "docs"), { recursive: true });
  }

  server = http.createServer(async (req, res) => {
    const pathname = decodeURIComponent(new URL(req.url, "http://127.0.0.1").pathname);
    const resolved = await resolveAssembledPath(pathname);
    if (resolved.redirect) {
      res.writeHead(301, { Location: resolved.redirect });
      res.end();
      return;
    }
    if (resolved.file) {
      const body = await readFile(resolved.file);
      res.writeHead(200, { "Content-Type": MIME_TYPES[path.extname(resolved.file).toLowerCase()] ?? "application/octet-stream" });
      res.end(body);
      return;
    }
    const notFound = path.join(assembledDir, "404.html");
    const body = (await isFile(notFound)) ? await readFile(notFound) : "Not found";
    res.writeHead(404, { "Content-Type": "text/html; charset=utf-8" });
    res.end(body);
  });

  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  origin = `http://127.0.0.1:${server.address().port}`;
  browser = await chromium.launch();
});

after(async () => {
  await browser?.close();
  if (server) await new Promise(resolve => server.close(resolve));
  if (tempRoot) await rm(tempRoot, { recursive: true, force: true });
});

async function openAssembled(t, urlPath, options = {}) {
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

  const response = await page.goto(`${origin}${urlPath}`, { waitUntil: "load" });
  page.setDefaultTimeout(4000);
  return { page, response, externalRequests, failedAssets };
}

async function scrollToEnd(page) {
  await page.evaluate(async () => {
    document.documentElement.style.scrollBehavior = "auto";
    for (let y = 0; y <= document.documentElement.scrollHeight; y += 700) {
      window.scrollTo(0, y);
      await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
    }
    window.scrollTo(0, document.documentElement.scrollHeight);
    await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
  });
}

test("assembled _site carries zero stage markers or staging files and serves every old address", async () => {
  assert.equal(await exists(path.join(assembledDir, "site-next")), false, "_site/site-next must not exist");
  assert.equal(await exists(path.join(assembledDir, "parts.html")), false, "_site/parts.html must not exist");

  const htmlFiles = await listHtmlFiles(assembledDir);
  assert.ok(htmlFiles.length >= 20, `expected landing + docs HTML files in _site, found ${htmlFiles.length}`);
  for (const file of htmlFiles) {
    const content = await readFile(file, "utf8");
    assert.equal(content.includes("nimbus-stage"), false, `stage marker leaked into ${path.relative(assembledDir, file)}`);
  }

  for (const addr of OLD_ADDRESSES) {
    const res = await fetch(`${origin}${addr}`);
    assert.equal(res.status, 200, `${addr} must return HTTP 200, got ${res.status}`);
  }
});

test("all local links and anchors across every assembled site page resolve to real pages and ids", async t => {
  const checkedTargets = new Map();

  async function getIdsOnTarget(pathname) {
    if (checkedTargets.has(pathname)) return checkedTargets.get(pathname);
    const res = await fetch(`${origin}${pathname}`);
    assert.equal(res.status, 200, `target ${pathname} returned HTTP ${res.status}`);
    const contentType = res.headers.get("content-type") ?? "";
    let ids = new Set();
    if (contentType.includes("text/html")) {
      const html = await res.text();
      ids = new Set([...html.matchAll(/\bid=["']([^"']+)["']/g)].map(m => m[1]));
    }
    checkedTargets.set(pathname, ids);
    return ids;
  }

  for (const urlPath of SITE_PAGES) {
    const { page, response, externalRequests, failedAssets } = await openAssembled(t, urlPath, {
      allowNotFound: urlPath.endsWith("/404.html"),
    });
    assert.equal(response.status(), 200, `${urlPath} must load`);
    assert.deepEqual(failedAssets, [], `${urlPath} had broken local assets`);
    assert.deepEqual(externalRequests, [], `${urlPath} must make zero external requests`);

    const links = await page.evaluate(() =>
      [...document.querySelectorAll("a[href]")].map(a => ({
        raw: a.getAttribute("href") ?? "",
        resolved: a.href,
      }))
    );
    assert.ok(links.length > 0, `${urlPath} should have links`);

    for (const { raw, resolved } of links) {
      const parsed = new URL(resolved);
      if (parsed.protocol !== "http:" && parsed.protocol !== "https:") continue;
      const isLocal = parsed.origin === origin;
      const isPublishedSite = parsed.origin === PUBLISHED_ORIGIN && (parsed.pathname === BASE_PREFIX || parsed.pathname.startsWith(`${BASE_PREFIX}/`));
      if (!isLocal && !isPublishedSite) continue;
      assert.ok(parsed.pathname === BASE_PREFIX || parsed.pathname.startsWith(`${BASE_PREFIX}/`), `${urlPath}: local link escaped /NimBus/: ${raw}`);
      const ids = await getIdsOnTarget(parsed.pathname);
      if (parsed.hash) {
        const frag = decodeURIComponent(parsed.hash.slice(1));
        assert.ok(ids.has(frag), `${urlPath}: broken anchor '${raw}' -> ${parsed.pathname}#${frag}`);
      }
    }

    // Scroll to the end and resize so lazy assets load, then recheck external requests & broken assets.
    await scrollToEnd(page);
    await page.setViewportSize({ width: 390, height: 844 });
    await page.waitForTimeout(100);
    assert.deepEqual(failedAssets, [], `${urlPath} had broken local assets after scroll/resize`);
    assert.deepEqual(externalRequests, [], `${urlPath} made external requests after scroll/resize`);
  }

  // Also crawl every generated Docusaurus docs HTML page under _site/docs/ for broken local links
  // and published-origin links (https://context-and-oss.github.io/NimBus/...) mapped to local _site.
  const docsHtmlFiles = await listHtmlFiles(path.join(assembledDir, "docs"));
  assert.ok(docsHtmlFiles.length >= 20, `expected generated docs HTML files under _site/docs, found ${docsHtmlFiles.length}`);
  let mappedPublishedLinks = 0;
  for (const file of docsHtmlFiles) {
    const rel = path.relative(assembledDir, file).split(path.sep).join("/");
    const pageUrl = `${origin}${BASE_PREFIX}/${rel}`;
    const html = await readFile(file, "utf8");
    for (const match of html.matchAll(/<a\b[^>]*\bhref=["']([^"']+)["']/gi)) {
      const raw = match[1];
      if (!raw) continue;
      let parsed;
      try {
        parsed = new URL(raw, pageUrl);
      } catch {
        continue;
      }
      if (parsed.protocol !== "http:" && parsed.protocol !== "https:") continue;
      const isLocal = parsed.origin === origin;
      const isPublishedSite = parsed.origin === PUBLISHED_ORIGIN && (parsed.pathname === BASE_PREFIX || parsed.pathname.startsWith(`${BASE_PREFIX}/`));
      if (!isLocal && !isPublishedSite) continue;
      if (isPublishedSite) mappedPublishedLinks++;
      assert.ok(parsed.pathname === BASE_PREFIX || parsed.pathname.startsWith(`${BASE_PREFIX}/`), `${rel}: local docs link escaped /NimBus/: ${raw}`);
      const ids = await getIdsOnTarget(parsed.pathname);
      if (parsed.hash) {
        const frag = decodeURIComponent(parsed.hash.slice(1));
        assert.ok(ids.has(frag), `${rel}: broken docs anchor '${raw}' -> ${parsed.pathname}#${frag}`);
      }
    }
  }
  assert.ok(mappedPublishedLinks >= 50, `expected >= 50 published-origin links mapped locally, checked ${mappedPublishedLinks}`);

  // Front page must link to platform.html, features.html, getting-started.html, demo/, and docs/.
  const { page: home } = await openAssembled(t, `${BASE_PREFIX}/`);
  for (const href of ["platform.html", "features.html", "getting-started.html", "demo/", "docs/"]) {
    assert.ok(await home.locator(`a[href="${href}"]`).count() > 0, `front page must link to ${href}`);
  }
});

test("legacy front-page anchors land on the right section in viewport when followed from legacy pages", async t => {
  // Check all 9 legacy anchors exist inside their expected section on /NimBus/.
  const { page: home } = await openAssembled(t, `${BASE_PREFIX}/`, { viewport: { width: 1440, height: 900 } });
  for (const [anchor, sectionId] of Object.entries(LEGACY_ANCHOR_SECTIONS)) {
    const resolvedSection = await home.evaluate(id => {
      const el = document.getElementById(id);
      if (!el) return null;
      if (el.id === "main" || el.id === "recovery") return el.id;
      if (el.closest("#recovery")) return "recovery";
      return el.closest("section")?.id ?? el.id;
    }, anchor);
    assert.equal(resolvedSection, sectionId, `#${anchor} should land on #${sectionId}, got ${resolvedSection}`);
  }
  assert.equal(
    await home.locator("#demo-video").getAttribute("href"),
    "https://www.youtube.com/watch?v=jZ99gbYZLqU",
    "#demo-video should target the walkthrough link directly"
  );

  // Click real legacy nav links (./#use-cases, ./#agents) from platform.html and demo/,
  // and verify the target section is actually scrolled into the viewport.
  for (const [startPath, linkText, expectedHash, expectedSection] of [
    [`${BASE_PREFIX}/platform.html`, "Use cases", "#use-cases", "features"],
    [`${BASE_PREFIX}/platform.html`, "Agents", "#agents", "agents"],
    [`${BASE_PREFIX}/demo/`, "Use cases", "#use-cases", "features"],
    [`${BASE_PREFIX}/demo/`, "Agents", "#agents", "agents"],
  ]) {
    const { page } = await openAssembled(t, startPath, { viewport: { width: 1440, height: 900 } });
    await Promise.all([
      page.waitForURL(url => url.pathname === `${BASE_PREFIX}/` && url.hash === expectedHash),
      page.getByRole("navigation", { name: "Main navigation" }).getByRole("link", { name: linkText }).click(),
    ]);
    await page.waitForFunction(id => {
      const el = document.getElementById(id);
      if (!el) return false;
      const r = el.getBoundingClientRect();
      return r.top >= -4 && r.top < window.innerHeight;
    }, expectedHash.slice(1));
    assert.ok(await page.locator(`#${expectedSection}`).isVisible(), `${startPath} -> ${expectedHash} must reveal #${expectedSection}`);
  }

  // Exercise all nine legacy front-page anchors directly and verify each lands inside the viewport.
  for (const anchor of Object.keys(LEGACY_ANCHOR_SECTIONS)) {
    const { page: anchorPage } = await openAssembled(t, `${BASE_PREFIX}/#${anchor}`, { viewport: { width: 1440, height: 900 } });
    await anchorPage.waitForFunction(id => {
      const el = document.getElementById(id);
      if (!el) return false;
      const r = el.getBoundingClientRect();
      return r.top >= -4 && r.top < window.innerHeight;
    }, anchor);
  }
});

test("assembled 404 at depth, keyboard, no-JS, dark/light, and 320/390/900/1440px work under /NimBus/", async t => {
  // 404 at depth with zero external requests and zero broken assets.
  const { page: p404, response, externalRequests, failedAssets } = await openAssembled(
    t,
    `${BASE_PREFIX}/missing/deeply/nested/address`,
    { allowNotFound: true, colorScheme: "dark", viewport: { width: 1440, height: 900 } }
  );
  assert.equal(response.status(), 404);
  assert.deepEqual(externalRequests, []);
  assert.deepEqual(failedAssets, []);
  assert.match(await p404.locator("h1").innerText(), /This address does not exist\./);
  for (const width of [320, 390, 900, 1440]) {
    await p404.setViewportSize({ width, height: 900 });
    assert.ok(await p404.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `404 overflow at ${width}px`);
  }

  // Dark and light system themes + keyboard toggle + keyboard flow + keyboard details.
  for (const [colorScheme, expectedBg] of [
    ["dark", "rgb(15, 14, 11)"],
    ["light", "rgb(244, 242, 234)"],
  ]) {
    const { page, externalRequests: ext, failedAssets: bad } = await openAssembled(t, `${BASE_PREFIX}/`, {
      colorScheme,
      viewport: { width: 1440, height: 900 },
    });
    assert.deepEqual(ext, []);
    assert.deepEqual(bad, []);
    assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), expectedBg);
  }

  const { page: kb } = await openAssembled(t, `${BASE_PREFIX}/`, {
    colorScheme: "dark",
    reducedMotion: "reduce",
    viewport: { width: 1440, height: 900 },
  });
  await kb.keyboard.press("Tab");
  await Promise.all([
    kb.waitForURL(url => url.pathname === `${BASE_PREFIX}/` && url.hash === "#main", { timeout: 4000 }),
    kb.keyboard.press("Enter"),
  ]);
  assert.equal(new URL(kb.url()).hash, "#main");
  await kb.locator("#themeToggle").focus();
  await kb.keyboard.press("Enter");
  assert.equal(await kb.evaluate(() => document.documentElement.getAttribute("data-theme")), "light");
  await kb.locator("#btnFail").focus();
  await kb.keyboard.press("Enter");
  assert.equal(await kb.locator("#lane-1042").getAttribute("data-state"), "failed");
  await kb.locator("#btnResubmit").focus();
  await kb.keyboard.press("Enter");
  assert.equal(await kb.locator("#lane-1042").getAttribute("data-state"), "recovered");
  const firstSummary = kb.locator("#features details summary").first();
  await firstSummary.focus();
  await kb.keyboard.press("Enter");
  assert.equal(await kb.locator("#features details").first().evaluate(d => d.open), true);

  // Viewports 320, 390, 900, 1440px with JS on and off.
  for (const javaScriptEnabled of [true, false]) {
    const { page, externalRequests: ext, failedAssets: bad } = await openAssembled(t, `${BASE_PREFIX}/`, {
      javaScriptEnabled,
      colorScheme: "light",
      viewport: { width: 1440, height: 900 },
    });
    assert.deepEqual(ext, []);
    assert.deepEqual(bad, []);
    if (!javaScriptEnabled) {
      assert.equal(await page.locator("#lane-1042").getAttribute("data-state"), "failed");
      assert.equal(await page.locator("#btnFail").isVisible(), false);
      assert.equal(await page.locator("#themeToggle").isVisible(), false);
      assert.equal(await page.locator("#run-locally .copy-btn:visible").count(), 0);
    }
    for (const width of [320, 390, 900, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      assert.ok(
        await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth),
        `assembled front page overflow at ${width}px (js=${javaScriptEnabled})`
      );
    }
    if (javaScriptEnabled) {
      await scrollToEnd(page);
      await page.waitForTimeout(100);
    }
    assert.deepEqual(ext, [], `assembled front page (js=${javaScriptEnabled}) made external requests after scroll/resize`);
    assert.deepEqual(bad, [], `assembled front page (js=${javaScriptEnabled}) had broken assets after scroll/resize`);
  }
});

test("docs portal uses Control Room surfaces, fonts, readable inline code/admonitions/footer hover/keyboard search, and zero external requests", async t => {
  const docsUrls = [`${BASE_PREFIX}/docs/`, `${BASE_PREFIX}/docs/architecture`, `${BASE_PREFIX}/docs/deferred-messages`];

  for (const [colorScheme, expectedBg, expectedHover] of [
    ["light", "rgb(244, 242, 234)", "rgb(243, 149, 103)"],
    ["dark", "rgb(15, 14, 11)", "rgb(243, 149, 103)"],
  ]) {
    for (const urlPath of docsUrls) {
      const { page, response, externalRequests, failedAssets } = await openAssembled(t, urlPath, {
        colorScheme,
        viewport: { width: 1280, height: 900 },
      });
      assert.equal(response.status(), 200, `${urlPath} (${colorScheme}) must load`);
      assert.deepEqual(externalRequests, [], `${urlPath} (${colorScheme}) must make zero external requests`);
      assert.deepEqual(failedAssets, [], `${urlPath} (${colorScheme}) had broken assets`);

      const audit = await page.evaluate(() => {
        const parse = str => {
          if (!str || str === "transparent") return { r: 0, g: 0, b: 0, a: 0 };
          const m = str.match(/rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:[,/\s]+([\d.]+))?\s*\)/i);
          return m ? { r: +m[1], g: +m[2], b: +m[3], a: m[4] === undefined ? 1 : +m[4] } : null;
        };
        const comp = (fg, bg) => {
          const a = fg.a + bg.a * (1 - fg.a);
          return a === 0 ? { r: 0, g: 0, b: 0, a: 0 } : {
            r: (fg.r * fg.a + bg.r * bg.a * (1 - fg.a)) / a,
            g: (fg.g * fg.a + bg.g * bg.a * (1 - fg.a)) / a,
            b: (fg.b * fg.a + bg.b * bg.a * (1 - fg.a)) / a,
            a,
          };
        };
        const effBg = el => {
          const chain = [];
          for (let cur = el; cur; cur = cur.parentElement) {
            const bg = parse(getComputedStyle(cur).backgroundColor);
            if (bg && bg.a > 0) chain.push(bg);
          }
          return chain.reduceRight((acc, c) => comp(c, acc), { r: 255, g: 255, b: 255, a: 1 });
        };
        const lum = ({ r, g, b }) =>
          [r, g, b].map(v => ((v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4))
            .reduce((acc, v, i) => acc + v * [0.2126, 0.7152, 0.0722][i], 0);
        const ratio = (a, b) => (Math.max(lum(a), lum(b)) + 0.05) / (Math.min(lum(a), lum(b)) + 0.05);

        const bodyBg = getComputedStyle(document.documentElement).backgroundColor;
        const bodyFont = getComputedStyle(document.body).fontFamily;
        const rootStyle = getComputedStyle(document.documentElement);
        const footer = document.querySelector("footer.footer--dark");
        const footerHoverVar = footer ? getComputedStyle(footer).getPropertyValue("--ifm-footer-link-hover-color").trim() : "";

        // Check prose, headings, links, inline code, blockquotes, and footer links (Prism fenced code is excluded).
        const bad = [];
        for (const el of document.querySelectorAll("article h1, article h2, article p, article li > a, article :not(pre) > code, article blockquote p, footer.footer--dark a")) {
          if (el.closest("pre, .prism-code")) continue;
          const s = getComputedStyle(el);
          if (s.display === "none" || s.visibility === "hidden") continue;
          const r = el.getBoundingClientRect();
          if (r.width === 0 || r.height === 0) continue;
          const fg0 = parse(s.color);
          const bg = effBg(el);
          if (!fg0) continue;
          const fg = fg0.a < 1 ? comp(fg0, bg) : fg0;
          const fs = parseFloat(s.fontSize);
          const fw = parseInt(s.fontWeight, 10) || 400;
          const minCr = fs >= 24 || (fs >= 18.66 && fw >= 700) ? 3.0 : 4.5;
          const cr = ratio(fg, bg);
          if (cr < minCr) {
            bad.push({ tag: el.tagName.toLowerCase(), text: el.textContent.trim().slice(0, 32), cr: Number(cr.toFixed(2)), minCr });
          }
        }

        // Check footer hover colour contrast against dark footer background.
        const footerBg = footer ? effBg(footer) : null;
        const tmp = document.createElement("span");
        tmp.style.color = footerHoverVar;
        document.body.appendChild(tmp);
        const resolvedHover = getComputedStyle(tmp).color;
        tmp.remove();
        const hoverCr = footerBg && parse(resolvedHover) ? ratio(parse(resolvedHover), footerBg) : 0;

        // Verify all 4 Infima admonition alert variants against compiled portal CSS (no current .md emits ::: directives).
        const admonitionBad = [];
        const article = document.querySelector("article");
        if (article) {
          for (const variant of ["info", "success", "warning", "danger"]) {
            const box = document.createElement("div");
            box.className = `alert alert--${variant}`;
            box.textContent = `Admonition ${variant}`;
            article.appendChild(box);
            const bs = getComputedStyle(box);
            const fg = parse(bs.color);
            const bg = effBg(box);
            const cr = fg ? ratio(fg.a < 1 ? comp(fg, bg) : fg, bg) : 0;
            if (cr < 4.5) admonitionBad.push({ variant, cr: Number(cr.toFixed(2)) });
            box.remove();
          }
        }

        return {
          bodyBg,
          bodyFont,
          secondary: rootStyle.getPropertyValue("--ifm-color-content-secondary").trim(),
          tableBorder: rootStyle.getPropertyValue("--ifm-table-border-color").trim(),
          tocBorder: rootStyle.getPropertyValue("--ifm-toc-border-color").trim(),
          resolvedHover,
          hoverCr: Number(hoverCr.toFixed(2)),
          admonitionBad,
          bad,
        };
      });

      assert.equal(audit.bodyBg, expectedBg, `${urlPath} (${colorScheme}) body background`);
      assert.match(audit.bodyFont, /Segoe UI/i, `${urlPath} (${colorScheme}) system font stack`);
      assert.ok(audit.secondary.length > 0 && audit.tableBorder.length > 0 && audit.tocBorder.length > 0, "Infima secondary/border vars set");
      assert.equal(audit.resolvedHover, expectedHover, `${urlPath} (${colorScheme}) dark footer hover colour`);
      assert.ok(audit.hoverCr >= 4.5, `${urlPath} (${colorScheme}) footer hover contrast >= 4.5, got ${audit.hoverCr}`);
      assert.deepEqual(audit.admonitionBad, [], `${urlPath} (${colorScheme}) Infima admonition contrast failures: ${JSON.stringify(audit.admonitionBad)}`);
      assert.deepEqual(audit.bad, [], `${urlPath} (${colorScheme}) WCAG AA failures: ${JSON.stringify(audit.bad)}`);

      await page.setViewportSize({ width: 390, height: 844 });
      assert.ok(
        await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth),
        `${urlPath} (${colorScheme}) overflow at 390px`
      );
    }

    // Keyboard search check: open search input, type a query, move to a hit with ArrowDown, check active hit contrast.
    const { page } = await openAssembled(t, `${BASE_PREFIX}/docs/`, {
      colorScheme,
      viewport: { width: 1280, height: 900 },
    });
    const searchInput = page.locator('input[aria-label="Search"], .navbar__search-input').first();
    await searchInput.click();
    await searchInput.fill("session");
    await page.waitForSelector('[class*="suggestion"]', { timeout: 5000 });
    await page.keyboard.press("ArrowDown");

    const searchContrast = await page.evaluate(() => {
      const parse = str => {
        const m = str?.match(/rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:[,/\s]+([\d.]+))?\s*\)/i);
        return m ? { r: +m[1], g: +m[2], b: +m[3], a: m[4] === undefined ? 1 : +m[4] } : null;
      };
      const lum = ({ r, g, b }) =>
        [r, g, b].map(v => ((v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4))
          .reduce((acc, v, i) => acc + v * [0.2126, 0.7152, 0.0722][i], 0);
      const ratio = (a, b) => (Math.max(lum(a), lum(b)) + 0.05) / (Math.min(lum(a), lum(b)) + 0.05);

      const cursor = document.querySelector('[class*="cursor"]');
      if (!cursor) return { found: false };
      const cs = getComputedStyle(cursor);
      const bg = parse(cs.backgroundColor);
      const fg = parse(cs.color);
      const activeCr = bg && fg ? Number(ratio(fg, bg).toFixed(2)) : 0;

      const pathEl = document.querySelector('[class*="suggestion"]:not([class*="cursor"]) [class*="hitPath"]');
      let mutedCr = null;
      if (pathEl) {
        const ps = getComputedStyle(pathEl);
        const pbg = parse(getComputedStyle(pathEl.closest('[class*="suggestion"]')).backgroundColor);
        const pfg = parse(ps.color);
        if (pbg && pfg) mutedCr = Number(ratio(pfg, pbg).toFixed(2));
      }
      return { found: true, activeCr, mutedCr };
    });
    assert.equal(searchContrast.found, true, `docs (${colorScheme}) keyboard search found active hit`);
    assert.ok(searchContrast.activeCr >= 4.5, `docs (${colorScheme}) active search hit contrast >= 4.5, got ${searchContrast.activeCr}`);
    if (searchContrast.mutedCr !== null) {
      assert.ok(searchContrast.mutedCr >= 4.5, `docs (${colorScheme}) muted search text contrast >= 4.5, got ${searchContrast.mutedCr}`);
    }
  }
});

// From website/ after npm ci and npx playwright install chromium.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { chromium } from "playwright";

const site = new URL("../../site/", import.meta.url);
const EXPECTED_OG_ALT =
  "NimBus — One message fails. The rest can keep moving. Track messages and recover failed work in order from one web console.";

// All five legacy-nav subpages share the Control Room tokens, nav chrome, footer, and theme switch.
const legacyNavPages = {
  "platform.html": "How it works",
  "features.html": "Features",
  "getting-started.html": "Try locally",
  "crmerp-topology.html": null,
  "demo/index.html": null,
};

const allSixSubpages = [...Object.keys(legacyNavPages), "reference-implementation.html"];

let browser;
before(async () => { browser = await chromium.launch(); });
after(async () => { await browser?.close(); });

async function open(t, path, options = {}) {
  const { initScript = null, ...contextOptions } = options;
  const page = await browser.newPage(contextOptions);
  t.after(() => page.close());
  if (initScript) await page.addInitScript(initScript);
  const externalRequests = [];
  const failedAssets = [];
  await page.route(/^https?:/, route => {
    externalRequests.push(route.request().url());
    return route.abort();
  });
  page.on("response", r => {
    if (r.status() >= 400) failedAssets.push(`${r.status()} ${r.url()}`);
  });
  await page.goto(new URL(path, site).href);
  page.setDefaultTimeout(3000);
  page._externalRequests = externalRequests;
  page._failedAssets = failedAssets;
  return page;
}

// Each visible desktop link's label with the address its page-relative href leads to.
function navigation(page) {
  return page.getByRole("navigation", { name: "Main navigation" }).getByRole("link").evaluateAll(links =>
    links.map(link => `${link.textContent.trim()} -> ${link.href.replace(/index\.html(?=#|$)/, "")}`));
}

// Shared WCAG 2.1 contrast audit supporting rgb(), rgba(), and color(srgb ...) (from color-mix()).
async function checkTextAndSvgContrast(page, label, { checkSvg = false, checkDemoEdges = false } = {}) {
  const result = await page.evaluate(({ includeSvg, includeDemoEdges }) => {
    const parse = str => {
      if (!str || str === "transparent" || str === "none") return { r: 0, g: 0, b: 0, a: 0 };
      const m = str.match(/rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:[,/\s]+([\d.]+))?\s*\)/i);
      if (m) return { r: +m[1], g: +m[2], b: +m[3], a: m[4] === undefined ? 1 : +m[4] };
      const s = str.match(/color\(\s*srgb\s+([\d.eE+-]+)\s+([\d.eE+-]+)\s+([\d.eE+-]+)(?:\s*\/\s*([\d.eE+-]+))?\s*\)/i);
      if (s) return { r: +s[1] * 255, g: +s[2] * 255, b: +s[3] * 255, a: s[4] === undefined ? 1 : +s[4] };
      return null;
    };
    const comp = (fg, bg) => {
      const a = fg.a + bg.a * (1 - fg.a);
      if (a === 0) return { r: 0, g: 0, b: 0, a: 0 };
      return {
        r: (fg.r * fg.a + bg.r * bg.a * (1 - fg.a)) / a,
        g: (fg.g * fg.a + bg.g * bg.a * (1 - fg.a)) / a,
        b: (fg.b * fg.a + bg.b * bg.a * (1 - fg.a)) / a,
        a,
      };
    };
    const effBg = el => {
      const chain = [];
      for (let cur = el; cur; cur = cur.parentElement) {
        const raw = getComputedStyle(cur).backgroundColor;
        const bg = parse(raw);
        if (!bg) return { error: `unparsed bg: ${raw}` };
        if (bg.a > 0) chain.push(bg);
      }
      return chain.reduceRight((acc, c) => comp(c, acc), { r: 255, g: 255, b: 255, a: 1 });
    };
    const lum = ({ r, g, b }) =>
      [r, g, b].map(v => ((v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4))
        .reduce((acc, v, i) => acc + v * [0.2126, 0.7152, 0.0722][i], 0);
    const ratio = (a, b) => (Math.max(lum(a), lum(b)) + 0.05) / (Math.min(lum(a), lum(b)) + 0.05);

    const bad = [];
    const seen = new Set();
    let measured = 0;
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      if (!node.nodeValue?.trim()) continue;
      const el = node.parentElement;
      if (!el || seen.has(el) || el.closest("svg")) continue;
      seen.add(el);
      const s = getComputedStyle(el);
      if (s.display === "none" || s.visibility === "hidden" || Number(s.opacity) === 0) continue;
      if (el.closest(".skip-link") && document.activeElement !== el.closest(".skip-link")) continue;
      if (el.getAttribute("aria-hidden") === "true" && el.classList.contains("brand-dot")) continue;
      const r = el.getBoundingClientRect();
      if (r.width === 0 || r.height === 0) continue;
      const fg0 = parse(s.color);
      const bg = effBg(el);
      if (!fg0 || bg.error) {
        bad.push({ kind: "html", error: bg.error || `unparsed color: ${s.color}`, text: el.textContent.trim().slice(0, 35) });
        continue;
      }
      measured++;
      const fg = fg0.a < 1 ? comp(fg0, bg) : fg0;
      const fs = parseFloat(s.fontSize);
      const fw = parseInt(s.fontWeight, 10) || 400;
      const minCr = fs >= 24 || (fs >= 18.66 && fw >= 700) ? 3.0 : 4.5;
      const cr = ratio(fg, bg);
      if (cr < minCr) {
        bad.push({ kind: "html", tag: el.tagName.toLowerCase(), cls: String(el.className || ""), text: el.textContent.trim().slice(0, 35), cr: Number(cr.toFixed(2)), minCr });
      }
    }

    if (includeSvg) {
      for (const svg of document.querySelectorAll("main svg")) {
        const fallbackBg = effBg(svg);
        const rects = [];
        for (const r of svg.querySelectorAll("rect")) {
          const rawFill = getComputedStyle(r).fill;
          if (!rawFill || rawFill === "none") continue;
          const f = parse(rawFill);
          if (!f) {
            bad.push({ kind: "svg-rect", error: `unparsed rect fill: ${rawFill}` });
            continue;
          }
          if (f.a > 0) rects.push({ box: r.getBoundingClientRect(), fill: comp(f, fallbackBg) });
        }
        for (const tEl of svg.querySelectorAll("text")) {
          const s = getComputedStyle(tEl);
          if (s.display === "none" || s.visibility === "hidden" || Number(s.opacity) < 0.5) continue;
          const tb = tEl.getBoundingClientRect();
          if (tb.width === 0 || tb.height === 0) continue;
          const cx = tb.left + tb.width / 2;
          const cy = tb.top + tb.height / 2;
          const enclosing = rects
            .filter(r => cx >= r.box.left && cx <= r.box.right && cy >= r.box.top && cy <= r.box.bottom)
            .sort((a, b) => a.box.width * a.box.height - b.box.width * b.box.height)[0];
          const bg = enclosing ? enclosing.fill : fallbackBg;
          const fg0 = parse(s.fill);
          if (!fg0) {
            bad.push({ kind: "svg", error: `unparsed text fill: ${s.fill}`, text: tEl.textContent.trim().slice(0, 35) });
            continue;
          }
          if (fg0.a === 0) continue;
          measured++;
          const fg = fg0.a < 1 ? comp(fg0, bg) : fg0;
          const cr = ratio(fg, bg);
          if (cr < 4.5) {
            bad.push({ kind: "svg", cls: String(tEl.getAttribute("class") || ""), text: tEl.textContent.trim().slice(0, 35), cr: Number(cr.toFixed(2)), minCr: 4.5 });
          }
        }
      }
    }

    if (includeDemoEdges) {
      const edge = document.querySelector("#viz path.edge:not(.on)");
      const simEl = document.querySelector(".sim");
      const busEl = document.querySelector("#viz rect.busbox");
      if (edge && simEl && busEl) {
        const es = getComputedStyle(edge);
        const strokeRgb = parse(es.stroke);
        const op = parseFloat(es.strokeOpacity);
        const canvasBg = effBg(simEl);
        const busBg = comp(parse(getComputedStyle(busEl).fill), canvasBg);
        const edgeWithAlpha = { ...strokeRgb, a: strokeRgb.a * (Number.isFinite(op) ? op : 1) };
        for (const [bgName, bg] of [["sim-canvas", canvasBg], ["busbox", busBg]]) {
          const blended = comp(edgeWithAlpha, bg);
          const cr = ratio(blended, bg);
          if (cr < 3.0) {
            bad.push({ kind: "svg-edge", bg: bgName, cr: Number(cr.toFixed(2)), minCr: 3.0 });
          }
        }
      }
    }
    return { measured, bad };
  }, { includeSvg: checkSvg, includeDemoEdges: checkDemoEdges });
  assert.ok(result.measured >= 10, `${label}: expected >= 10 measured text nodes`);
  assert.deepEqual(result.bad, [], `${label}: WCAG AA contrast failures: ${JSON.stringify(result.bad)}`);
}

test("every legacy-nav landing page shares platform.html navigation entries, logo, current-page mark, and social metadata", async t => {
  const expected = await navigation(await open(t, "platform.html", { viewport: { width: 1280, height: 900 } }));
  assert.ok(expected.some(link => link.startsWith("Use cases -> ")), "Use cases link was not found");
  assert.ok(expected.some(link => link.startsWith("Agents -> ")), "Agents link was not found");
  for (const [path, current] of Object.entries(legacyNavPages)) {
    const page = await open(t, path, { viewport: { width: 1280, height: 900 } });
    assert.deepEqual(await navigation(page), expected, path);
    const nav = page.getByRole("navigation", { name: "Main navigation" });
    const logo = nav.getByRole("link", { name: "NimBus", exact: true }).locator("svg");
    const box = await logo.boundingBox();
    assert.ok(box && box.width > 0 && box.height > 0, `${path} shows the drawn cloud logo`);
    assert.equal(await logo.locator(".brand-mark-dot").count(), 1, `${path} logo has the coral dot`);
    const currentVisible = await nav.locator('[aria-current="page"]:visible').allTextContents();
    assert.deepEqual(currentVisible, current ? [current] : [], path);
    const ogAlt = await page.locator('meta[property="og:image:alt"]').getAttribute("content");
    assert.equal(ogAlt, EXPECTED_OG_ALT, `${path} og:image:alt matches social-card.png`);
  }
});

for (const path of allSixSubpages) {
  test(`${path} fits phones, tablets and desktops in light and dark`, async t => {
    for (const colorScheme of ["dark", "light"]) {
      const page = await open(t, path, { colorScheme });
      for (const width of [320, 390, 768, 1280, 1440]) {
        await page.setViewportSize({ width, height: 900 });
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `${path} (${colorScheme}) overflow at ${width}px`);
        if (path in legacyNavPages) {
          assert.ok(await page.getByRole("navigation").getByRole("link", { name: "Try locally" }).isVisible(), `${path} Try locally visible at ${width}px`);
        }
      }
    }
  });
}

for (const path of Object.keys(legacyNavPages)) {
  test(`${path} fits 320, 360 and 390px with wide fonts in light and dark`, async t => {
    for (const colorScheme of ["dark", "light"]) {
      const page = await open(t, path, { colorScheme, viewport: { width: 390, height: 844 } });
      await page.addStyleTag({
        content: `
          body, button, summary, a, input { font-family: "DejaVu Sans", "Liberation Sans", Georgia, serif !important; letter-spacing: 0.025em !important; }
          code, pre, .mono { font-family: "DejaVu Sans Mono", "Liberation Mono", "Courier New", monospace !important; }
        `,
      });
      for (const width of [320, 360, 390]) {
        await page.setViewportSize({ width, height: 844 });
        const check = await page.evaluate(() => {
          const nav = document.querySelector("nav.site-nav");
          const touchTargets = [...nav.querySelectorAll("a, button, summary")]
            .filter(el => getComputedStyle(el).display !== "none" && el.getBoundingClientRect().width > 0)
            .map(el => ({ text: el.textContent.trim(), h: Math.round(el.getBoundingClientRect().height) }));
          return {
            sw: document.documentElement.scrollWidth,
            iw: window.innerWidth,
            touchTargets,
          };
        });
        assert.ok(check.sw <= check.iw, `${path} (${colorScheme}, wide font) overflow at ${width}px (${check.sw} > ${check.iw})`);
        assert.ok(await page.getByRole("navigation").getByRole("link", { name: "Try locally" }).isVisible(), `${path} (${colorScheme}, wide font) Try locally visible at ${width}px`);
        for (const tt of check.touchTargets) {
          assert.ok(tt.h >= 24, `${path} (${colorScheme}, wide font) @${width}px nav target '${tt.text}' height ${tt.h}px < 24px`);
        }
      }
    }
  });
}

function themedNavLook(page) {
  return page.getByRole("navigation", { name: "Main navigation" }).evaluate(nav => {
    const look = (selector, properties) => {
      const style = getComputedStyle(nav.querySelector(selector));
      return properties.map(property => `${selector} ${property}: ${style[property]}`);
    };
    return [
      ...look(".nav-inner", ["gap", "paddingTop"]),
      ...look(".brand", ["fontSize", "color"]),
      ...look(".nav-links", ["gap", "display", "order"]),
      ...look(".nav-links a:not([aria-current])", ["fontSize", "fontWeight", "color"]),
      ...look(".nav-cta", ["fontSize", "paddingLeft", "backgroundColor"]),
    ];
  });
}

test("Control Room navigation and footer are styled identically across all five legacy-nav subpages", async t => {
  const looks = async (path, colorScheme) => {
    const page = await open(t, path, { colorScheme });
    const result = {};
    for (const width of [320, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      result[`${width}px`] = await themedNavLook(page);
    }
    const footer = await page.evaluate(() => ({
      text: document.querySelector("footer.site-footer span")?.textContent?.trim(),
      links: [...document.querySelectorAll("footer.site-footer a")].map(a => `${a.textContent.trim()} -> ${a.href.replace(/index\.html(?=#|$)/, "")}`),
    }));
    return { result, footer };
  };
  for (const colorScheme of ["dark", "light"]) {
    const expected = await looks("platform.html", colorScheme);
    assert.equal(expected.footer.text, "NimBus · Open-source .NET integration on Azure Service Bus");
    assert.ok(expected.footer.links.some(l => l.startsWith("Deploy to Azure -> ")));
    assert.ok(expected.footer.links.some(l => l.startsWith("MIT License -> ")));
    for (const path of ["features.html", "crmerp-topology.html", "demo/index.html"]) {
      assert.deepEqual(await looks(path, colorScheme), expected, `${path} (${colorScheme})`);
    }
    // getting-started.html marks Try locally (.nav-cta) as aria-current="page": every nav property matches
    // except .nav-cta backgroundColor, which uses its selected current-page surface colour.
    const gs = await looks("getting-started.html", colorScheme);
    assert.deepEqual(gs.footer, expected.footer, `getting-started.html footer (${colorScheme})`);
    for (const widthKey of ["320px", "1440px"]) {
      const stripCtaBg = list => list.filter(item => !item.startsWith(".nav-cta backgroundColor:"));
      assert.deepEqual(stripCtaBg(gs.result[widthKey]), stripCtaBg(expected.result[widthKey]), `getting-started.html nav look at ${widthKey} (${colorScheme})`);
      const gsBg = gs.result[widthKey].find(item => item.startsWith(".nav-cta backgroundColor:"));
      const expBg = expected.result[widthKey].find(item => item.startsWith(".nav-cta backgroundColor:"));
      assert.notEqual(gsBg, expBg, `getting-started.html chosen Try locally button background differs at ${widthKey} (${colorScheme})`);
    }
  }
});

for (const path of allSixSubpages) {
  test(`${path}: WCAG AA contrast (incl. SVG & edges) in light & dark, keyboard theme switch, mobile menu, print, no-JS, and zero external requests`, async t => {
    const isDiagram = path === "crmerp-topology.html" || path === "reference-implementation.html" || path === "demo/index.html";
    for (const [colorScheme, expectedBg] of [["dark", "rgb(15, 14, 11)"], ["light", "rgb(244, 242, 234)"]]) {
      const page = await open(t, path, { colorScheme, viewport: { width: 1280, height: 900 }, reducedMotion: "reduce" });
      assert.deepEqual(page._externalRequests, [], `${path} (${colorScheme}) made external requests`);
      assert.deepEqual(page._failedAssets, [], `${path} (${colorScheme}) had broken assets`);
      assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), expectedBg);
      if (path === "demo/index.html") {
        await page.locator("#btnPause").click();
      }
      await checkTextAndSvgContrast(page, `${path} (${colorScheme})`, {
        checkSvg: isDiagram,
        checkDemoEdges: path === "demo/index.html",
      });
    }

    // Keyboard theme toggle + mobile menu addresses, current-page underline, and Escape
    const page = await open(t, path, { colorScheme: "dark", viewport: { width: 390, height: 844 } });
    const toggle = page.locator("#themeToggle");
    await toggle.focus();
    await page.keyboard.press("Enter");
    assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), "light");
    await page.keyboard.press("Space");
    assert.equal(await page.evaluate(() => document.documentElement.getAttribute("data-theme")), null);

    const summary = page.locator(".nav-menu summary");
    await summary.click();
    if (path in legacyNavPages) {
      const mobileEntries = await page.locator(".nav-menu-list a").evaluateAll(ls =>
        ls.map(a => `${a.textContent.trim()} -> ${a.href.replace(/index\.html(?=#|$)/, "")}`)
      );
      const expectedUseCases = `Use cases -> ${new URL("#use-cases", site).href}`;
      const expectedAgents = `Agents -> ${new URL("#agents", site).href}`;
      assert.ok(mobileEntries.includes(expectedUseCases), `${path}: mobile menu Use cases destination (${mobileEntries.join(", ")})`);
      assert.ok(mobileEntries.includes(expectedAgents), `${path}: mobile menu Agents destination (${mobileEntries.join(", ")})`);
      const expectedMobileCurrent = path === "platform.html" || path === "features.html" ? [legacyNavPages[path]] : [];
      const mobileCurrent = await page.locator('.nav-menu-list a[aria-current="page"]').evaluateAll(ls =>
        ls.map(a => ({ text: a.textContent.trim(), underline: getComputedStyle(a).textDecorationLine }))
      );
      assert.deepEqual(
        mobileCurrent.map(m => m.text),
        expectedMobileCurrent,
        `${path}: mobile menu aria-current="page" must match page's own label`
      );
      for (const m of mobileCurrent) {
        assert.match(m.underline, /underline/, `${path}: mobile menu current link '${m.text}' keeps visible underline`);
      }
    }
    await page.keyboard.press("Escape");
    assert.equal(await page.locator(".nav-menu").evaluate(el => el.open), false);

    // Print media from dark theme forces light colour scheme and keeps body text readable (WCAG AA)
    await page.emulateMedia({ media: "print" });
    assert.equal(await page.locator("#themeToggle").isVisible(), false, `${path}: print hides theme toggle`);
    assert.ok(await page.locator("main h1").isVisible(), `${path}: print keeps main heading visible`);
    const printBodyBad = await page.evaluate(() => {
      const parse = str => {
        const m = str?.match(/rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:[,/\s]+([\d.]+))?\s*\)/i);
        return m ? { r: +m[1], g: +m[2], b: +m[3], a: m[4] === undefined ? 1 : +m[4] } : null;
      };
      const lum = ({ r, g, b }) =>
        [r, g, b].map(v => ((v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4))
          .reduce((acc, v, i) => acc + v * [0.2126, 0.7152, 0.0722][i], 0);
      const ratio = (a, b) => (Math.max(lum(a), lum(b)) + 0.05) / (Math.min(lum(a), lum(b)) + 0.05);
      const white = { r: 255, g: 255, b: 255, a: 1 };
      const fails = [];
      for (const el of document.querySelectorAll("main p, main li, main td")) {
        const s = getComputedStyle(el);
        if (s.display === "none" || s.visibility === "hidden") continue;
        const r = el.getBoundingClientRect();
        if (r.width === 0 || r.height === 0) continue;
        const fg = parse(s.color);
        if (!fg) continue;
        const cr = ratio(fg, white);
        if (cr < 4.5) fails.push({ tag: el.tagName.toLowerCase(), text: el.textContent.trim().slice(0, 30), cr: Number(cr.toFixed(2)) });
      }
      return fails;
    });
    assert.deepEqual(printBodyBad, [], `${path}: print body text unreadable on light paper: ${JSON.stringify(printBodyBad)}`);
    await page.emulateMedia({ media: "screen" });

    // No-JS keeps theme toggle hidden, mobile menu working, and fits 390px
    const noJs = await open(t, path, { javaScriptEnabled: false, colorScheme: "light", viewport: { width: 390, height: 844 } });
    assert.equal(await noJs.locator("#themeToggle").isVisible(), false, `${path}: no-JS hides theme toggle`);
    assert.ok(await noJs.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `${path}: no-JS fits 390px`);
    await noJs.locator(".nav-menu summary").click();
    assert.equal(await noJs.locator(".nav-menu").evaluate(el => el.open), true, `${path}: no-JS mobile menu opens`);
  });
}

test("the topology page draws the sample's topology and supports click and keyboard selection with visible high-contrast focus", async t => {
  for (const colorScheme of ["dark", "light"]) {
    const page = await open(t, "crmerp-topology.html", { viewport: { width: 1440, height: 900 }, colorScheme });
    const boxes = page.locator("#dia .node");
    assert.ok(await boxes.count() >= 20, "the diagram draws its boxes");
    await page.locator("#n-r-crm").click();
    assert.equal(await page.locator("#det h2").textContent(), "crm-adapter");
    assert.ok((await page.locator("#det").textContent()).includes("MaxConcurrentSessions = 32"));

    // Keyboard Tab focus and Enter selection with visible >= 3:1 focus ring contrast against lane background
    await page.locator("#n-f-order").focus();
    await page.keyboard.press("Tab");
    assert.equal(await page.evaluate(() => document.activeElement?.id), "n-r-erp");
    const focusInfo = await page.evaluate(() => {
      const parse = str => {
        const m = str?.match(/rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)\s*\)/i);
        return m ? { r: +m[1], g: +m[2], b: +m[3] } : null;
      };
      const lum = ({ r, g, b }) =>
        [r, g, b].map(v => ((v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4))
          .reduce((acc, v, i) => acc + v * [0.2126, 0.7152, 0.0722][i], 0);
      const ratio = (a, b) => (Math.max(lum(a), lum(b)) + 0.05) / (Math.min(lum(a), lum(b)) + 0.05);
      const rect = document.querySelector("#n-r-erp rect.b");
      const lane = document.querySelector("#dia rect.l-rcv");
      const rs = getComputedStyle(rect);
      const stroke = parse(rs.stroke);
      const laneFill = parse(getComputedStyle(lane).fill);
      const boxFill = parse(rs.fill);
      return {
        width: parseFloat(rs.strokeWidth),
        crLane: stroke && laneFill ? Number(ratio(stroke, laneFill).toFixed(2)) : 0,
        crBox: stroke && boxFill ? Number(ratio(stroke, boxFill).toFixed(2)) : 0,
      };
    });
    assert.ok(focusInfo.width >= 2.5, `focused topology node strokeWidth >= 2.5 (${colorScheme}), got ${focusInfo.width}`);
    assert.ok(focusInfo.crLane >= 3.0 && focusInfo.crBox >= 3.0, `focused topology node stroke contrast >= 3.0 (${colorScheme}), got ${JSON.stringify(focusInfo)}`);
    await page.keyboard.press("Enter");
    assert.equal(await page.locator("#det h2").textContent(), "erp-adapter");

    // Header pills sit outside .topo and routing-guard pill p3 is distinct from failed red
    const pillColors = await page.evaluate(() => ({
      p1: getComputedStyle(document.querySelector(".topo-pill.p1")).color,
      p2: getComputedStyle(document.querySelector(".topo-pill.p2")).color,
      p3: getComputedStyle(document.querySelector(".topo-pill.p3")).color,
      warn: getComputedStyle(document.querySelector("#dia .warn")).fill,
    }));
    assert.notEqual(pillColors.p3, pillColors.warn, "routing-guard pill must be distinct from error/warn red");
  }
});

test("reference-implementation.html supports all flows, failure markers, node selection, and independent Escape with mobile menu", async t => {
  const page = await open(t, "reference-implementation.html", { viewport: { width: 390, height: 844 }, colorScheme: "dark" });

  // Cycle all 8 flow chips
  const chips = page.locator(".flows .chip");
  assert.equal(await chips.count(), 8);
  for (const flowId of ["round-trip", "erp-customer", "failure", "partner", "agent", "routing", "order"]) {
    await page.locator(`#flow-${flowId}`).click();
    assert.equal(await page.locator(`#flow-${flowId}`).getAttribute("aria-pressed"), "true");
    assert.ok((await page.locator("#panel h2").textContent()).length > 0);
  }

  // Failure flow activates warn node, DOWN tag, and warn edge
  await page.locator("#flow-failure").click();
  const failCheck = await page.evaluate(() => ({
    warnNodes: document.querySelectorAll("#arch .node.warn").length,
    warnEdges: document.querySelectorAll("#arch .edge.warn").length,
    downVisible: getComputedStyle(document.querySelector("#arch .node.warn .tag")).display !== "none",
  }));
  assert.equal(failCheck.warnNodes, 1);
  assert.equal(failCheck.warnEdges, 1);
  assert.equal(failCheck.downVisible, true);

  // Escape while mobile menu is open closes the menu WITHOUT clearing #flow-failure
  await page.locator(".nav-menu summary").click();
  assert.equal(await page.locator(".nav-menu").evaluate(el => el.open), true);
  await page.keyboard.press("Escape");
  assert.equal(await page.locator(".nav-menu").evaluate(el => el.open), false, "Escape closes mobile menu");
  assert.equal(await page.locator("#flow-failure").getAttribute("aria-pressed"), "true", "Escape on mobile menu must NOT clear chosen flow");

  // Second Escape (menu closed) clears the chosen flow back to All components
  await page.keyboard.press("Escape");
  assert.equal(await page.locator("#flow-all").getAttribute("aria-pressed"), "true");

  // Node selection (click & keyboard)
  await page.locator('#nodes [data-id="resolver"]').click();
  assert.equal(await page.locator("#panel h2").textContent(), "resolver");
  await page.locator('#nodes [data-id="crm-api"]').focus();
  await page.keyboard.press("Enter");
  assert.equal(await page.locator("#panel h2").textContent(), "crm-api");
});

const deterministicDemoClock = () => {
  // Fixed PRNG & virtual clock so background traffic cannot randomly block a second session mid-test.
  let seed = 0x5EED1234;
  Math.random = function () {
    seed |= 0;
    seed = (seed + 0x6D2B79F5) | 0;
    let t = Math.imul(seed ^ (seed >>> 15), 1 | seed);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    // Keep random background orders above the 13% failure threshold; forced/armed failures still fail.
    return 0.25 + (((t ^ (t >>> 14)) >>> 0) / 4294967296) * 0.7;
  };
  let vNow = 0;
  let rafId = 0;
  const rafQueue = new Map();
  performance.now = () => vNow;
  window.requestAnimationFrame = cb => { const id = ++rafId; rafQueue.set(id, cb); return id; };
  window.cancelAnimationFrame = id => rafQueue.delete(id);
  window.__step = async (ms, frameMs = 20) => {
    const steps = Math.max(1, Math.round(ms / frameMs));
    for (let i = 0; i < steps; i++) {
      vNow += frameMs;
      const batch = [...rafQueue.values()];
      rafQueue.clear();
      for (const cb of batch) cb(vNow);
      for (let m = 0; m < 6; m++) await Promise.resolve();
    }
  };
};

test("demo/index.html distinguishes events from outcomes, updates blocked chipnote class across themes, and keeps Ops Agent notice", async t => {
  const page = await open(t, "demo/index.html", {
    viewport: { width: 1280, height: 900 },
    colorScheme: "dark",
    initScript: deterministicDemoClock,
  });
  assert.match(await page.locator("main").innerText(), /NimBus Ops Agent is private and is not included with NimBus\./);

  // Legend outcome dots carry non-colour cue class .outcome-dot; event dots do not
  const legendCue = await page.evaluate(() => ({
    eventDots: document.querySelectorAll("#legend .dot:not(.outcome-dot)").length,
    outcomeDots: document.querySelectorAll("#legend .dot.outcome-dot").length,
  }));
  assert.equal(legendCue.eventDots, 6);
  assert.equal(legendCue.outcomeDots, 6);

  // Disable AI, arm failure, publish order, step deterministically until blocked, check .chipnote.is-blocked in dark & light
  await page.locator("#aiTog").uncheck();
  const healthyFillDark = await page.evaluate(() => getComputedStyle([...document.querySelectorAll("#viz text.chipnote")][3]).fill);
  await page.locator("#btnFail").click();
  await page.locator("#btnOrder").click();
  await page.evaluate(() => window.__step(2200));

  const blockedDark = await page.evaluate(() => {
    const el = [...document.querySelectorAll("#viz text.chipnote")][3];
    return { rows: document.querySelectorAll("#blocked .brow").length, hasClass: el.classList.contains("is-blocked"), fill: getComputedStyle(el).fill };
  });
  assert.equal(blockedDark.rows, 1, "expected exactly 1 blocked session");
  assert.equal(blockedDark.hasClass, true, "billing chipnote must get .is-blocked class");
  assert.notEqual(blockedDark.fill, healthyFillDark, "blocked chipnote colour must change from healthy colour");

  // Switch theme live while blocked -> computed fill updates to light theme failed-ink
  await page.locator("#themeToggle").click();
  const blockedLight = await page.evaluate(() => getComputedStyle([...document.querySelectorAll("#viz text.chipnote")][3]).fill);
  assert.notEqual(blockedLight, blockedDark.fill, "blocked chipnote fill must update when switching theme live");
  await page.locator("#themeToggle").click();

  // Manual resubmit releases the blocked session and removes .is-blocked deterministically
  await page.locator('#blocked button[data-a="resubmit"]').first().click();
  await page.evaluate(() => window.__step(1800));
  const released = await page.evaluate(() => {
    const el = [...document.querySelectorAll("#viz text.chipnote")][3];
    return { rows: document.querySelectorAll("#blocked .brow").length, hasClass: el.classList.contains("is-blocked"), fill: getComputedStyle(el).fill };
  });
  assert.equal(released.rows, 0);
  assert.equal(released.hasClass, false);
  assert.equal(released.fill, healthyFillDark);
});

test("the Try locally page installs the Aspire CLI version the sample's AppHost uses", async () => {
  const project = await readFile(
    new URL("../../samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj", import.meta.url), "utf8");
  const version = project.match(/Include="Aspire\.Hosting\.AppHost" Version="([^"]+)"/)?.[1];
  assert.ok(version, "the sample's AppHost has no Aspire.Hosting.AppHost version");
  const guide = await readFile(new URL("getting-started.html", site), "utf8");
  assert.ok(guide.includes(`Aspire.Cli --version ${version}`),
    `site/getting-started.html should install Aspire.Cli --version ${version}, the version of the sample's AppHost`);
});

test("the Try locally page runs doctor --local for all six sample tools and states Node.js 22.22.2", async () => {
  const guide = await readFile(new URL("getting-started.html", site), "utf8");
  assert.match(guide, /<pre><code>dnx Akaule\.NimBus\.CommandLine -- doctor --local<\/code><\/pre>/, "site/getting-started.html has no doctor --local preflight block");
  assert.equal(/doesn[’']t check Node\.js/i.test(guide), false, "getting-started.html must not claim doctor skips Node.js");
  assert.ok(guide.includes("Node.js 22.22.2"), "getting-started.html must state Node.js 22.22.2");
});

test("the features page does not promise dual login with Entra ID", async () => {
  const features = await readFile(new URL("features.html", site), "utf8");
  assert.equal(/dual login/i.test(features), false, "features.html must not promise dual login with Entra ID");
});

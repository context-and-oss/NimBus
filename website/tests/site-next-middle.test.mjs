// Playwright & pure-Node tests for the four middle sections of site-next/index.html.
// From website/ after npm ci and npx playwright install chromium.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { access, readFile, stat } from "node:fs/promises";
import http from "node:http";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

const repoRoot = fileURLToPath(new URL("../../", import.meta.url));
const siteNextDir = path.join(repoRoot, "site-next");
const BASE_PREFIX = "/NimBus";
const MIME_TYPES = {
  ".html": "text/html; charset=utf-8",
  ".css": "text/css; charset=utf-8",
  ".js": "text/javascript; charset=utf-8",
  ".svg": "image/svg+xml",
  ".png": "image/png",
  ".webp": "image/webp",
  ".ico": "image/x-icon",
};

const EXPECTED_SHOTS = [
  "event-details-failed",
  "event-details-blocked",
  "event-details-recovered",
  "failed-group-by-error",
  "monitor",
];

const PHONE_VISIBLE_SHOTS = [
  "event-details-failed",
  "failed-group-by-error",
  "monitor",
];

const EXPECTED_HEADINGS = [
  { id: "webapp", text: "See what failed, what waits and why." },
  { id: "service-bus", text: "Service Bus delivers. NimBus helps you recover." },
  { id: "how-it-works", text: "Your adapters use Service Bus. NimBus keeps the record." },
  { id: "code", text: "You write the event and the handler." },
];

const BANNED_JARGON = [/\bidempotently\b/i, /\btriage\b/i, /\bsettles\b/i, /\bFIFO\b/, /\bManager commands?\b/i, /\bManager topic\b/i];
const OTHER_PRODUCTS = [/\bNServiceBus\b/i, /\bMassTransit\b/i, /\bRabbitMQ\b/i, /\bKafka\b/i, /\bRebus\b/i, /\bWolverine\b/i, /\bSQS\b/];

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

async function startServer() {
  server = http.createServer(async (req, res) => {
    const pathname = decodeURIComponent(new URL(req.url, "http://127.0.0.1").pathname);
    if (pathname.startsWith(`${BASE_PREFIX}/`)) {
      const rel = pathname.slice(BASE_PREFIX.length + 1) || "index.html";
      const candidate = path.resolve(siteNextDir, rel);
      if ((candidate === siteNextDir || candidate.startsWith(`${siteNextDir}${path.sep}`)) && (await exists(candidate))) {
        try {
          const body = await readFile(candidate);
          res.writeHead(200, { "Content-Type": MIME_TYPES[path.extname(candidate).toLowerCase()] ?? "application/octet-stream" });
          res.end(body);
          return;
        } catch {
          // Directory falls through to 404.
        }
      }
    }
    res.writeHead(404, { "Content-Type": "text/plain; charset=utf-8" });
    res.end("Not found");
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

async function openPage(t, options = {}) {
  const { initScript = null, ...contextOptions } = options;
  const page = await browser.newPage(contextOptions);
  t.after(() => page.close());
  if (initScript) await page.addInitScript(initScript);

  const externalRequests = [];
  const failedAssets = [];
  let transferBytes = 0;

  await page.route("**/*", route => {
    const reqUrl = new URL(route.request().url());
    if (reqUrl.origin !== origin && reqUrl.protocol !== "data:") {
      externalRequests.push(reqUrl.href);
      return route.abort();
    }
    return route.continue();
  });
  page.on("response", async response => {
    const reqUrl = new URL(response.url());
    if (response.status() >= 400) {
      failedAssets.push(`${response.status()} ${reqUrl.pathname}`);
    } else {
      try {
        const buf = await response.body();
        transferBytes += buf.byteLength;
      } catch {
        // Ignore aborted or empty bodies.
      }
    }
  });

  await page.goto(`${origin}${BASE_PREFIX}/`, { waitUntil: "networkidle" });
  page.setDefaultTimeout(3000);
  return {
    page,
    externalRequests,
    failedAssets,
    getTransferBytes: () => transferBytes,
  };
}

const nextFrame = page => page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => resolve())));
const normWs = str => str.replace(/\s+/g, " ").replace(/\(\s+/g, "(").replace(/\s+\)/g, ")").trim();

test("middle CSS and JS stay within size budgets", async () => {
  const cssPath = path.join(siteNextDir, "css", "middle.css");
  const jsPath = path.join(siteNextDir, "js", "middle.js");
  assert.ok(await exists(cssPath), "site-next/css/middle.css must exist");
  assert.ok(await exists(jsPath), "site-next/js/middle.js must exist");

  const cssLines = (await readFile(cssPath, "utf8")).trimEnd().split(/\r?\n/).length;
  assert.ok(cssLines <= 420, `middle.css should stay concise (<= 420 lines), got ${cssLines}`);

  const jsStat = await stat(jsPath);
  assert.ok(jsStat.size <= 5120, `middle.js must stay <= 5 KB, got ${jsStat.size} bytes`);
});

test("code excerpts stay under 15 lines, omit usings/comments/Description, include SessionKey, match compiled repo files, and never clip at 1440 or 1024px", async t => {
  const { page } = await openPage(t, { viewport: { width: 1440, height: 900 } });
  const panels = await page.evaluate(() =>
    [...document.querySelectorAll("#code .code-panel")].map(panel => {
      const pre = panel.querySelector("pre[data-source]");
      const title = panel.querySelector(".code-panel-head strong")?.textContent?.trim() ?? "";
      const link = panel.querySelector(".code-panel-head a");
      return {
        title,
        source: pre?.getAttribute("data-source") ?? "",
        code: pre?.querySelector("code")?.textContent ?? "",
        linkHref: link?.getAttribute("href") ?? "",
        linkText: link?.textContent?.trim() ?? "",
      };
    })
  );

  assert.equal(panels.length, 3, "expected 3 code excerpt panels in #code");
  assert.match(panels[0].source, /CrmErpDemo\.Contracts\/Events\/ErpCustomerCreated\.cs$/);
  assert.match(panels[1].source, /Crm\.Adapter\/Handlers\/ErpCustomerCreatedHandler\.cs$/);
  assert.match(panels[2].source, /Crm\.Adapter\/Program\.cs$/);

  let sawSessionKey = false;

  for (const panel of panels) {
    assert.match(panel.title, /excerpt/i, `${panel.title} must be explicitly labelled as an excerpt`);
    assert.ok(panel.linkHref.startsWith("https://github.com/"), `${panel.title} must link to source file on GitHub`);
    assert.ok(panel.linkText.length >= 6, `${panel.title} link text should name where it leads`);

    const lines = panel.code.replace(/\r\n/g, "\n").trimEnd().split("\n");
    assert.ok(lines.length >= 3 && lines.length <= 15, `${panel.source}: expected 3..15 visible lines, got ${lines.length}`);
    assert.equal(lines.some(l => /^\s*using\s+/.test(l)), false, `${panel.source}: excerpt must omit using lines`);
    assert.equal(lines.some(l => /\[Description\(/.test(l)), false, `${panel.source}: excerpt must omit [Description]`);
    if (panel.code.includes("[SessionKey(nameof(AccountId))]")) sawSessionKey = true;

    const absPath = path.join(repoRoot, panel.source);
    assert.ok(await exists(absPath), `source file must exist: ${panel.source}`);
    const sourceNorm = normWs(await readFile(absPath, "utf8"));

    // Split on `// ...` cuts and verify each contiguous block matches the compiled repo source in order.
    const chunks = [];
    let current = [];
    for (const line of lines) {
      if (line.trim() === "// ...") {
        if (current.length) {
          chunks.push(current);
          current = [];
        }
      } else {
        current.push(line);
      }
    }
    if (current.length) chunks.push(current);

    let cursor = 0;
    for (const chunk of chunks) {
      const needle = normWs(chunk.join(" "));
      const foundAt = sourceNorm.indexOf(needle, cursor);
      assert.notEqual(
        foundAt,
        -1,
        `excerpt chunk not found in order in ${panel.source}:\n${chunk.join("\n")}`
      );
      cursor = foundAt + needle.length;
    }
  }

  assert.equal(sawSessionKey, true, "event excerpt must show [SessionKey(nameof(AccountId))]");
  assert.match(panels[1].code, /crm\.UpsertFromErpAsync/, "handler excerpt must call CRM (not just log)");

  // Nothing cut off or horizontally scrolled at 1440px or 1024px, even with wide Ubuntu monospace fonts.
  await page.addStyleTag({
    content: `code, pre, .mono { font-family: "DejaVu Sans Mono", "Liberation Mono", "Courier New", monospace !important; }`,
  });
  for (const width of [1440, 1024]) {
    await page.setViewportSize({ width, height: 900 });
    await nextFrame(page);
    const overflowed = await page.evaluate(() =>
      [...document.querySelectorAll("#code .code-panel pre")]
        .map(pre => ({ src: pre.getAttribute("data-source"), sw: pre.scrollWidth, cw: pre.clientWidth }))
        .filter(x => x.sw > x.cw + 1)
    );
    assert.deepEqual(overflowed, [], `code panels must not scroll horizontally at ${width}px: ${JSON.stringify(overflowed)}`);
  }
});

test("four middle sections appear in order with required headings, fair table, true retention text, SVG with Outcome & no Manager topic, and no banned words", async t => {
  const { page, externalRequests, failedAssets } = await openPage(t, { viewport: { width: 1440, height: 900 } });
  assert.deepEqual(externalRequests, []);
  assert.deepEqual(failedAssets, []);

  const info = await page.evaluate(() => {
    const sections = [...document.querySelectorAll("main > section")].slice(1);
    const headings = sections.map(s => ({
      id: s.id,
      text: s.querySelector("h2")?.textContent?.replace(/\s+/g, " ").trim() ?? "",
    }));
    const middleText = sections.map(s => s.innerText).join("\n");
    const serviceBusText = document.querySelector("#service-bus")?.innerText ?? "";
    const tableHeaders = [...document.querySelectorAll("#service-bus table thead th")].map(th => th.textContent.trim());
    const tableRows = document.querySelectorAll("#service-bus table tbody tr").length;
    const subHeadings = [...document.querySelectorAll("#service-bus h3")].map(h => h.textContent.trim());
    const retentionLink = document.querySelector('#service-bus a[href*="storage-providers"]');

    const svg = document.querySelector("#how-it-works svg.arch-svg");
    const svgText = svg ? svg.textContent.replace(/\s+/g, " ").trim() : "";
    const archItems = [...document.querySelectorAll("#how-it-works .arch-list li")].map(li => ({
      title: li.querySelector("h3")?.textContent?.trim() ?? "",
      sentence: li.querySelector("p")?.textContent?.replace(/\s+/g, " ").trim() ?? "",
      linkHref: li.querySelector("a")?.getAttribute("href") ?? "",
      linkText: li.querySelector("a")?.textContent?.trim() ?? "",
    }));

    return {
      headings,
      middleText,
      serviceBusText,
      tableHeaders,
      tableRows,
      subHeadings,
      retentionHref: retentionLink?.getAttribute("href") ?? "",
      hasSvg: Boolean(svg),
      svgText,
      archItems,
    };
  });

  assert.deepEqual(info.headings, EXPECTED_HEADINGS);
  for (const rx of BANNED_JARGON) {
    assert.equal(rx.test(info.middleText), false, `banned phrase matched ${rx}`);
  }
  for (const rx of OTHER_PRODUCTS) {
    assert.equal(rx.test(info.serviceBusText), false, `other product named in comparison: ${rx}`);
  }

  assert.equal(info.tableRows, 4, "comparison table must have 4 rows");
  assert.ok(info.tableHeaders.includes("Azure Service Bus"), `missing ASB column: ${info.tableHeaders}`);
  assert.ok(info.tableHeaders.includes("With NimBus"), `missing NimBus column: ${info.tableHeaders}`);
  assert.deepEqual(info.subHeadings, ["What NimBus does not do", "When something simpler is enough"]);
  assert.match(info.serviceBusText, /Cosmos DB removes old history by itself; in SQL Server you set how long it is kept\./);
  assert.match(info.retentionHref, /^docs\/storage-providers#retention/);

  assert.equal(info.hasSvg, true, "inline architecture SVG must exist");
  assert.equal(/\bManager\b/i.test(info.svgText), false, "architecture SVG must not contain a Manager topic");
  for (const part of ["Service Bus", "Resolver", "SQL Server or Cosmos DB", "WebApp", "Outcome"]) {
    assert.ok(info.svgText.includes(part), `architecture SVG missing '${part}'`);
  }

  assert.equal(info.archItems.length, 6, "architecture list must describe all 6 parts");
  for (const item of info.archItems) {
    const words = item.sentence.split(/\s+/).filter(Boolean).length;
    assert.ok(words >= 4 && words <= 14, `${item.title}: sentence should be <= 14 words, got ${words}: "${item.sentence}"`);
    assert.ok(item.linkHref.startsWith("docs/"), `${item.title}: link must point to docs/, got '${item.linkHref}'`);
    assert.ok(item.linkText.length >= 6 && !/^(learn more|read more|here)$/i.test(item.linkText), `${item.title}: link text must say where it leads`);
  }
});

test("WebApp screenshots follow themes, crop cleanly without bars on desktop, show 3 <= 420px cuts on phone, stay < 500KB first-view, and enlarge via keyboard lightbox or zero-JS link", async t => {
  await Promise.all([
    (async () => {
      const { page } = await openPage(t, { viewport: { width: 1440, height: 900 }, colorScheme: "dark" });

      await page.locator("#webapp").scrollIntoViewIfNeeded();
      await page.waitForFunction(() => [...document.querySelectorAll("#webapp img")].every(img => img.complete && img.naturalWidth > 0));

      const desktopSnap = await page.evaluate(() => {
        const shots = [...document.querySelectorAll("#webapp .shot-card")].map(card => {
          const img = card.querySelector("img");
          const rect = card.getBoundingClientRect();
          const imgStyle = getComputedStyle(img);
          return {
            id: card.getAttribute("data-shot"),
            src: img.currentSrc,
            loading: img.getAttribute("loading"),
            width: img.getAttribute("width"),
            height: img.getAttribute("height"),
            alt: img.getAttribute("alt"),
            objectFit: imgStyle.objectFit,
            boxWidth: Math.round(rect.width),
            boxTop: Math.round(rect.top),
          };
        });
        const heroBottom = Math.round(document.querySelector("#webapp .shot-hero").getBoundingClientRect().bottom);
        const gridTop = Math.round(document.querySelector("#webapp .shot-grid").getBoundingClientRect().top);
        return { shots, heroGap: gridTop - heroBottom };
      });

      assert.deepEqual(desktopSnap.shots.map(s => s.id), EXPECTED_SHOTS);
      assert.ok(desktopSnap.heroGap >= 32, `hero caption needs clear breathing room above grid, got ${desktopSnap.heroGap}px`);
      for (const s of desktopSnap.shots) {
        assert.equal(s.loading, "lazy", `${s.id} must be lazy loaded`);
        assert.ok(Number(s.width) > 0 && Number(s.height) > 0, `${s.id} must declare width and height`);
        assert.ok(s.alt && s.alt.length > 20, `${s.id} must have descriptive alt`);
        assert.match(s.src, new RegExp(`${s.id}-desktop-dark\\.webp$`), `${s.id} should load desktop-dark in dark theme`);
      }

      // First shot is large; the other four sit in a 2x2 grid using object-fit: cover (no bars).
      assert.ok(desktopSnap.shots[0].boxWidth >= 900, `hero shot should be large (>= 900px), got ${desktopSnap.shots[0].boxWidth}px`);
      for (const s of desktopSnap.shots.slice(1)) {
        assert.equal(s.objectFit, "cover", `${s.id} desktop card should use object-fit: cover (no letterbox bars)`);
      }
      assert.ok(Math.abs(desktopSnap.shots[1].boxTop - desktopSnap.shots[2].boxTop) <= 4, "shots 2 & 3 should share a row");
      assert.ok(Math.abs(desktopSnap.shots[3].boxTop - desktopSnap.shots[4].boxTop) <= 4, "shots 4 & 5 should share a row");

      // Switch to light theme via #themeToggle: pictures must switch to desktop-light.
      await page.locator("#themeToggle").click();
      await page.waitForFunction(() =>
        [...document.querySelectorAll("#webapp img")].every(img => /-desktop-light\.webp$/.test(img.currentSrc) && img.complete && img.naturalWidth > 0)
      );

      // Keyboard lightbox: Enter on first trigger opens <dialog>, Escape closes and returns focus.
      const firstTrigger = page.locator("#webapp .shot-trigger").first();
      await firstTrigger.focus();
      await page.keyboard.press("Enter");
      const dialog = page.locator("dialog.shot-dialog");
      assert.equal(await dialog.evaluate(el => el.open), true, "Enter must open lightbox dialog");
      const dialogImgSrc = await dialog.locator("img").getAttribute("src");
      assert.match(dialogImgSrc ?? "", /event-details-failed-desktop-light\.webp$/);

      await page.keyboard.press("Escape");
      assert.equal(await dialog.evaluate(el => el.open), false, "Escape must close lightbox dialog");
      assert.equal(
        await page.evaluate(() => document.activeElement?.closest(".shot-card")?.getAttribute("data-shot")),
        "event-details-failed",
        "Escape must return focus to the opening trigger"
      );

      // Click opens second shot; Close button closes and returns focus.
      const secondTrigger = page.locator('#webapp .shot-card[data-shot="event-details-blocked"] .shot-trigger');
      await secondTrigger.click();
      assert.equal(await dialog.evaluate(el => el.open), true);
      await dialog.locator(".shot-dialog-close").click();
      assert.equal(await dialog.evaluate(el => el.open), false);
      assert.equal(
        await page.evaluate(() => document.activeElement?.closest(".shot-card")?.getAttribute("data-shot")),
        "event-details-blocked"
      );
    })(),

    (async () => {
      // Phone first-view byte budget (< 500 KB), compact 3-shot <= 420px layout, and blocked/recovered text notes.
      const { page, getTransferBytes } = await openPage(t, { viewport: { width: 390, height: 844 }, colorScheme: "light" });
      const initialBytes = getTransferBytes();
      assert.ok(initialBytes < 500 * 1024, `phone first-view transfer must stay < 500 KB, got ${Math.round(initialBytes / 1024)} KB`);

      for (const shot of PHONE_VISIBLE_SHOTS) {
        const img = page.locator(`#webapp .shot-card[data-shot="${shot}"] img`);
        await img.scrollIntoViewIfNeeded();
      }
      await page.waitForFunction(() =>
        [...document.querySelectorAll('#webapp .shot-card:not(.shot-mobile-only-hide) img')].every(img => img.complete && img.naturalWidth > 0)
      );

      const phoneInfo = await page.evaluate(() => {
        const visibleCards = [...document.querySelectorAll("#webapp .shot-card")]
          .filter(c => getComputedStyle(c).display !== "none")
          .map(c => ({
            id: c.getAttribute("data-shot"),
            src: c.querySelector("img").currentSrc,
            triggerHeight: Math.round(c.querySelector(".shot-trigger").getBoundingClientRect().height),
          }));
        const notesVisible = getComputedStyle(document.querySelector("#webapp .shot-mobile-notes")).display !== "none";
        const notesText = document.querySelector("#webapp .shot-mobile-notes")?.innerText ?? "";
        const sectionHeight = Math.round(document.querySelector("#webapp").getBoundingClientRect().height);
        return { visibleCards, notesVisible, notesText, sectionHeight };
      });

      assert.deepEqual(phoneInfo.visibleCards.map(c => c.id), PHONE_VISIBLE_SHOTS);
      for (const c of phoneInfo.visibleCards) {
        assert.ok(c.triggerHeight <= 422, `${c.id} phone cut must be <= 420px tall, got ${c.triggerHeight}px`);
        assert.match(c.src, new RegExp(`${c.id}-mobile-light\\.webp$`));
      }
      assert.equal(phoneInfo.notesVisible, true, "blocked/recovered notes must show under hero on phone");
      assert.match(phoneInfo.notesText, /Later messages of the same session wait behind it/);
      assert.match(phoneInfo.notesText, /After a successful resubmit, the history shows each step/);
      assert.ok(phoneInfo.sectionHeight < 2200, `#webapp on phone must stay compact (< 2200px), got ${phoneInfo.sectionHeight}px`);
    })(),

    (async () => {
      // Zero-JS readability: all 5 triggers link directly to .webp files.
      const { page } = await openPage(t, { viewport: { width: 1280, height: 900 }, javaScriptEnabled: false, colorScheme: "light" });
      const links = await page.evaluate(() =>
        [...document.querySelectorAll("#webapp .shot-trigger")].map(a => a.getAttribute("href") ?? "")
      );
      assert.equal(links.length, 5);
      for (const href of links) {
        assert.match(href, /^images\/webapp\/.+\.webp$/, `zero-JS trigger must link directly to .webp, got '${href}'`);
      }
    })(),
  ]);
});

test("widths 320 to 1440 (default + wide font), full-width phone table cells, >= 12px phone text, WCAG AA contrast in both themes, and CLS < 0.02", async t => {
  const widths = [320, 360, 390, 640, 768, 1024, 1280, 1440];

  const checkLayoutAtWidths = async (label, wideFont) => {
    const { page } = await openPage(t, {
      viewport: { width: 1440, height: 900 },
      colorScheme: wideFont ? "light" : "dark",
    });
    if (wideFont) {
      await page.addStyleTag({
        content: `
          body, button, input, table { font-family: "DejaVu Sans", "Liberation Sans", Georgia, serif !important; letter-spacing: 0.025em !important; }
          code, pre, .mono { font-family: "DejaVu Sans Mono", "Liberation Mono", "Courier New", monospace !important; }
        `,
      });
    }

    for (const width of widths) {
      await page.setViewportSize({ width, height: 900 });
      await nextFrame(page);
      const res = await page.evaluate(() => {
        const vw = window.innerWidth;
        const outside = [];
        const tooSmall = [];
        const sections = [...document.querySelectorAll("#webapp, #service-bus, #how-it-works, #code")];
        for (const sec of sections) {
          for (const el of sec.querySelectorAll("*")) {
            if (el.closest("pre, .scroll-x") && !el.matches("pre, .scroll-x")) continue;
            if (el.closest("svg")) continue;
            const s = getComputedStyle(el);
            if (s.display === "none" || s.visibility === "hidden" || el.classList.contains("sr-only")) continue;
            const r = el.getBoundingClientRect();
            if (r.width === 0 || r.height === 0) continue;
            if (r.right > vw + 0.5 || r.left < -0.5) {
              outside.push({ id: sec.id, tag: el.tagName.toLowerCase(), cls: String(el.className || ""), right: Math.round(r.right), vw });
            }
            const hasDirectText = [...el.childNodes].some(n => n.nodeType === 3 && n.textContent.trim().length > 0);
            if (hasDirectText) {
              const fs = parseFloat(s.fontSize);
              if (fs < 12) {
                tooSmall.push({ id: sec.id, tag: el.tagName.toLowerCase(), cls: String(el.className || ""), fs: Number(fs.toFixed(2)) });
              }
            }
          }
        }
        const archSvgVisible = (() => {
          const svg = document.querySelector("#how-it-works svg.arch-svg");
          return svg ? getComputedStyle(svg).display !== "none" && svg.getBoundingClientRect().width > 0 : false;
        })();
        const containerW = document.querySelector("#service-bus .container").getBoundingClientRect().width;
        const minTdRatio = Math.min(
          ...[...document.querySelectorAll("#service-bus table td")].map(td => td.getBoundingClientRect().width / containerW)
        );
        return {
          scrollWidth: document.documentElement.scrollWidth,
          innerWidth: vw,
          outside,
          tooSmall,
          archSvgVisible,
          minTdRatio,
        };
      });

      assert.ok(res.scrollWidth <= res.innerWidth, `${label} @${width}px overflowed (${res.scrollWidth} > ${res.innerWidth})`);
      assert.deepEqual(res.outside, [], `${label} @${width}px elements outside viewport: ${JSON.stringify(res.outside)}`);
      assert.deepEqual(res.tooSmall, [], `${label} @${width}px text below 12px: ${JSON.stringify(res.tooSmall)}`);
      if (width <= 640) {
        assert.equal(res.archSvgVisible, false, `${label} @${width}px wide SVG should yield to the accessible list on phone`);
        assert.ok(res.minTdRatio >= 0.95, `${label} @${width}px mobile table cells must be full width, got ratio ${res.minTdRatio.toFixed(2)}`);
      }
    }
  };

  const checkContrast = async colorScheme => {
    const { page } = await openPage(t, { viewport: { width: 1280, height: 900 }, colorScheme });
    const bad = await page.evaluate(() => {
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
      const effBg = el => {
        const chain = [];
        for (let cur = el; cur; cur = cur.parentElement) {
          const bg = parse(getComputedStyle(cur).backgroundColor);
          if (bg && bg.a > 0) chain.push(bg);
        }
        return chain.reduceRight((acc, c) => composite(c, acc), { r: 255, g: 255, b: 255, a: 1 });
      };
      const lum = ({ r, g, b }) =>
        [r, g, b].map(v => ((v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4))
          .reduce((acc, v, i) => acc + v * [0.2126, 0.7152, 0.0722][i], 0);
      const ratio = (a, b) => (Math.max(lum(a), lum(b)) + 0.05) / (Math.min(lum(a), lum(b)) + 0.05);

      const failures = [];
      const seen = new Set();
      for (const sec of document.querySelectorAll("#webapp, #service-bus, #how-it-works, #code")) {
        const walker = document.createTreeWalker(sec, NodeFilter.SHOW_TEXT);
        for (let node = walker.nextNode(); node; node = walker.nextNode()) {
          if (!node.nodeValue?.trim()) continue;
          const el = node.parentElement;
          if (!el || seen.has(el) || el.closest("svg")) continue;
          seen.add(el);
          const s = getComputedStyle(el);
          if (s.display === "none" || s.visibility === "hidden" || el.classList.contains("sr-only")) continue;
          const r = el.getBoundingClientRect();
          if (r.width === 0 || r.height === 0) continue;
          const fgRaw = parse(s.color);
          const bg = effBg(el);
          const fg = fgRaw.a < 1 ? composite(fgRaw, bg) : fgRaw;
          const size = parseFloat(s.fontSize);
          const weight = parseInt(s.fontWeight, 10) || 400;
          const threshold = size >= 24 || (size >= 18.66 && weight >= 700) ? 3.0 : 4.5;
          const cr = ratio(fg, bg);
          if (cr < threshold) {
            failures.push({ sec: sec.id, tag: el.tagName.toLowerCase(), text: el.textContent.trim().slice(0, 32), cr: Number(cr.toFixed(2)), threshold });
          }
        }
      }
      return failures;
    });
    assert.deepEqual(bad, [], `WCAG AA contrast failures in ${colorScheme} theme: ${JSON.stringify(bad)}`);
  };

  const checkCls = async () => {
    const { page } = await openPage(t, {
      viewport: { width: 390, height: 844 },
      colorScheme: "light",
      initScript: () => {
        window.__cls = 0;
        new PerformanceObserver(list => {
          for (const entry of list.getEntries()) {
            if (!entry.hadRecentInput) window.__cls += entry.value;
          }
        }).observe({ type: "layout-shift", buffered: true });
      },
    });
    for (const id of ["#webapp", "#service-bus", "#how-it-works", "#code"]) {
      await page.locator(id).scrollIntoViewIfNeeded();
      await nextFrame(page);
    }
    await page.waitForFunction(() =>
      [...document.querySelectorAll('#webapp .shot-card:not(.shot-mobile-only-hide) img')].every(img => img.complete && img.naturalWidth > 0)
    );
    await nextFrame(page);
    const cls = await page.evaluate(() => window.__cls);
    assert.ok(cls < 0.02, `CLS on phone must stay < 0.02, got ${cls.toFixed(4)}`);
  };

  await Promise.all([
    checkLayoutAtWidths("default", false),
    checkLayoutAtWidths("wide-font", true),
    checkContrast("dark"),
    checkContrast("light"),
    checkCls(),
  ]);
});

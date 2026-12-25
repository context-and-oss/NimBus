// Playwright & pure-Node tests for the four middle sections of site-next/index.html.
// From website/ after npm ci and npx playwright install chromium.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { access, readdir, readFile, stat } from "node:fs/promises";
import http from "node:http";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

const repoRoot = fileURLToPath(new URL("../../", import.meta.url));
const siteNextDir = path.join(repoRoot, "site-next");
const pagesWorkflowPath = path.join(repoRoot, ".github", "workflows", "pages.yml");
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

const EXPECTED_CODE_SOURCES = [
  "samples/CrmErpDemo/CrmErpDemo.Contracts/Events/ErpCustomerCreated.cs",
  "samples/CrmErpDemo/Crm.Adapter/Handlers/ErpCustomerCreatedHandler.cs",
  "samples/CrmErpDemo/Crm.Adapter/Program.cs",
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

// Strip C# comments while preserving line indices and string literals.
function stripCSharpComments(source) {
  let out = "";
  let inStr = false;
  let inBlock = false;
  let inLine = false;
  for (let i = 0; i < source.length; i++) {
    const ch = source[i];
    const next = source[i + 1];
    if (inLine) {
      if (ch === "\n") {
        inLine = false;
        out += "\n";
      }
      continue;
    }
    if (inBlock) {
      if (ch === "*" && next === "/") {
        inBlock = false;
        i++;
      } else if (ch === "\n") {
        out += "\n";
      }
      continue;
    }
    if (inStr) {
      out += ch;
      if (ch === "\\" && next !== undefined) {
        out += next;
        i++;
      } else if (ch === '"') {
        inStr = false;
      }
      continue;
    }
    if (ch === '"') {
      inStr = true;
      out += ch;
    } else if (ch === "/" && next === "/") {
      inLine = true;
      i++;
    } else if (ch === "/" && next === "*") {
      inBlock = true;
      i++;
    } else {
      out += ch;
    }
  }
  return out;
}

const normWs = str => str.replace(/\s+/g, " ").replace(/\(\s+/g, "(").replace(/\s+\)/g, ")").trim();
const isAttributeLine = line => /^\[[^\]]+\]$/.test(line.trim());

// Match an excerpt (split on `// ...`) against uncommented C# source.
// Rejects commented-out code and rejects any `// ...` omission between an attribute and its member
// that hides a non-attribute line (such as a separate field or property declaration).
function verifyExcerptAgainstSource(excerptCode, rawSource, label) {
  const excerptLines = excerptCode.replace(/\r\n/g, "\n").trimEnd().split("\n");
  const chunks = [];
  let current = [];
  for (const line of excerptLines) {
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

  const uncommentedLines = stripCSharpComments(rawSource.replace(/\r\n/g, "\n"))
    .split("\n")
    .map(l => l.trim())
    .filter(l => l.length > 0);

  // Build normalized string with character-to-line index mapping.
  const lineOffsets = [];
  let joined = "";
  for (let idx = 0; idx < uncommentedLines.length; idx++) {
    const seg = normWs(uncommentedLines[idx]);
    if (joined.length > 0 && !joined.endsWith("(") && !seg.startsWith(")")) joined += " ";
    const start = joined.length;
    joined += seg;
    lineOffsets.push({ idx, start, end: joined.length, text: seg });
  }
  const lineAtOffset = pos => lineOffsets.find(o => pos >= o.start && pos <= o.end)?.idx ?? lineOffsets.length - 1;

  let cursor = 0;
  let prevChunk = null;
  let prevEndOffset = -1;

  for (const chunk of chunks) {
    const needle = normWs(chunk.join(" "));
    const foundAt = joined.indexOf(needle, cursor);
    assert.notEqual(foundAt, -1, `${label}: chunk not found in active (uncommented) source:\n${chunk.join("\n")}`);

    // If the previous chunk ended with an attribute (`[...]`), inspect the ENTIRE omitted character
    // range (including same-line tokens after the attribute): only attributes (`[...]`) may appear
    // between an attribute and its target member.
    if (prevChunk && isAttributeLine(prevChunk.at(-1))) {
      const omitted = joined.slice(prevEndOffset, foundAt).trim();
      const nonAttr = omitted.replace(/\[[^\]]+\]/g, "").trim();
      assert.equal(
        nonAttr,
        "",
        `${label}: omission '// ...' after attribute '${prevChunk.at(-1).trim()}' cannot hide non-attribute code '${nonAttr}'`
      );
    }

    cursor = foundAt + needle.length;
    prevChunk = chunk;
    prevEndOffset = cursor;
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

test("middle CSS/JS stay within size budgets and pages.yml triggers PR checks on excerpt source files only", async () => {
  const cssPath = path.join(siteNextDir, "css", "middle.css");
  const jsPath = path.join(siteNextDir, "js", "middle.js");
  assert.ok(await exists(cssPath), "site-next/css/middle.css must exist");
  assert.ok(await exists(jsPath), "site-next/js/middle.js must exist");

  const cssLines = (await readFile(cssPath, "utf8")).trimEnd().split(/\r?\n/).length;
  assert.ok(cssLines <= 420, `middle.css should stay concise (<= 420 lines), got ${cssLines}`);

  for (const name of await readdir(path.join(siteNextDir, "css"))) {
    if (!name.endsWith(".css")) continue;
    const text = await readFile(path.join(siteNextDir, "css", name), "utf8");
    assert.equal(/object-view-box/i.test(text), false, `site-next/css/${name} must not use Chromium-only object-view-box`);
  }

  const jsStat = await stat(jsPath);
  assert.ok(jsStat.size <= 5120, `middle.js must stay <= 5 KB, got ${jsStat.size} bytes`);

  const workflow = await readFile(pagesWorkflowPath, "utf8");
  const pushBlock = workflow.match(/  push:\r?\n[\s\S]*?(?=\r?\n  pull_request:)/)?.[0] ?? "";
  const prBlock = workflow.match(/  pull_request:\r?\n[\s\S]*?(?=\r?\n  workflow_dispatch:)/)?.[0] ?? "";
  for (const src of EXPECTED_CODE_SOURCES) {
    assert.equal(pushBlock.includes(src), false, `pages.yml on.push.paths must NOT include ${src}`);
    assert.equal(prBlock.includes(src), true, `pages.yml on.pull_request.paths must include ${src}`);
  }
});

test("code excerpts stay <= 15 lines, match uncommented compiled repo files, reject all four stale mutations, and never clip at 1440 or 1024px", async t => {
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

  assert.deepEqual(panels.map(p => p.source), EXPECTED_CODE_SOURCES);

  const rawSources = {};
  for (const panel of panels) {
    assert.match(panel.title, /excerpt/i, `${panel.title} must be explicitly labelled as an excerpt`);
    assert.ok(panel.linkHref.startsWith("https://github.com/"), `${panel.title} must link to source file on GitHub`);
    assert.ok(panel.linkText.length >= 6, `${panel.title} link text should name where it leads`);

    const lines = panel.code.replace(/\r\n/g, "\n").trimEnd().split("\n");
    assert.ok(lines.length >= 3 && lines.length <= 15, `${panel.source}: expected 3..15 visible lines, got ${lines.length}`);
    assert.equal(lines.some(l => /^\s*using\s+/.test(l)), false, `${panel.source}: excerpt must omit using lines`);
    assert.equal(lines.some(l => /\[Description\(/.test(l)), false, `${panel.source}: excerpt must omit [Description]`);

    const absPath = path.join(repoRoot, panel.source);
    assert.ok(await exists(absPath), `source file must exist: ${panel.source}`);
    rawSources[panel.source] = await readFile(absPath, "utf8");
    verifyExcerptAgainstSource(panel.code, rawSources[panel.source], panel.source);
  }

  // Event excerpt shows the fields used by the handler and ends with `// ...` before `}`.
  assert.match(panels[0].code, /\[SessionKey\(nameof\(AccountId\)\)\]/);
  assert.match(panels[0].code, /ErpCustomerId/);
  assert.match(panels[0].code, /CustomerNumber/);
  const evLines = panels[0].code.replace(/\r\n/g, "\n").trimEnd().split("\n");
  assert.equal(evLines.at(-2)?.trim(), "// ...", "event excerpt must end with '// ...' before '}'");
  assert.match(panels[1].code, /crm\.UpsertFromErpAsync/);

  // Regression tests for the four mutations that must fail the stale-excerpt check.
  const eventSrc = rawSources[EXPECTED_CODE_SOURCES[0]];
  const handlerSrc = rawSources[EXPECTED_CODE_SOURCES[1]];
  const programSrc = rawSources[EXPECTED_CODE_SOURCES[2]];

  // 1. Comment out [Sensitive]
  assert.throws(
    () => verifyExcerptAgainstSource(panels[0].code, eventSrc.replace("[Sensitive(", "// [Sensitive("), "comment-sensitive"),
    /not found in active/
  );
  // 2. Move [Sensitive] to a new property before TaxId (next line AND same line)
  assert.throws(
    () =>
      verifyExcerptAgainstSource(
        panels[0].code,
        eventSrc.replace(
          "[Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)]",
          "[Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)]\n    public string? OtherSecret { get; set; }"
        ),
        "move-sensitive-next-line"
      ),
    /cannot hide non-attribute code/
  );
  assert.throws(
    () =>
      verifyExcerptAgainstSource(
        panels[0].code,
        eventSrc.replace(
          "[Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)]",
          "[Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)] public string? OtherSecret { get; set; }"
        ),
        "move-sensitive-same-line"
      ),
    /cannot hide non-attribute code/
  );
  // 3. Comment out the displayed CRM call
  assert.throws(
    () =>
      verifyExcerptAgainstSource(
        panels[1].code,
        handlerSrc.replace("await crm.UpsertFromErpAsync(", "// await crm.UpsertFromErpAsync("),
        "comment-crm-call"
      ),
    /not found in active/
  );
  // 4. Comment out the subscriber registration
  assert.throws(
    () =>
      verifyExcerptAgainstSource(
        panels[2].code,
        programSrc.replace("builder.Services.AddNimBusSubscriber(", "// builder.Services.AddNimBusSubscriber("),
        "comment-registration"
      ),
    /not found in active/
  );

  // Nothing cut off or horizontally scrolled at 1440px or 1024px, even with wide Ubuntu monospace fonts.
  await page.addStyleTag({
    content: `code, pre, .mono { font-family: "DejaVu Sans Mono", "Liberation Mono", "Courier New", monospace !important; }`,
  });
  for (const width of [1440, 1024]) {
    await page.setViewportSize({ width, height: 900 });
    await nextFrame(page);
    const codeCheck = await page.evaluate(() =>
      [...document.querySelectorAll("#code .code-panel pre")].map(pre => ({
        src: pre.getAttribute("data-source"),
        sw: pre.scrollWidth,
        cw: pre.clientWidth,
        fs: parseFloat(getComputedStyle(pre).fontSize),
      }))
    );
    for (const c of codeCheck) {
      assert.ok(c.sw <= c.cw + 1, `code panel ${c.src} overflowed at ${width}px (${c.sw} > ${c.cw})`);
      assert.ok(c.fs >= 12, `code panel ${c.src} fontSize < 12px at ${width}px (${c.fs})`);
    }
  }
});

test("four middle sections have exact approved texts, fair table, accurate CRM API + ErpEndpoint outcome SVG, and no banned words", async t => {
  const { page, externalRequests, failedAssets } = await openPage(t, { viewport: { width: 1440, height: 900 } });
  assert.deepEqual(externalRequests, []);
  assert.deepEqual(failedAssets, []);

  const info = await page.evaluate(() => {
    const sections = [...document.querySelectorAll("main > section")].slice(1, 5);
    const headings = sections.map(s => ({
      id: s.id,
      text: s.querySelector("h2")?.textContent?.replace(/\s+/g, " ").trim() ?? "",
    }));
    const middleText = sections.map(s => s.innerText).join("\n");
    const serviceBusText = document.querySelector("#service-bus")?.innerText ?? "";
    const tableHeaders = [...document.querySelectorAll("#service-bus table thead th")].map(th => th.textContent.trim());
    const tableRows = [...document.querySelectorAll("#service-bus table tbody tr")].map(tr => ({
      topic: tr.querySelector("th")?.textContent?.replace(/\s+/g, " ").trim() ?? "",
      asb: tr.querySelectorAll("td")[0]?.textContent?.replace(/\s+/g, " ").trim() ?? "",
      nb: tr.querySelectorAll("td")[1]?.textContent?.replace(/\s+/g, " ").trim() ?? "",
    }));
    const subHeadings = [...document.querySelectorAll("#service-bus h3")].map(h => h.textContent.trim());
    const retentionLink = document.querySelector('#service-bus a[href*="storage-providers"]');

    const svg = document.querySelector("#how-it-works svg.arch-svg");
    const svgText = svg ? svg.textContent.replace(/\s+/g, " ").trim() : "";
    const svgDesc = svg?.querySelector("desc")?.textContent?.replace(/\s+/g, " ").trim() ?? "";
    const outcomeToEndpointD = svg?.querySelector('[data-route="erp-adapter-to-erp-endpoint-outcome"]')?.getAttribute("d") ?? "";
    const outcomeToEndpointArrowD = svg?.querySelector('[data-arrow="outcome-to-endpoint"]')?.getAttribute("d") ?? "";
    const outcomeToResolverD = svg?.querySelector('[data-route="erp-endpoint-to-resolver-topic"]')?.getAttribute("d") ?? "";
    const outcomeToResolverArrowD = svg?.querySelector('[data-arrow="outcome-to-resolver"]')?.getAttribute("d") ?? "";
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
      svgDesc,
      outcomeToEndpointD,
      outcomeToEndpointArrowD,
      outcomeToResolverD,
      outcomeToResolverArrowD,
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

  // Exact approved comparison & limits sentences.
  assert.equal(info.tableRows.length, 4);
  assert.ok(info.tableHeaders.includes("Azure Service Bus") && info.tableHeaders.includes("With NimBus"));
  assert.match(info.serviceBusText, /ordered sessions, deferral, dead-letter queues and access control/);
  assert.equal(info.tableRows[0].topic, "A handler fails on a message in a session");
  assert.match(info.tableRows[0].asb, /After the delivery limit it moves to the dead-letter queue/);
  assert.match(info.tableRows[0].nb, /A retryable failure blocks only its own session/);
  assert.match(info.tableRows[1].asb, /The Azure portal lets you inspect and resend dead letters/);
  assert.match(info.tableRows[3].nb, /creates them from that catalog/);
  assert.match(info.serviceBusText, /Production needs Azure Service Bus, Standard or Premium\./);
  assert.match(info.serviceBusText, /Cosmos DB removes old history by itself; in SQL Server you set how long it is kept\./);
  assert.deepEqual(info.subHeadings, ["What NimBus does not do", "When something simpler is enough"]);
  assert.match(info.retentionHref, /^docs\/storage-providers#retention/);

  // Accurate architecture SVG (CRM API publisher, ERP Adapter -> ErpEndpoint -> Resolver topic, no Manager topic).
  assert.equal(info.hasSvg, true);
  assert.equal(/\bManager\b/i.test(info.svgText), false, "SVG must not contain a Manager topic");
  assert.equal(/\bCRM Adapter\b/.test(info.svgText), false, "CRM publisher in sample is CRM API, not CRM Adapter");
  for (const part of ["CRM API", "Service Bus", "ErpEndpoint", "Resolver", "SQL Server or Cosmos DB", "WebApp", "Outcome"]) {
    assert.ok(info.svgText.includes(part), `architecture SVG missing '${part}'`);
  }
  // Verify real outcome path geometry & arrowhead directions (ERP Adapter -> ErpEndpoint left, ErpEndpoint -> Resolver topic down).
  const leftPath = info.outcomeToEndpointD.match(/^M(\d+)\s+(\d+)\s+H(\d+)$/);
  assert.ok(leftPath && Number(leftPath[1]) > Number(leftPath[3]), `outcome path to ErpEndpoint must go left, got '${info.outcomeToEndpointD}'`);
  const leftArrow = info.outcomeToEndpointArrowD.match(/^M(\d+)\s+(\d+)\s+L(\d+)\s+(\d+)\s+L(\d+)\s+(\d+)$/);
  assert.ok(leftArrow && Number(leftArrow[3]) < Number(leftArrow[1]) && Number(leftArrow[3]) < Number(leftArrow[5]), `outcome arrowhead to ErpEndpoint must point left, got '${info.outcomeToEndpointArrowD}'`);
  const downPath = info.outcomeToResolverD.match(/^M(\d+)\s+(\d+)\s+V(\d+)$/);
  assert.ok(downPath && Number(downPath[3]) > Number(downPath[2]), `outcome path to Resolver topic must go down, got '${info.outcomeToResolverD}'`);
  const downArrow = info.outcomeToResolverArrowD.match(/^M(\d+)\s+(\d+)\s+L(\d+)\s+(\d+)\s+L(\d+)\s+(\d+)$/);
  assert.ok(downArrow && Number(downArrow[4]) > Number(downArrow[2]) && Number(downArrow[4]) > Number(downArrow[6]), `outcome arrowhead to Resolver topic must point down, got '${info.outcomeToResolverArrowD}'`);
  assert.match(info.svgDesc, /ErpEndpoint.*Resolver topic/i);

  assert.deepEqual(
    info.archItems.map(i => [i.title, i.sentence]),
    [
      ["Your systems", "CRM, ERP, a shop: connected through an adapter or CloudEvents. Here the CRM API publishes an event."],
      ["Adapters", "Small .NET programs. Here the ERP adapter handles the event and reports the outcome to its endpoint."],
      ["Azure Service Bus", "One topic per endpoint. Sessions keep the order; a subscription forwards the outcomes to the Resolver."],
      ["Resolver", "Records the outcomes that endpoints report."],
      ["Message store", "The history, in SQL Server or Cosmos DB."],
      ["WebApp", "Shows failures and sends resubmit or skip to the endpoint."],
    ]
  );
  for (const item of info.archItems) {
    assert.ok(item.linkHref.startsWith("docs/"), `${item.title}: link must point to docs/`);
    assert.ok(item.linkText.length >= 6 && !/^(learn more|read more|here)$/i.test(item.linkText));
  }
});

test("WebApp screenshots follow themes, show full-pixel keyboard-scrollable lightbox that locks scroll and closes on resize/theme, and use desktop grouping cut on phone", async t => {
  await Promise.all([
    (async () => {
      const { page } = await openPage(t, { viewport: { width: 1440, height: 900 }, colorScheme: "dark" });

      await page.locator("#webapp").scrollIntoViewIfNeeded();
      await page.waitForFunction(() => [...document.querySelectorAll("#webapp img")].every(img => img.complete && img.naturalWidth > 0));

      const desktopSnap = await page.evaluate(() => {
        const shots = [...document.querySelectorAll("#webapp .shot-card")].map(card => {
          const img = card.querySelector("img");
          const rect = card.getBoundingClientRect();
          return {
            id: card.getAttribute("data-shot"),
            src: img.currentSrc,
            loading: img.getAttribute("loading"),
            width: img.getAttribute("width"),
            height: img.getAttribute("height"),
            alt: img.getAttribute("alt"),
            objectFit: getComputedStyle(img).objectFit,
            boxWidth: Math.round(rect.width),
            boxTop: Math.round(rect.top),
          };
        });
        const heroBottom = Math.round(document.querySelector("#webapp .shot-hero").getBoundingClientRect().bottom);
        const gridTop = Math.round(document.querySelector("#webapp .shot-grid").getBoundingClientRect().top);
        const recoveredCap = document.querySelector('#webapp .shot-card[data-shot="event-details-recovered"] figcaption')?.textContent?.trim();
        return { shots, heroGap: gridTop - heroBottom, recoveredCap };
      });

      assert.deepEqual(desktopSnap.shots.map(s => s.id), EXPECTED_SHOTS);
      assert.ok(desktopSnap.heroGap >= 32, `hero caption needs >= 32px breathing room, got ${desktopSnap.heroGap}px`);
      assert.equal(desktopSnap.recoveredCap, "After a successful resubmit, the history shows the failure, the resubmit and the completion.");
      for (const s of desktopSnap.shots) {
        assert.equal(s.loading, "lazy");
        assert.ok(Number(s.width) > 0 && Number(s.height) > 0);
        assert.ok(s.alt && s.alt.length > 20);
        assert.match(s.src, new RegExp(`${s.id}-desktop-dark\\.webp$`));
      }
      assert.ok(desktopSnap.shots[0].boxWidth >= 900);
      for (const s of desktopSnap.shots.slice(1)) {
        assert.equal(s.objectFit, "cover");
      }
      assert.ok(Math.abs(desktopSnap.shots[1].boxTop - desktopSnap.shots[2].boxTop) <= 4, "shots 2 & 3 should share a row");
      assert.ok(Math.abs(desktopSnap.shots[3].boxTop - desktopSnap.shots[4].boxTop) <= 4, "shots 4 & 5 should share a row");

      // Switch to light theme via #themeToggle.
      await page.locator("#themeToggle").click();
      await page.waitForFunction(() =>
        [...document.querySelectorAll("#webapp img")].every(img => /-desktop-light\.webp$/.test(img.currentSrc) && img.complete && img.naturalWidth > 0)
      );

      // Keyboard lightbox opens full intrinsic pixel size at top-left, locks body scroll, Escape restores focus.
      const firstTrigger = page.locator("#webapp .shot-trigger").first();
      await firstTrigger.focus();
      await page.keyboard.press("Enter");
      const dialog = page.locator("dialog.shot-dialog");
      assert.equal(await dialog.evaluate(el => el.open), true);
      await page.waitForFunction(() => {
        const img = document.getElementById("shotDialogImg");
        return Boolean(img && img.complete && img.naturalWidth >= 2000);
      });
      const dialogImgSrc = await dialog.locator("img").getAttribute("src");
      assert.match(dialogImgSrc ?? "", /event-details-failed-desktop-light\.webp$/);

      const dlgCheck = await page.evaluate(() => {
        const body = document.getElementById("shotDialogBody");
        const img = document.getElementById("shotDialogImg");
        return {
          tabIndex: body.getAttribute("tabindex"),
          scrollTop: body.scrollTop,
          scrollLeft: body.scrollLeft,
          renderedWidth: Math.round(img.getBoundingClientRect().width),
          naturalWidth: img.naturalWidth,
          scrollWidth: body.scrollWidth,
          clientWidth: body.clientWidth,
          rootOverflow: getComputedStyle(document.documentElement).overflow,
          closeVisible: document.getElementById("shotDialogClose").getBoundingClientRect().height >= 44,
        };
      });
      assert.equal(dlgCheck.tabIndex, "0", "scrollable lightbox region must be keyboard-focusable");
      assert.equal(dlgCheck.scrollTop, 0);
      assert.equal(dlgCheck.scrollLeft, 0);
      assert.ok(dlgCheck.renderedWidth >= dlgCheck.naturalWidth - 2, `lightbox must show full pixel width (${dlgCheck.renderedWidth} vs ${dlgCheck.naturalWidth})`);
      assert.ok(dlgCheck.scrollWidth > dlgCheck.clientWidth, "full-size 2720px image should scroll inside dialog");
      assert.equal(dlgCheck.rootOverflow, "hidden", "background page scroll must lock while dialog is open");
      assert.equal(dlgCheck.closeVisible, true);

      await page.keyboard.press("Escape");
      assert.equal(await dialog.evaluate(el => el.open), false);
      assert.equal(await page.evaluate(() => document.activeElement?.closest(".shot-card")?.getAttribute("data-shot")), "event-details-failed");

      // Click opens second shot; Close button dismisses dialog and restores focus to second trigger.
      const blockedTrigger = page.locator('#webapp .shot-card[data-shot="event-details-blocked"] .shot-trigger');
      await blockedTrigger.click();
      assert.equal(await dialog.evaluate(el => el.open), true);
      await dialog.locator(".shot-dialog-close").click();
      assert.equal(await dialog.evaluate(el => el.open), false);
      assert.equal(
        await page.evaluate(() => document.activeElement?.closest(".shot-card")?.getAttribute("data-shot")),
        "event-details-blocked"
      );

      // Theme change closes open dialog and keeps focus on a visible element.
      await blockedTrigger.click();
      assert.equal(await dialog.evaluate(el => el.open), true);
      await page.evaluate(() => document.documentElement.setAttribute("data-theme", "dark"));
      await nextFrame(page);
      assert.equal(await dialog.evaluate(el => el.open), false, "theme change must close open dialog");

      // Resize to phone while viewing a desktop-only card closes dialog and moves focus to a visible trigger.
      await blockedTrigger.click();
      assert.equal(await dialog.evaluate(el => el.open), true);
      await page.setViewportSize({ width: 390, height: 844 });
      await nextFrame(page);
      assert.equal(await dialog.evaluate(el => el.open), false, "width change must close open dialog");
      const focusedVisible = await page.evaluate(() => {
        const el = document.activeElement;
        return Boolean(el && el.closest("#webapp") && getComputedStyle(el).display !== "none" && el.getBoundingClientRect().width > 0);
      });
      assert.equal(focusedVisible, true, "closing dialog after hiding its trigger must focus a visible element");
    })(),

    (async () => {
      // Phone first-view byte budget (< 500 KB), 3 compact cuts, and desktop grouping shot on phone.
      const { page, getTransferBytes } = await openPage(t, { viewport: { width: 390, height: 844 }, colorScheme: "light" });
      const initialBytes = getTransferBytes();
      assert.ok(initialBytes < 500 * 1024, `phone first-view transfer must stay < 500 KB, got ${Math.round(initialBytes / 1024)} KB`);

      for (const shot of PHONE_VISIBLE_SHOTS) {
        await page.locator(`#webapp .shot-card[data-shot="${shot}"] img`).scrollIntoViewIfNeeded();
      }
      await page.waitForFunction(() =>
        [...document.querySelectorAll('#webapp .shot-card:not(.shot-mobile-only-hide) img')].every(img => img.complete && img.naturalWidth > 0)
      );

      const phoneInfo = await page.evaluate(() => {
        const visibleCards = [...document.querySelectorAll("#webapp .shot-card")]
          .filter(c => getComputedStyle(c).display !== "none")
          .map(c => {
            const img = c.querySelector("img");
            const pic = c.querySelector("picture");
            const picRect = pic.getBoundingClientRect();
            const imgRect = img.getBoundingClientRect();
            const zoomRect = c.querySelector(".shot-zoom").getBoundingClientRect();
            return {
              id: c.getAttribute("data-shot"),
              src: img.currentSrc,
              alt: img.alt,
              picOverflow: getComputedStyle(pic).overflow,
              picRect: { left: picRect.left, top: picRect.top, right: picRect.right, bottom: picRect.bottom, width: picRect.width, height: picRect.height },
              imgRect: { left: imgRect.left, top: imgRect.top, right: imgRect.right, bottom: imgRect.bottom, width: imgRect.width, height: imgRect.height },
              triggerHeight: Math.round(c.querySelector(".shot-trigger").getBoundingClientRect().height),
              zoomBelowPicture: zoomRect.top >= picRect.bottom - 1,
            };
          });
        const notesEl = document.querySelector("#webapp .shot-mobile-notes");
        const notesVisible = getComputedStyle(notesEl).display !== "none";
        const notesText = notesEl?.innerText ?? "";
        const sectionHeight = Math.round(document.querySelector("#webapp").getBoundingClientRect().height);
        return { visibleCards, notesVisible, notesText, sectionHeight };
      });

      assert.deepEqual(phoneInfo.visibleCards.map(c => c.id), PHONE_VISIBLE_SHOTS);
      for (const c of phoneInfo.visibleCards) {
        assert.ok(c.triggerHeight <= 422, `${c.id} phone cut must be <= 420px tall, got ${c.triggerHeight}px`);
      }
      assert.match(phoneInfo.visibleCards[0].src, /event-details-failed-mobile-light\.webp$/);
      assert.match(phoneInfo.visibleCards[1].src, /failed-group-by-error-desktop-light\.webp$/, "phone grouping card must show desktop Group by error image");
      assert.match(phoneInfo.visibleCards[1].alt, /Group by error/i);
      const grp = phoneInfo.visibleCards[1];
      assert.equal(grp.picOverflow, "hidden", "phone grouping frame must clip overflow");
      assert.ok(grp.imgRect.width >= grp.picRect.width * 1.7, `phone grouping img must be >= 1.7x wider than frame (${Math.round(grp.imgRect.width)} vs ${Math.round(grp.picRect.width)})`);
      // Verify the Group by error table area (left 2%..50%, vertical 70%..94% of the desktop image) sits inside the visible frame.
      const tableLeft = grp.imgRect.left + grp.imgRect.width * 0.02;
      const tableRight = grp.imgRect.left + grp.imgRect.width * 0.5;
      const tableTop = grp.imgRect.top + grp.imgRect.height * 0.7;
      const tableBottom = grp.imgRect.top + grp.imgRect.height * 0.94;
      assert.ok(tableLeft >= grp.picRect.left - 2 && tableRight <= grp.picRect.right + 4, "left table columns must sit inside frame horizontally");
      assert.ok(tableTop >= grp.picRect.top - 2 && tableBottom <= grp.picRect.bottom + 2, "error group rows must sit inside frame vertically");
      assert.equal(grp.zoomBelowPicture, true, "phone grouping Enlarge badge must sit outside the picture so it covers nothing");
      assert.match(phoneInfo.visibleCards[2].src, /monitor-mobile-light\.webp$/);
      assert.equal(phoneInfo.notesVisible, true, "blocked/recovered notes must show under hero on phone");
      assert.match(phoneInfo.notesText, /Later messages of the same session wait behind it/);
      assert.match(phoneInfo.notesText, /shows the failure, the resubmit and the completion/);
      assert.ok(phoneInfo.sectionHeight < 2200, `#webapp on phone must stay compact (< 2200px), got ${phoneInfo.sectionHeight}px`);
    })(),

    (async () => {
      // Zero-JS readability: all 5 fallback links point to real existing .webp files under site-next/.
      const { page } = await openPage(t, { viewport: { width: 1280, height: 900 }, javaScriptEnabled: false, colorScheme: "light" });
      const links = await page.evaluate(() =>
        [...document.querySelectorAll("#webapp .shot-trigger")].map(a => a.getAttribute("href") ?? "")
      );
      assert.equal(links.length, 5);
      for (const href of links) {
        assert.match(href, /^images\/webapp\/.+\.webp$/);
        assert.ok(await exists(path.join(siteNextDir, href)), `zero-JS fallback target missing: ${href}`);
      }
      // Unused phone sources removed from desktop-only blocked/recovered cards.
      const unusedMobile = await page.evaluate(() =>
        document.querySelectorAll('.shot-mobile-only-hide source[data-bp="mobile"]').length
      );
      assert.equal(unusedMobile, 0, "hidden-on-phone cards must not carry unreachable mobile <source> variants");
    })(),
  ]);
});

test("widths 320 to 1440 (default + wide font), full-width phone table + labels, SVG hidden <= 1000px, WCAG AA contrast including SVG, and CLS < 0.02", async t => {
  const widths = [320, 360, 390, 640, 768, 960, 1024, 1280, 1440];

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
            if (el.matches(".shot-picture img") && getComputedStyle(el.parentElement).overflowX === "hidden") continue;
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
        const tds = [...document.querySelectorAll("#service-bus table td")];
        const minTdRatio = Math.min(...tds.map(td => td.getBoundingClientRect().width / containerW));
        const mobileLabels = tds.slice(0, 2).map(td => getComputedStyle(td, "::before").content);
        return {
          scrollWidth: document.documentElement.scrollWidth,
          innerWidth: vw,
          outside,
          tooSmall,
          archSvgVisible,
          minTdRatio,
          mobileLabels,
        };
      });

      assert.ok(res.scrollWidth <= res.innerWidth, `${label} @${width}px overflowed (${res.scrollWidth} > ${res.innerWidth})`);
      assert.deepEqual(res.outside, [], `${label} @${width}px elements outside viewport: ${JSON.stringify(res.outside)}`);
      assert.deepEqual(res.tooSmall, [], `${label} @${width}px text below 12px: ${JSON.stringify(res.tooSmall)}`);
      if (width <= 1000) {
        assert.equal(res.archSvgVisible, false, `${label} @${width}px SVG should switch to the list below 1000px`);
      } else {
        assert.equal(res.archSvgVisible, true, `${label} @${width}px SVG should be visible above 1000px`);
      }
      if (width <= 760) {
        assert.ok(res.minTdRatio >= 0.95, `${label} @${width}px mobile table cells must be full width`);
        assert.deepEqual(res.mobileLabels, ['"Azure Service Bus"', '"With NimBus"'], `${label} @${width}px mobile column labels`);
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

      // Check SVG <text> fill contrast against the innermost enclosing SVG <rect> fill (or diagram surface).
      const svg = document.querySelector("#how-it-works svg.arch-svg");
      if (svg) {
        const rects = [...svg.querySelectorAll("rect")].map(r => ({
          box: r.getBoundingClientRect(),
          fill: parse(getComputedStyle(r).fill),
        }));
        const fallbackBg = effBg(svg);
        for (const tEl of svg.querySelectorAll("text")) {
          const tb = tEl.getBoundingClientRect();
          if (tb.width === 0 || tb.height === 0) continue;
          const cx = tb.left + tb.width / 2;
          const cy = tb.top + tb.height / 2;
          const enclosing = rects
            .filter(r => r.fill && cx >= r.box.left && cx <= r.box.right && cy >= r.box.top && cy <= r.box.bottom)
            .sort((a, b) => a.box.width * a.box.height - b.box.width * b.box.height)[0];
          const bg = enclosing ? enclosing.fill : fallbackBg;
          const fg = parse(getComputedStyle(tEl).fill);
          const cr = fg && bg ? ratio(fg, bg) : 0;
          if (cr < 4.5) {
            failures.push({ sec: "svg", text: tEl.textContent.trim(), cr: Number(cr.toFixed(2)), threshold: 4.5 });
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

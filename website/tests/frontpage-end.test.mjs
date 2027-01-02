// Playwright & pure-Node tests for what site/index.html says and where it leads:
// its sections, plain words, next step, developer links, footer and old anchors. Also incident-story.html.
// From website/ after npm ci and npx playwright install chromium.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { access, readdir, readFile, stat } from "node:fs/promises";
import { createRequire } from "node:module";
import http from "node:http";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

const require = createRequire(import.meta.url);
const sidebars = require("../sidebars.js");

const repoRoot = fileURLToPath(new URL("../../", import.meta.url));
const siteDir = path.join(repoRoot, "site");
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

const EXPECTED_SECTIONS = [
  ["", "See what gets stuck between your systems. Fix it."],
  ["recovery", "See it happen: one update gets stuck."],
  ["use-cases", "Does this sound familiar?"],
  ["webapp", "This is what it looks like."],
  ["agents", "Put your AI agent to work. You set the limits."],
  ["good-to-know", "What you get, and what it takes."],
  ["behind", "Which of your connections worries you most?"],
  ["developers", "Are you a developer?"],
];

// The page is for people who decide, not for developers: these words belong on the other pages.
const DEVELOPER_WORDS = /\b(endpoints?|sessions?|queues?|dead-letter|message bus|Service Bus|\.NET|NuGet|SDK|API|CLI|MCP|adapters?|resubmit|deferred|payload|repository|Cosmos DB|SQL Server|topology|dnx|aspire|git clone)\b/i;

const LEGACY_ANCHORS = [
  "main",
  "use-cases",
  "recovery",
  "blocked-account",
  "other-account",
  "operations",
  "agents",
  "demo-video",
  "developers",
  "run-locally",
  "how-it-works",
  "features",
  "service-bus",
  "code",
];

const EXPECTED_FOOTER_LINKS = [
  { label: "Documentation", href: "docs/" },
  { label: "How it works", href: "platform.html" },
  { label: "Features", href: "features.html" },
  { label: "Try locally", href: "getting-started.html" },
  { label: "GitHub", href: "https://github.com/context-and-oss/NimBus" },
  { label: "Releases", href: "https://github.com/context-and-oss/NimBus/releases" },
  { label: "NuGet", href: "https://www.nuget.org/packages?q=Akaule.NimBus" },
  { label: "License", href: "https://github.com/context-and-oss/NimBus/blob/master/LICENSE" },
  { label: "Security", href: "https://github.com/context-and-oss/NimBus/security" },
];

const RUN_SOURCE_FILES = [
  "README.md",
  "global.json",
  "samples/CrmErpDemo/README.md",
  "samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj",
  "src/NimBus.WebApp/ClientApp/package-lock.json",
];

const BANNED_END_WORDS = [
  /\bidempotently\b/i,
  /\btriage\b/i,
  /\bsettles?\b/i,
  /\bFIFO\b/,
  /\bManager commands?\b/i,
  /\bManager topic\b/i,
  /\bjournaled\b/i,
  /\bconformance-tested contract\b/i,
  /\bstranded sessions?\b/i,
  /\bFederated Identity Credentials?\b/i,
];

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

// Parse exact YAML list entries under on.<event>.paths so substring collisions cannot pass.
function parseWorkflowPaths(workflow, eventName) {
  const lines = workflow.split(/\r?\n/);
  const out = [];
  let inEvent = false;
  let inPaths = false;
  for (const line of lines) {
    if (/^  \w+:/.test(line)) {
      inEvent = line.trim() === `${eventName}:`;
      inPaths = false;
      continue;
    }
    if (!inEvent) continue;
    if (/^    \w+:/.test(line)) {
      inPaths = line.trim() === "paths:";
      continue;
    }
    if (inPaths) {
      const m = line.match(/^      -\s+(.+)$/);
      if (m) out.push(m[1].trim().replace(/^["']|["']$/g, ""));
    }
  }
  return out;
}

function verifyWorkflowTriggers(workflow) {
  const pushPaths = parseWorkflowPaths(workflow, "push");
  const prPaths = parseWorkflowPaths(workflow, "pull_request");
  for (const src of RUN_SOURCE_FILES) {
    assert.equal(pushPaths.includes(src), false, `pages.yml on.push.paths must NOT include ${src}`);
    assert.equal(prPaths.includes(src), true, `pages.yml on.pull_request.paths must include ${src}`);
  }
}

function slugifyHeading(text) {
  return text
    .replace(/`([^`]+)`/g, "$1")
    .replace(/\[([^\]]+)\]\([^)]+\)/g, "$1")
    .toLowerCase()
    .replace(/[^a-z0-9\s-]/g, "")
    .trim()
    .replace(/\s+/g, "-");
}

async function verifyDocLink(href, docsDir, cache) {
  assert.ok(href.startsWith("docs/"), `doc link must point to docs/, got ${href}`);
  const [rawPath, fragment] = href.slice("docs/".length).split("#");
  const docId = rawPath.replace(/\/$/, "") || "README";
  assert.ok(SIDEBAR_DOC_IDS.has(docId), `doc id '${docId}' missing from sidebars.js`);
  if (fragment) {
    let slugs = cache.get(docId);
    if (!slugs) {
      const mdPath = path.join(docsDir, `${docId}.md`);
      const md = await readFile(mdPath, "utf8");
      slugs = new Set([...md.matchAll(/^#{1,6}\s+(.+)$/gm)].map(m => slugifyHeading(m[1])));
      cache.set(docId, slugs);
    }
    assert.ok(slugs.has(fragment), `doc fragment '#${fragment}' missing from docs/${docId}.md`);
  }
}

async function startServer() {
  server = http.createServer(async (req, res) => {
    const pathname = decodeURIComponent(new URL(req.url, "http://127.0.0.1").pathname);
    if (pathname.startsWith(`${BASE_PREFIX}/`)) {
      const rel = pathname.slice(BASE_PREFIX.length + 1) || "index.html";
      const candidate = path.resolve(siteDir, rel);
      if ((candidate === siteDir || candidate.startsWith(`${siteDir}${path.sep}`)) && (await exists(candidate))) {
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
  let transferCrlfBytes = 0;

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
        const ct = response.headers()["content-type"] ?? "";
        if (/^text\/|javascript|svg/.test(ct)) {
          transferCrlfBytes += Buffer.byteLength(buf.toString("utf8").replace(/\r?\n/g, "\r\n"));
        } else {
          transferCrlfBytes += buf.byteLength;
        }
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
    getTransferCrlfBytes: () => transferCrlfBytes,
  };
}

const nextFrame = page => page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => resolve())));

test("pages.yml triggers PR checks on the files the run instructions come from", async () => {
  const workflow = await readFile(pagesWorkflowPath, "utf8");
  verifyWorkflowTriggers(workflow);
  // Removing root README.md must fail even though samples/CrmErpDemo/README.md shares the suffix.
  assert.throws(
    () => verifyWorkflowTriggers(workflow.replace(/      - "README\.md"\r?\n/, "")),
    /README\.md/
  );
});

test("the front page introduces NimBus in plain words, ends on one next step, and keeps developer links, footer and old anchors", async t => {
  const { page, externalRequests, failedAssets } = await openPage(t, { viewport: { width: 1440, height: 900 } });
  assert.deepEqual(externalRequests, []);
  assert.deepEqual(failedAssets, []);
  const data = await page.evaluate(() => {
    const clean = el => el?.textContent.replace(/\s+/g, " ").trim() ?? "";
    const links = sel => [...document.querySelectorAll(sel)].map(a => ({ label: clean(a), href: a.getAttribute("href") }));
    return {
      sections: [...document.querySelectorAll("main > section")].map(s => [s.id, clean(s.querySelector("h1, h2"))]),
      introduction: [...document.querySelectorAll("main > section:not(#developers)")].map(s => s.innerText).join("\n"),
      developerLinks: links("#developers a"),
      mainButtons: links(".opening .btn, #behind .btn"),
      code: document.querySelectorAll("main pre, main code").length,
      footer: links("footer.site-footer .footer-links a"),
      ids: [...document.querySelectorAll("[id]")].map(el => el.id),
    };
  });
  assert.deepEqual(data.sections, EXPECTED_SECTIONS);
  assert.doesNotMatch(data.introduction, DEVELOPER_WORDS);
  assert.equal(data.code, 0, "no code or commands on the front page");
  const video = "https://www.youtube.com/watch?v=jZ99gbYZLqU";
  const contact = "https://contextand.com/about-us/get-in-touch";
  assert.deepEqual(data.mainButtons, [
    { label: "See it happen", href: "#recovery" },
    { label: "Watch the video · 8 min", href: video },
    { label: "Talk to Context&", href: contact },
    { label: "Watch the video · 8 min", href: video },
  ]);
  assert.deepEqual(data.developerLinks.map(l => l.href), [
    "https://github.com/context-and-oss/NimBus",
    "https://github.com/context-and-oss/NimBus#readme",
    "docs/",
    "getting-started.html",
    "platform.html",
    "features.html",
    "demo/",
    "incident-story.html",
    "docs/mcp-server",
  ]);
  assert.deepEqual(data.footer, EXPECTED_FOOTER_LINKS);
  for (const id of LEGACY_ANCHORS) assert.ok(data.ids.includes(id), `old anchor #${id} missing from site/index.html`);
});

test("the AI agent section says what an agent can do, who decides, what is off and who can help, and fits without JavaScript and with large text", async t => {
  const { page } = await openPage(t, { viewport: { width: 1440, height: 900 }, javaScriptEnabled: false });
  const section = page.locator("#agents");
  const text = (await section.innerText()).replace(/\s+/g, " ");
  for (const fact of [
    "which kinds of update are listed",
    "If you allow it, it can send the update again by itself",
    "A person corrects and approves",
    "Working alone, it cannot skip a stuck update or change what it says",
    "NimBus checks that it is complete, not that the agent is right",
    "Off until you switch it on",
    "You bring the agent. NimBus itself calls no AI model",
    "No agent yet? Context&, the company behind NimBus, can help you choose one, connect it and set its limits.",
  ]) assert.ok(text.includes(fact), `missing: ${fact}`);
  assert.deepEqual(await section.locator("a").evaluateAll(as => as.map(a => a.getAttribute("href"))), ["incident-story.html", "https://contextand.com/about-us/get-in-touch"]);

  for (const rootSize of ["16px", "24px"]) {
    for (const width of [320, 390, 820, 821, 1024, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      await page.evaluate(size => { document.documentElement.style.fontSize = size; }, rootSize);
      const cut = await section.evaluate(el => [...el.querySelectorAll("*")].filter(e => {
        if (e.closest("svg")) return false;
        const r = e.getBoundingClientRect(), box = (e.parentElement.closest(".job-card, .agent-job") ?? el).getBoundingClientRect();
        return r.right > box.right + 0.5 || r.left < box.left - 0.5 || r.right > innerWidth || e.scrollWidth > e.clientWidth + 1 && e.clientWidth > 0;
      }).map(e => e.textContent.trim().slice(0, 30)));
      assert.deepEqual(cut, [], `text outside its box at ${width}px, ${rootSize}`);
    }
  }
});

test("incident-story.html renders approved five-step text, light/dark WCAG AA contrast, no-JS layout, and 320-1440px fit", async t => {
  const docsDir = path.join(repoRoot, "docs");
  const headingCache = new Map();
  const openStory = async (opts = {}) => {
    const page = await browser.newPage(opts);
    t.after(() => page.close());
    const ext = [], bad = [];
    await page.route("**/*", route => {
      const u = new URL(route.request().url());
      if (u.origin !== origin && u.protocol !== "data:") { ext.push(u.href); return route.abort(); }
      return route.continue();
    });
    page.on("response", r => { if (r.status() >= 400) bad.push(`${r.status()} ${new URL(r.url()).pathname}`); });
    const res = await page.goto(`${origin}${BASE_PREFIX}/incident-story.html`, { waitUntil: "networkidle" });
    assert.equal(res.status(), 200);
    assert.deepEqual(ext, []);
    assert.deepEqual(bad, []);
    return page;
  };

  for (const [colorScheme, expectedBg] of [["dark", "rgb(15, 14, 11)"], ["light", "rgb(244, 242, 234)"]]) {
    const page = await openStory({ viewport: { width: 1280, height: 900 }, colorScheme });
    assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor), expectedBg);
    const info = await page.evaluate(() => {
      const headings = [...document.querySelectorAll("main h1, main h2, main h3, main h4")].map(h => h.tagName);
      const steps = [...document.querySelectorAll("ol.inc-steps > li")].map(li => ({
        title: li.querySelector("h2")?.textContent?.trim() ?? "",
        actor: li.querySelector(".inc-who")?.textContent?.trim() ?? "",
        body: li.querySelector("p")?.textContent?.replace(/\s+/g, " ").trim() ?? "",
      }));
      const parse = str => {
        const m = str?.match(/rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:[,/\s]+([\d.]+))?\s*\)/i);
        return m ? { r: +m[1], g: +m[2], b: +m[3], a: m[4] === undefined ? 1 : +m[4] } : null;
      };
      const comp = (fg, bg) => { const a = fg.a + bg.a * (1 - fg.a); return a ? { r: (fg.r * fg.a + bg.r * bg.a * (1 - fg.a)) / a, g: (fg.g * fg.a + bg.g * bg.a * (1 - fg.a)) / a, b: (fg.b * fg.a + bg.b * bg.a * (1 - fg.a)) / a, a } : { r: 0, g: 0, b: 0, a: 0 }; };
      const effBg = el => { const c = []; for (let p = el; p; p = p.parentElement) { const bg = parse(getComputedStyle(p).backgroundColor); if (bg && bg.a > 0) c.push(bg); } return c.reduceRight((a, x) => comp(x, a), { r: 255, g: 255, b: 255, a: 1 }); };
      const lum = ({ r, g, b }) => [r, g, b].map(v => ((v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4)).reduce((a, v, i) => a + v * [0.2126, 0.7152, 0.0722][i], 0);
      const contrastBad = [];
      const w = document.createTreeWalker(document.querySelector("main"), NodeFilter.SHOW_TEXT);
      for (let n = w.nextNode(); n; n = w.nextNode()) {
        if (!n.nodeValue?.trim()) continue;
        const el = n.parentElement, s = getComputedStyle(el), r = el.getBoundingClientRect();
        if (s.display === "none" || !r.width || !r.height) continue;
        const bg = effBg(el), fg0 = parse(s.color), fg = fg0.a < 1 ? comp(fg0, bg) : fg0;
        const cr = (Math.max(lum(fg), lum(bg)) + 0.05) / (Math.min(lum(fg), lum(bg)) + 0.05);
        const minCr = parseFloat(s.fontSize) >= 24 || (parseFloat(s.fontSize) >= 18.66 && (parseInt(s.fontWeight, 10) || 400) >= 700) ? 3.0 : 4.5;
        if (cr < minCr) contrastBad.push({ text: el.textContent.trim().slice(0, 28), cr: Number(cr.toFixed(2)), minCr });
      }
      return {
        metaDesc: document.querySelector('meta[name="description"]')?.getAttribute("content") ?? "",
        ogDesc: document.querySelector('meta[property="og:description"]')?.getAttribute("content") ?? "",
        h1: document.querySelector("main h1")?.textContent?.trim() ?? "",
        lead: document.querySelector("main .band-lead")?.textContent?.replace(/\s+/g, " ").trim() ?? "",
        note: document.querySelector("main .inc-note")?.textContent?.replace(/\s+/g, " ").trim() ?? "",
        listRole: document.querySelector("ol.inc-steps")?.getAttribute("role") ?? "",
        stepNums: [...document.querySelectorAll("ol.inc-steps .inc-num")].map(el => ({
          text: el.textContent?.trim() ?? "",
          ariaHidden: el.getAttribute("aria-hidden"),
        })),
        bandBorderBottom: getComputedStyle(document.querySelector("main .band")).borderBottomWidth,
        links: [...document.querySelectorAll("main .inc-links a")].map(a => a.getAttribute("href") ?? ""),
        headings, steps, contrastBad,
        text: document.querySelector("main")?.textContent?.replace(/\s+/g, " ").trim() ?? "",
      };
    });
    assert.deepEqual(info.contrastBad, [], `incident-story.html ${colorScheme} WCAG AA failures`);
    assert.match(info.metaDesc, /^An example\b/, "meta description must frame the page as an example");
    assert.match(info.ogDesc, /^An example\b/, "og:description must frame the page as an example");
    assert.equal(info.h1, "One failure, five steps");
    assert.equal(info.lead, "An example: your own agent helps with a failed message. The MCP endpoint and failure classification are switched on.");
    assert.equal(info.note, "The MCP endpoint is off until switched on. NimBus Ops Agent, a separate agent for this work, is private and is not included with NimBus.");
    assert.equal(info.listRole, "list", "ol.inc-steps must carry role='list'");
    assert.deepEqual(info.stepNums, [
      { text: "01", ariaHidden: null },
      { text: "02", ariaHidden: null },
      { text: "03", ariaHidden: null },
      { text: "04", ariaHidden: null },
      { text: "05", ariaHidden: null },
    ], "step numbers must be readable by screen readers");
    assert.equal(info.bandBorderBottom, "0px", "band bottom border must be removed above footer");
    assert.equal((info.text.match(/Ops Agent/g) || []).length, 1, "Ops Agent notice must appear once on the page");
    assert.deepEqual(info.headings, ["H1", "H2", "H2", "H2", "H2", "H2"]);
    assert.deepEqual(info.steps, [
      { title: "Seen", actor: "NimBus", body: "A handler error leaves a message marked Failed. Later messages in its session wait; other sessions go on. An alert can notify the agent." },
      { title: "Evidence", actor: "Agent", body: "The agent reads the error, the retry count and any earlier failures of this event. The payload is left out by default, but an error text can still contain values from it." },
      { title: "Judged", actor: "Agent", body: "The agent answers a fixed set of questions about the failure. The answers are advice and change no message. NimBus itself calls no model." },
      { title: "Permitted action", actor: "Agent or person", body: "An unattended agent can resubmit within the limits an Owner has set. For a wrong value it flags the field, and a person enters and approves the correction." },
      { title: "Checked", actor: "NimBus or person", body: "NimBus records the result it observes. If the outcome is unknown, it does not send the message again on its own. A person must decide." },
    ]);
    assert.deepEqual(info.links, ["docs/failure-agent", "docs/mcp-server#approval-requests", "./#agents"]);
    for (const href of info.links.filter(l => l.startsWith("docs/"))) await verifyDocLink(href, docsDir, headingCache);
    for (const rx of [...BANNED_END_WORDS, /\bnimbus_[a-z_]+/i, /\bscrubbed\b/i, /\bredacted\b/i, /\breplay in order\b/i, /\bcan never\b/i, /\bOutcomeUnknown\b/, /\badapter MCP\b/i, /coming soon|roadmap|quarter|202\d/i]) {
      assert.equal(rx.test(info.text), false, `incident-story.html must not contain ${rx}`);
    }
    for (const width of [320, 390, 768, 1280, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      await nextFrame(page);
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `incident-story.html ${colorScheme} overflow at ${width}px`);
    }
  }

  const noJs = await openStory({ viewport: { width: 390, height: 844 }, colorScheme: "light", javaScriptEnabled: false });
  assert.equal(await noJs.locator("button:visible").count(), 0, "incident-story.html no-JS must show zero visible buttons");
  assert.equal(await noJs.locator("ol.inc-steps > li:visible").count(), 5, "all 5 steps visible without JS");
  assert.ok(await noJs.evaluate(() => document.documentElement.scrollWidth <= innerWidth), "incident-story.html no-JS overflow at 390px");
});

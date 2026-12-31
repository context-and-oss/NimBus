// Playwright & pure-Node tests for the end sections of site/index.html
// (Everything it has, Run it, Agents in operation, Who stands behind it, Footer, Anchors).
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

const EXPECTED_END_SECTIONS = [
  { id: "features", h2: "What NimBus has, in eight areas." },
  { id: "run-locally", h2: "Run the CRM and ERP sample on your machine." },
  { id: "agents", h2: "Connect your own agent." },
  { id: "behind", h2: "Open source, MIT licensed." },
];

// Target release version shown in the front page's local-run commands (separate from screenshot capture tag).
const COMMAND_RELEASE_VERSION = "6.0.0";

const EXPECTED_AREAS = [
  { key: "order", title: "Order", visual: "svg", count: 10 },
  { key: "recovery", title: "Recovery", visual: "svg", count: 9 },
  { key: "visibility", title: "Seeing what happens", visual: "svg", count: 13 },
  { key: "developer", title: "Developer tools", visual: "svg", count: 8 },
  { key: "hosting", title: "Hosting and deployment", visual: "svg", count: 7 },
  { key: "security", title: "Security and roles", visual: "svg", count: 5 },
  { key: "agents", title: "Agents (MCP)", visual: "svg", count: 7 },
  { key: "extensions", title: "Extensions", visual: "svg", count: 7 },
];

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

// Verify displayed local-run commands and prerequisites against repo docs & config so drift cannot go unnoticed.
function verifyRunCommandsAgainstDocs({ commands, version, prereqText, readme, sampleReadme, gettingStarted, appHostCsproj, globalJson, clientAppLockJson }) {
  assert.equal(commands.length, 3, `expected 3 run commands, got ${commands.length}`);

  // 1. Preflight command matches README doctor --local with pinned @<version>.
  const expectedDoctor = `dnx Akaule.NimBus.CommandLine@${version} -- doctor --local`;
  assert.equal(commands[0], expectedDoctor, `command 1 mismatch: got '${commands[0]}'`);
  assert.ok(readme.includes("dnx Akaule.NimBus.CommandLine -- doctor --local"), "README.md must contain doctor --local");
  assert.ok(gettingStarted.includes("dnx Akaule.NimBus.CommandLine -- doctor --local"), "site/getting-started.html must contain doctor --local");

  // 2. Clone with release tag and cd NimBus on its own line (no && for Windows PowerShell).
  const expectedClone = `git clone --depth 1 --branch v${version} https://github.com/context-and-oss/NimBus.git\ncd NimBus`;
  assert.equal(commands[1], expectedClone, `command 2 must clone v${version} and cd NimBus on its own line: '${commands[1]}'`);
  assert.equal(commands[1].includes("&&"), false, "command 2 must not use && (breaks Windows PowerShell)");
  assert.ok(gettingStarted.includes("git clone --depth 1") && gettingStarted.includes("https://github.com/context-and-oss/NimBus.git"), "site/getting-started.html must contain the git clone command");

  // 3. Default Aspire run command sits alone on its own line in samples/CrmErpDemo/README.md (not just a flagged variant).
  const aspireRun = "aspire run --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj";
  assert.equal(commands[2], aspireRun, `command 3 mismatch: got '${commands[2]}'`);
  const defaultAspireRx = /^aspire run --apphost samples\/CrmErpDemo\/CrmErpDemo\.AppHost\/CrmErpDemo\.AppHost\.csproj$/m;
  assert.match(sampleReadme, defaultAspireRx, "samples/CrmErpDemo/README.md must contain the default aspire run command on its own line");
  assert.ok(gettingStarted.includes(aspireRun), "site/getting-started.html must contain the aspire run command");

  // 4. Every displayed prerequisite matches repo config and the ## Prerequisites block specifically.
  const prereqBlock = sampleReadme.match(/^## Prerequisites\r?\n([\s\S]*?)(?=^## )/m)?.[1] ?? "";
  assert.ok(prereqBlock.length > 0, "samples/CrmErpDemo/README.md must contain a ## Prerequisites section");

  const aspireVer = appHostCsproj.match(/Include="Aspire\.Hosting\.AppHost"\s+Version="([^"]+)"/)?.[1];
  assert.ok(aspireVer, "AppHost csproj must declare Aspire.Hosting.AppHost version");
  assert.ok(prereqBlock.includes(aspireVer) && prereqText.includes(`Aspire CLI ${aspireVer}`), `prerequisites must name Aspire CLI ${aspireVer}`);

  const sdkVer = JSON.parse(globalJson)?.sdk?.version;
  assert.ok(sdkVer, "global.json must declare sdk.version");
  const sdkBand = sdkVer.replace(/\d{2}$/, "xx");
  assert.ok(prereqBlock.includes(".NET 10 SDK") && prereqText.includes(`.NET SDK ${sdkBand}`), `prerequisites must name .NET SDK ${sdkBand}`);
  assert.ok(/\bGit\b/.test(prereqText), "prerequisites must include Git");
  assert.ok(/\bDocker\b/.test(prereqBlock) && /\bDocker\b/.test(prereqText) && /\bPodman\b/.test(prereqText), "prerequisites must include Docker and Podman");
  const jsdomNodeEngine = JSON.parse(clientAppLockJson)?.packages?.["node_modules/jsdom"]?.engines?.node ?? "";
  const nodeMin = jsdomNodeEngine.match(/\^(22\.\d+\.\d+)/)?.[1];
  assert.ok(nodeMin, "ClientApp package-lock.json must declare jsdom Node 22.x floor");
  assert.ok(/Node\.js\s+22\+/.test(prereqBlock) && prereqText.includes(`Node.js ${nodeMin}`) && /\bnpm\b/.test(prereqText), `prerequisites must include Node.js ${nodeMin} and npm`);
  assert.ok(prereqBlock.includes("Azure Functions Core Tools v4") && prereqText.includes("Azure Functions Core Tools v4") && /\bfunc\b/.test(prereqText), "prerequisites must include Azure Functions Core Tools v4 (func)");
  assert.ok(prereqBlock.includes("dotnet dev-certs https --trust") && prereqText.includes("dotnet dev-certs https --trust"), "prerequisites must include dotnet dev-certs https --trust");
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

test("end CSS/JS stay within size budgets, use cross-browser CSS, and pages.yml triggers PR checks on Run-it source files", async () => {
  const cssPath = path.join(siteDir, "css", "end.css");
  const jsPath = path.join(siteDir, "js", "end.js");
  assert.ok(await exists(cssPath), "site/css/end.css must exist");
  assert.ok(await exists(jsPath), "site/js/end.js must exist");

  const cssText = await readFile(cssPath, "utf8");
  const cssLines = cssText.trimEnd().split(/\r?\n/).length;
  assert.ok(cssLines <= 360, `end.css should stay concise (<= 360 lines), got ${cssLines}`);
  assert.equal(/object-view-box/i.test(cssText), false, "end.css must not use Chromium-only object-view-box");
  assert.equal(/https?:\/\//i.test(cssText), false, "end.css must not reference external URLs");
  assert.equal(/@font-face/i.test(cssText), false, "end.css must not load web fonts");
  assert.match(cssText, /@supports not \(color:light-dark\(black,white\)\)\{\.end-b\{/, "end.css must scope plain light-theme fallback variables to .end-b (not :root)");

  const jsStat = await stat(jsPath);
  assert.ok(jsStat.size <= 3072, `end.js must stay <= 3 KB, got ${jsStat.size} bytes`);

  const workflow = await readFile(pagesWorkflowPath, "utf8");
  verifyWorkflowTriggers(workflow);
  // Removing root README.md must fail even though samples/CrmErpDemo/README.md shares the suffix.
  assert.throws(
    () => verifyWorkflowTriggers(workflow.replace(/      - "README\.md"\r?\n/, "")),
    /README\.md/
  );
});

test("end sections, eight areas with bespoke visuals and details, agents, support, footer, and legacy anchors match approved structure", async t => {
  const indexHtml = await readFile(path.join(siteDir, "index.html"), "utf8");
  const imagesJson = JSON.parse(await readFile(path.join(siteDir, "images", "webapp", "images.json"), "utf8"));
  const expectedVersion = COMMAND_RELEASE_VERSION;
  // Screenshot capture provenance stays independent of the command release version.
  assert.match(imagesJson.tag, /^v\d+\.\d+\.\d+$/, `images.json tag must record a release version, got ${imagesJson.tag}`);

  // Every NimBus command version on the page must match COMMAND_RELEASE_VERSION so no place can drift.
  const taggedVersions = [...indexHtml.matchAll(/data-nimbus-version>([^<]+)</g)].map(m => m[1]);
  assert.ok(taggedVersions.length >= 2, `expected both command version references tagged, found ${taggedVersions.length}`);
  assert.ok(taggedVersions.every(v => v === expectedVersion), `all [data-nimbus-version] elements must equal ${expectedVersion}, got ${taggedVersions}`);

  const { page, externalRequests, failedAssets } = await openPage(t, { viewport: { width: 1440, height: 900 }, colorScheme: "dark" });
  assert.deepEqual(externalRequests, []);
  assert.deepEqual(failedAssets, []);

  const data = await page.evaluate(() => {
    const sections = [...document.querySelectorAll("main > section")].slice(5).map(s => ({
      id: s.id,
      kicker: s.querySelector(".band-kicker")?.textContent?.replace(/\s+/g, " ").trim() ?? "",
      h2: s.querySelector("h2")?.textContent?.replace(/\s+/g, " ").trim() ?? "",
      lead: s.querySelector(".band-lead")?.textContent?.replace(/\s+/g, " ").trim() ?? "",
      text: s.textContent.replace(/\s+/g, " ").trim(),
    }));

    const areas = [...document.querySelectorAll("#features .area-card")].map(card => {
      const svg = card.querySelector(".area-visual svg");
      const pic = card.querySelector(".area-visual picture.shot-picture");
      const details = card.querySelector("details");
      const summary = details?.querySelector("summary")?.textContent?.trim() ?? "";
      const items = [...card.querySelectorAll("details li")].map(li => {
        const links = [...li.querySelectorAll("a")].map(a => ({ href: a.getAttribute("href") ?? "", text: a.textContent.trim() }));
        const fullText = li.textContent.replace(/\s+/g, " ").trim();
        return { text: fullText, links };
      });
      return {
        key: card.getAttribute("data-area") ?? "",
        title: card.querySelector("h3")?.textContent?.trim() ?? "",
        sentence: card.querySelector(".area-desc")?.textContent?.replace(/\s+/g, " ").trim() ?? "",
        hasSvg: Boolean(svg),
        svgShapes: svg ? svg.querySelectorAll("rect, path, line, circle, polygon").length : 0,
        svgTitle: svg?.querySelector("title")?.textContent?.trim() ?? "",
        svgText: svg ? [...svg.querySelectorAll("text")].map(t => t.textContent.trim()).join(" | ") : "",
        hasPicture: Boolean(pic),
        imgSrc: pic?.querySelector("img")?.getAttribute("src") ?? "",
        imgLoading: pic?.querySelector("img")?.getAttribute("loading") ?? "",
        hasDetails: Boolean(details),
        detailsOpen: Boolean(details?.open),
        summary,
        items,
      };
    });

    const footerLinks = [...document.querySelectorAll("footer.site-footer .footer-links a")].map(a => ({
      label: a.textContent.trim(),
      href: a.getAttribute("href") ?? "",
    }));

    const allEndDocLinks = [...document.querySelectorAll('#features a[href^="docs/"], #run-locally a[href^="docs/"], #agents a[href^="docs/"], #behind a[href^="docs/"], footer.site-footer a[href^="docs/"]')]
      .map(a => a.getAttribute("href") ?? "");
    const anchorsPresent = [...document.querySelectorAll("[id]")].map(el => el.id);
    const supportLink = document.querySelector('#behind a[href="https://contextand.com/about-us/get-in-touch"]');
    const demoSimLink = document.querySelector('#run-locally .r-lnk a[href="demo/"]')?.textContent?.trim() ?? "";
    const versionEls = [...document.querySelectorAll("[data-nimbus-version]")].map(el => el.textContent.trim());
    const bodyText = document.body.textContent || "";

    return {
      sections,
      areas,
      footerLinks,
      allEndDocLinks,
      anchorsPresent,
      hasSupportLink: Boolean(supportLink),
      demoSimLink,
      versionEls,
      bodyText,
    };
  });

  // Exact section order & H2s.
  assert.deepEqual(data.sections.map(s => ({ id: s.id, h2: s.h2 })), EXPECTED_END_SECTIONS);
  assert.equal(data.sections[0].kicker, "Feature overview");
  assert.equal(data.sections[0].lead, "Use NimBus for ordered system sync, safe recovery, and audited operations. Open an area to explore its features.");
  assert.deepEqual(data.versionEls, [expectedVersion, expectedVersion], "expected both [data-nimbus-version] elements to match COMMAND_RELEASE_VERSION");
  const bareNimBusVersions = [
    ...[...data.bodyText.matchAll(/Akaule\.NimBus\.CommandLine@([0-9]+\.[0-9]+\.[0-9]+)/g)].map(m => m[1]),
    ...[...data.bodyText.matchAll(/--branch\s+v([0-9]+\.[0-9]+\.[0-9]+)/g)].map(m => m[1]),
  ];
  assert.ok(bareNimBusVersions.length >= 2 && bareNimBusVersions.every(v => v === expectedVersion), `all command versions must match ${expectedVersion}, got ${bareNimBusVersions}`);
  const visibleNimBusVersions = [...data.bodyText.matchAll(/\bv?(?:5\.\d+\.\d+|6\.\d+\.\d+)\b/g)].map(m => m[0].replace(/^v/, ""));
  assert.ok(
    visibleNimBusVersions.length >= 2 && visibleNimBusVersions.every(v => v === expectedVersion),
    `every visible NimBus version on page must equal ${expectedVersion}, got ${visibleNimBusVersions}`
  );

  // Banned jargon must not appear in any end section.
  const endText = data.sections.map(s => s.text).join("\n");
  for (const rx of BANNED_END_WORDS) {
    assert.equal(rx.test(endText), false, `banned jargon matched ${rx} in end sections`);
  }

  // Eight areas, visuals, exact counts, matching summaries, valid doc links & fragments.
  assert.equal(data.areas.length, 8);
  assert.deepEqual(
    data.areas.map(a => ({ key: a.key, title: a.title, visual: a.hasSvg ? "svg" : a.hasPicture ? "picture" : "none", count: a.items.length })),
    EXPECTED_AREAS
  );

  const docsDir = path.join(repoRoot, "docs");
  const headingCache = new Map();
  let totalFeatures = 0;
  for (let i = 0; i < data.areas.length; i++) {
    const area = data.areas[i];
    const expected = EXPECTED_AREAS[i];
    assert.ok(area.sentence.length >= 25 && area.sentence.endsWith("."), `${area.title}: expected one complete sentence`);
    assert.equal(area.hasDetails, true, `${area.title}: must use <details>`);
    assert.equal(area.detailsOpen, false, `${area.title}: <details> must start closed`);
    assert.equal(area.summary, `Show ${expected.count} features`, `${area.title}: summary must match feature count`);
    assert.equal(area.items.length, expected.count, `${area.title}: expected ${expected.count} features, got ${area.items.length}`);
    assert.ok(area.svgShapes >= 5, `${area.title}: SVG should be a real drawing (>= 5 shapes), got ${area.svgShapes}`);
    assert.ok(area.svgTitle.length >= 6, `${area.title}: SVG must include accessible <title>`);
    for (const item of area.items) {
      totalFeatures++;
      assert.ok(item.links.length >= 1, `${area.title}: feature must link to its doc: ${item.text}`);
      let descOnly = item.text;
      for (const l of item.links) {
        descOnly = descOnly.replace(l.text, "");
        await verifyDocLink(l.href, docsDir, headingCache);
      }
      const words = descOnly.replace(/·/g, " ").trim().split(/\s+/).filter(Boolean).length;
      assert.ok(words <= 22, `${area.title} feature too long (${words} words): ${descOnly}`);
    }
  }
  for (const href of data.allEndDocLinks) {
    await verifyDocLink(href, docsDir, headingCache);
  }
  await assert.rejects(() => verifyDocLink("docs/routing-keys#typo", docsDir, headingCache), /fragment '#typo'/);
  await assert.rejects(() => verifyDocLink("docs/mcp-server#typo", docsDir, headingCache), /fragment '#typo'/);
  assert.equal(totalFeatures, 66, `expected 66 mapped features across 8 areas, got ${totalFeatures}`);
  assert.equal(/beside or instead of Entra/i.test(data.sections[0].text), false, "page must not promise simultaneous Identity and Entra sign-in");
  assert.match(data.sections[0].text, /with TTL on: messages 90 days, resolved rows 30/i, "Storage bullet must note Cosmos DB expiry requires container TTL");
  assert.match(data.sections[0].text, /payload or error-text search needs PII Reader/i, "Reader bullet must state PII Reader requirement for payload/error-text search");
  assert.match(data.sections[0].text, /late-handoff failures cannot be repaired/i, "Reconcile bullet must state late-handoff limitation");
  assert.match(data.sections[0].text, /--environment-setting prod.*endpoint purges to site Owners/i, "Hosting bullet must state --environment-setting prod effect");
  assert.match(data.sections[0].text, /Readers' agents see endpoint configuration; signed-in Owners' agents read access lists and manage webhook alert rules\. Topology drift needs a site Owner\./, "Agents bullet must state exact MCP configuration/alert-rule/drift permissions");
  const recArea = data.areas.find(a => a.key === "recovery");
  assert.match(recArea.svgText, /Retry works.*or skip/, `Recovery step 2 should say 'Retry works or skip', got: ${recArea.svgText}`);
  assert.match(recArea.svgText, /02 → 03.*follow in order/, `Recovery step 3 should say '02 → 03 follow in order', got: ${recArea.svgText}`);
  assert.equal(/All done/i.test(recArea.svgText), false, "Recovery step 3 must not claim a skipped message is 'All done'");
  const visArea = data.areas.find(a => a.key === "visibility");
  for (const state of ["Received", "Failed", "Resubmitted", "Completed"]) {
    assert.ok(visArea.svgText.includes(state), `Seeing what happens SVG must include '${state}', got: ${visArea.svgText}`);
  }
  assert.equal(/\d/.test(visArea.svgText), false, `Seeing what happens SVG must not show times or numbers, got: ${visArea.svgText}`);
  const secArea = data.areas.find(a => a.key === "security");
  assert.equal(/\bOwner\b/i.test(secArea.svgTitle), false, `Security SVG title must not mention Owner when no Owner row exists: ${secArea.svgTitle}`);
  assert.match(secArea.svgText, /Raw with Reader/, `Security SVG must clarify PII Reader requires a reading role: ${secArea.svgText}`);
  const extArea = data.areas.find(a => a.key === "extensions");
  assert.match(extArea.svgText, /Optional extensions/, `Extensions SVG should say 'Optional extensions', got: ${extArea.svgText}`);
  assert.equal(/AddNimBus\(\)/.test(extArea.svgText), false, "Extensions SVG must not label all extensions as AddNimBus()");
  assert.match(data.sections[0].text, /preview/i, "private networking preview marker must remain");
  assert.match(data.sections[0].text, /unverified/i, "private networking unverified-live note must remain");

  // Agents section: no tool names, exact approved body + Ops Agent private notice, no promise/date, link to incident-story.html.
  const agentsText = data.sections[2].text;
  assert.equal(/\bnimbus_[a-z_]+/i.test(agentsText), false, "Agents section must not list MCP tool names on the front page");
  assert.match(agentsText, /The operator MCP server is open source and part of NimBus\./);
  assert.match(agentsText, /It is off by default; the local CRM and ERP sample enables it\./);
  assert.match(agentsText, /Your agent can investigate a failure and flag fields for a person to correct\./);
  assert.match(agentsText, /WebApp roles and auditing apply, with extra limits on actions and payload access\./);
  assert.match(agentsText, /NimBus Ops Agent is private and is not included with NimBus\./);
  assert.equal(/coming soon|roadmap|quarter|202\d/i.test(agentsText), false, "Agents section must make no promise or date");
  assert.equal(await page.locator('#agents a[href="incident-story.html"]').innerText(), "One failure, five steps →");

  // Who stands behind it: exact Context& support line and link.
  const behindText = data.sections[3].text;
  assert.match(behindText, /Need help\?\s+Context& offers help with NimBus\./);
  assert.equal(data.hasSupportLink, true, "missing Context& get-in-touch link");

  // Footer: all 9 links, and simulation link in Run-it row.
  assert.deepEqual(data.footerLinks, EXPECTED_FOOTER_LINKS);
  assert.match(data.demoSimLink, /Watch the message flow simulation/);

  // Legacy anchors: every anchor from site/index.html has a target here.
  for (const id of LEGACY_ANCHORS) {
    assert.ok(data.anchorsPresent.includes(id), `legacy anchor #${id} missing from site/index.html`);
  }
});

test("Run it commands match README/docs (with drift mutations rejected), copy works by keyboard + screen reader, works without JS, and endpoints picture follows theme", async t => {
  const [readme, sampleReadme, gettingStarted, appHostCsproj, globalJson, clientAppLockJson] = await Promise.all([
    readFile(path.join(repoRoot, "README.md"), "utf8"),
    readFile(path.join(repoRoot, "samples", "CrmErpDemo", "README.md"), "utf8"),
    readFile(path.join(repoRoot, "site", "getting-started.html"), "utf8"),
    readFile(path.join(repoRoot, "samples", "CrmErpDemo", "CrmErpDemo.AppHost", "CrmErpDemo.AppHost.csproj"), "utf8"),
    readFile(path.join(repoRoot, "global.json"), "utf8"),
    readFile(path.join(repoRoot, "src", "NimBus.WebApp", "ClientApp", "package-lock.json"), "utf8"),
  ]);
  const version = COMMAND_RELEASE_VERSION;

  await Promise.all([
    (async () => {
      const { page } = await openPage(t, {
        viewport: { width: 1440, height: 900 },
        colorScheme: "dark",
        initScript: () => {
          window.__copied = [];
          Object.defineProperty(navigator, "clipboard", {
            configurable: true,
            value: {
              writeText: async text => {
                window.__copied.push(text);
              },
            },
          });
        },
      });

      const runInfo = await page.evaluate(() => ({
        commands: [...document.querySelectorAll("#run-locally .cmd-code code")].map(c => c.textContent.trim()),
        prereqText: document.querySelector('#run-locally ul[aria-label="Prerequisites"]')?.innerText ?? "",
        copyLabels: [...document.querySelectorAll("#run-locally .copy-btn")].map(b => b.getAttribute("aria-label") ?? ""),
        shotLabel: document.querySelector('#run-locally .shot-trigger')?.getAttribute("aria-label") ?? "",
        liveRole: document.querySelector("#copyStatus")?.getAttribute("role"),
        livePolite: document.querySelector("#copyStatus")?.getAttribute("aria-live"),
      }));

      assert.equal(new Set(runInfo.copyLabels.filter(Boolean)).size, 3, `Copy buttons must have 3 distinct aria-labels, got ${JSON.stringify(runInfo.copyLabels)}`);
      assert.equal(/dark desktop fallback without JavaScript/i.test(runInfo.shotLabel), false, "Endpoints screenshot label must not announce a permanent dark desktop fallback");

      verifyRunCommandsAgainstDocs({
        commands: runInfo.commands,
        version,
        prereqText: runInfo.prereqText,
        readme,
        sampleReadme,
        gettingStarted,
        appHostCsproj,
        globalJson,
        clientAppLockJson,
      });

      // Drift mutations must fail the verifier.
      assert.throws(
        () =>
          verifyRunCommandsAgainstDocs({
            commands: runInfo.commands,
            version,
            prereqText: runInfo.prereqText,
            readme: readme.replace("doctor --local", "doctor --changed"),
            sampleReadme,
            gettingStarted,
            appHostCsproj,
            globalJson,
            clientAppLockJson,
          }),
        /doctor --local/
      );
      // Changing ONLY the default aspire run line (leaving --StorageProvider and NIMBUS_LOADTEST intact) must fail.
      assert.throws(
        () =>
          verifyRunCommandsAgainstDocs({
            commands: runInfo.commands,
            version,
            prereqText: runInfo.prereqText,
            readme,
            sampleReadme: sampleReadme.replace(
              /^aspire run --apphost samples\/CrmErpDemo\/CrmErpDemo\.AppHost\/CrmErpDemo\.AppHost\.csproj$/m,
              "aspire run --apphost samples/CrmErpDemo/Changed.AppHost.csproj"
            ),
            gettingStarted,
            appHostCsproj,
            globalJson,
            clientAppLockJson,
          }),
        /default aspire run/
      );
      assert.throws(
        () =>
          verifyRunCommandsAgainstDocs({
            commands: runInfo.commands,
            version,
            prereqText: runInfo.prereqText,
            readme,
            sampleReadme,
            gettingStarted,
            appHostCsproj: appHostCsproj.replace('Include="Aspire.Hosting.AppHost" Version="17.0.0"', 'Include="Aspire.Hosting.AppHost" Version="18.0.0"'),
            globalJson,
            clientAppLockJson,
          }),
        /Aspire CLI/
      );
      assert.throws(
        () =>
          verifyRunCommandsAgainstDocs({
            commands: runInfo.commands,
            version,
            prereqText: runInfo.prereqText.replace("Node.js 22.22.2", "Node.js 16"),
            readme,
            sampleReadme,
            gettingStarted,
            appHostCsproj,
            globalJson,
            clientAppLockJson,
          }),
        /Node\.js/
      );
      assert.throws(
        () =>
          verifyRunCommandsAgainstDocs({
            commands: runInfo.commands,
            version,
            prereqText: runInfo.prereqText.replace("dotnet dev-certs https --trust", ""),
            readme,
            sampleReadme,
            gettingStarted,
            appHostCsproj,
            globalJson,
            clientAppLockJson,
          }),
        /dev-certs/
      );
      assert.throws(
        () =>
          verifyRunCommandsAgainstDocs({
            commands: runInfo.commands,
            version,
            prereqText: runInfo.prereqText.replace("Podman", ""),
            readme,
            sampleReadme,
            gettingStarted,
            appHostCsproj,
            globalJson,
            clientAppLockJson,
          }),
        /Podman/
      );
      assert.throws(
        () =>
          verifyRunCommandsAgainstDocs({
            commands: runInfo.commands,
            version,
            prereqText: runInfo.prereqText.replace("with npm", ""),
            readme,
            sampleReadme,
            gettingStarted,
            appHostCsproj,
            globalJson,
            clientAppLockJson,
          }),
        /npm/
      );
      // Removing Docker from ## Prerequisites specifically (while Docker stays mentioned later in README) must fail.
      assert.throws(
        () =>
          verifyRunCommandsAgainstDocs({
            commands: runInfo.commands,
            version,
            prereqText: runInfo.prereqText,
            readme,
            sampleReadme: sampleReadme.replace("- Docker (for the Aspire-managed SQL Server container and Azurite)", "- Container runtime"),
            gettingStarted,
            appHostCsproj,
            globalJson,
            clientAppLockJson,
          }),
        /Docker/
      );

      // Copy button works via keyboard on wrapped commands and copies the exact unwrapped command text.
      assert.equal(runInfo.liveRole, "status");
      assert.equal(runInfo.livePolite, "polite");
      const copyBtns = page.locator("#run-locally .copy-btn");
      for (let i = 0; i < 3; i++) {
        await copyBtns.nth(i).focus();
        await page.keyboard.press("Enter");
      }
      assert.deepEqual(await page.evaluate(() => window.__copied), runInfo.commands, "Copy must return exact unwrapped command text");
      assert.equal(await copyBtns.nth(2).innerText(), "Copied");
      assert.match(await page.locator("#copyStatus").textContent(), /Copied/i);

      // Commands wrap cleanly with zero horizontal clipping at both 1440px and 390px, and Copy sits clear of text on phone.
      for (const w of [1440, 390]) {
        await page.setViewportSize({ width: w, height: 844 });
        await nextFrame(page);
        const cmdLayout = await page.evaluate(() =>
          [...document.querySelectorAll("#run-locally .cmd-row")].map(row => {
            const pre = row.querySelector(".cmd-code");
            const btn = row.querySelector(".copy-btn");
            const pr = pre.getBoundingClientRect();
            const br = btn.getBoundingClientRect();
            const overlap = !(br.right <= pr.left + 1 || br.left >= pr.right - 1 || br.bottom <= pr.top + 1 || br.top >= pr.bottom - 1);
            return { sw: pre.scrollWidth, cw: pre.clientWidth, overlap };
          })
        );
        for (const c of cmdLayout) {
          assert.ok(c.sw <= c.cw + 1, `command must wrap without horizontal scrolling at ${w}px (${c.sw} > ${c.cw})`);
          assert.equal(c.overlap, false, `Copy button must not overlap command text at ${w}px`);
        }
      }
      await page.setViewportSize({ width: 1440, height: 900 });
      await nextFrame(page);

      // Endpoints picture follows theme and opens in the shared lightbox.
      await page.locator("#run-locally").scrollIntoViewIfNeeded();
      await page.waitForFunction(() => {
        const img = document.querySelector('#run-locally .shot-card[data-shot="endpoints"] img');
        return Boolean(img && img.complete && img.naturalWidth > 0);
      });
      assert.match(
        await page.locator('#run-locally .shot-card[data-shot="endpoints"] img').evaluate(img => img.currentSrc),
        /endpoints-desktop-dark\.webp$/
      );
      await page.locator("#themeToggle").click();
      await page.waitForFunction(() => {
        const img = document.querySelector('#run-locally .shot-card[data-shot="endpoints"] img');
        return Boolean(img && /endpoints-desktop-light\.webp$/.test(img.currentSrc) && img.complete && img.naturalWidth > 0);
      });
      await page.locator('#run-locally .shot-trigger').click();
      assert.equal(await page.locator("dialog.shot-dialog").evaluate(el => el.open), true);
      await page.keyboard.press("Escape");
      assert.equal(await page.locator("dialog.shot-dialog").evaluate(el => el.open), false);
    })(),

    (async () => {
      // Without JavaScript: commands remain selectable, copy buttons stay hidden, and <details> still open on click.
      const { page } = await openPage(t, { viewport: { width: 1280, height: 900 }, javaScriptEnabled: false, colorScheme: "light" });
      const noJs = await page.evaluate(() => ({
        copyVisible: [...document.querySelectorAll("#run-locally .copy-btn")].some(b => getComputedStyle(b).display !== "none"),
        selectable: [...document.querySelectorAll("#run-locally .cmd-code code")].every(c => getComputedStyle(c).userSelect !== "none"),
        cmdCount: document.querySelectorAll("#run-locally .cmd-code code").length,
      }));
      assert.equal(noJs.copyVisible, false, "copy buttons must stay hidden when JavaScript is off");
      assert.equal(noJs.selectable, true, "commands must remain text-selectable without JavaScript");
      assert.equal(noJs.cmdCount, 3);

      const firstDetails = page.locator("#features details").first();
      await firstDetails.locator("summary").click();
      assert.equal(await firstDetails.evaluate(el => el.open), true, "<details> must open without JavaScript");

      // Without JavaScript at 320px: #agents stays readable with private Ops Agent notice, incident story link, and exact visible MCP link.
      await page.setViewportSize({ width: 320, height: 900 });
      const agentsSec = page.locator("#agents");
      assert.match(await agentsSec.innerText(), /NimBus Ops Agent is private and is not included with NimBus\./);
      assert.ok(await agentsSec.locator('a[href="docs/mcp-server#connect-a-client"]').isVisible(), "exact MCP connect link must be visible without JS at 320px");
      assert.ok(await agentsSec.locator('a[href="incident-story.html"]').isVisible(), "incident-story.html link must be visible without JS at 320px");
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), "no-JS 320px must not overflow");
    })(),
  ]);
});

test("opening details pushes nothing sideways, closed phone cards stay <= 260px, 320-1440px + wide font, WCAG AA incl. SVGs, and CLS < 0.02", async t => {
  const widths = [320, 360, 390, 640, 768, 1024, 1280, 1440];

  const checkWidths = async (label, wideFont) => {
    const { page } = await openPage(t, {
      viewport: { width: 1440, height: 900 },
      colorScheme: wideFont ? "light" : "dark",
    });
    if (wideFont) {
      await page.addStyleTag({
        content: `
          body, button, summary { font-family: "DejaVu Sans", "Liberation Sans", Georgia, serif !important; letter-spacing: 0.025em !important; }
          code, pre, .mono { font-family: "DejaVu Sans Mono", "Liberation Mono", "Courier New", monospace !important; }
        `,
      });
    }

    // Check card containment at 900, 1024, 1100, and 1440 px, both closed and open:
    // - 900 & 1024 px use stacked layout; 1100 & 1440 px use single-row full-width layout.
    // - No card text ever overflows its own .area-card bounding box or crosses the open list divider.
    for (const vw of [900, 1024, 1100, 1440]) {
      await page.setViewportSize({ width: vw, height: 900 });
      await nextFrame(page);
      for (const open of [false, true]) {
        await page.evaluate(isOpen => document.querySelectorAll("#features details").forEach(d => (d.open = isOpen)), open);
        await nextFrame(page);
        const containment = await page.evaluate(isOpen => {
          const violations = [];
          const layouts = [];
          for (const card of document.querySelectorAll("#features .area-card")) {
            const key = card.getAttribute("data-area");
            const cr = card.getBoundingClientRect();
            const vis = card.querySelector(".area-visual").getBoundingClientRect();
            const h3 = card.querySelector("h3").getBoundingClientRect();
            const desc = card.querySelector(".area-desc").getBoundingClientRect();
            const sum = card.querySelector("summary").getBoundingClientRect();
            layouts.push({
              key,
              stacked: h3.top >= vis.bottom - 1,
              singleRow: h3.left >= vis.right - 1 && desc.right <= sum.left + 1 && sum.left >= vis.right - 1,
            });
            for (const el of card.querySelectorAll(isOpen ? "h3, .area-desc, summary, li" : "h3, .area-desc, summary")) {
              const r = el.getBoundingClientRect();
              if (r.width === 0 || r.height === 0) continue;
              if (r.top < cr.top - 1 || r.bottom > cr.bottom + 1 || r.left < cr.left - 1 || r.right > cr.right + 1) {
                violations.push({ key, tag: el.tagName.toLowerCase(), text: el.textContent.trim().slice(0, 24) });
              }
            }
            if (isOpen) {
              const ul = card.querySelector("ul").getBoundingClientRect();
              if (ul.top < vis.bottom - 1 || ul.top < desc.bottom - 1) {
                violations.push({ key, tag: "ul", reason: `ul.top=${Math.round(ul.top)} overlaps vis=${Math.round(vis.bottom)} or desc=${Math.round(desc.bottom)}` });
              }
            }
          }
          return { violations, layouts };
        }, open);
        assert.deepEqual(containment.violations, [], `${label} @${vw}px open=${open} card containment violations: ${JSON.stringify(containment.violations)}`);
        for (const l of containment.layouts) {
          if (vw < 1100) assert.equal(l.stacked, true, `${label} @${vw}px ${l.key} should use stacked layout below 1100px`);
          else assert.equal(l.singleRow, true, `${label} @${vw}px ${l.key} should use single-row layout at >= 1100px`);
        }
      }
      await page.evaluate(() => document.querySelectorAll("#features details").forEach(d => (d.open = false)));
    }
    await page.setViewportSize({ width: 1440, height: 900 });
    await nextFrame(page);

    // On desktop (>= 1100px), the 8 area cards fill the full container width, placing drawing left (~410px),
    // heading + sentence in the middle, and summary on the right in one row with equal top/bottom padding.
    const beforeOpen = await page.evaluate(() => {
      const containerW = document.querySelector("#features .container").getBoundingClientRect().width;
      const gridW = document.querySelector("#features .area-grid").getBoundingClientRect().width;
      const cards = [...document.querySelectorAll("#features .area-card")].map(c => {
        const r = c.getBoundingClientRect();
        const vis = c.querySelector(".area-visual").getBoundingClientRect();
        const h3 = c.querySelector("h3").getBoundingClientRect();
        const desc = c.querySelector(".area-desc").getBoundingClientRect();
        const sum = c.querySelector("summary").getBoundingClientRect();
        return {
          key: c.getAttribute("data-area"),
          left: Math.round(r.left),
          width: Math.round(r.width),
          visW: Math.round(vis.width),
          padDiff: Math.abs((r.bottom - vis.bottom) - (vis.top - r.top)),
          h3Middle: h3.left >= vis.right - 1 && desc.right <= sum.left + 1,
          sumRight: sum.left >= vis.right - 1 && Math.abs(r.right - sum.right) <= 24,
        };
      });
      return { containerW: Math.round(containerW), gridW: Math.round(gridW), cards };
    });
    assert.ok(Math.abs(beforeOpen.gridW - beforeOpen.containerW) <= 2, `${label}: desktop area cards must span full container width (${beforeOpen.gridW} vs ${beforeOpen.containerW})`);
    for (const c of beforeOpen.cards) {
      assert.ok(c.visW >= 355 && c.visW <= 420, `${label}: ${c.key} drawing should be ~410px on desktop, got ${c.visW}px`);
      assert.ok(c.padDiff <= 3, `${label}: ${c.key} closed card should have equal top/bottom padding (diff=${c.padDiff}px)`);
      assert.equal(c.h3Middle, true, `${label}: ${c.key} heading/desc should sit in middle column on desktop`);
      assert.equal(c.sumRight, true, `${label}: ${c.key} summary should sit in right column on desktop`);
    }
    await page.locator("#features .area-card details summary").first().focus();
    await page.keyboard.press("Enter");
    await nextFrame(page);
    const desktopOpen = await page.evaluate(() => {
      const cards = [...document.querySelectorAll("#features .area-card")];
      const card = cards[0];
      const vis = card.querySelector(".area-visual").getBoundingClientRect();
      const desc = card.querySelector(".area-desc").getBoundingClientRect();
      const ul = card.querySelector("ul").getBoundingClientRect();
      const items = [...card.querySelectorAll("ul li")].map(li => Math.round(li.getBoundingClientRect().left));
      return {
        afterLefts: cards.map(c => Math.round(c.getBoundingClientRect().left)),
        afterWidths: cards.map(c => Math.round(c.getBoundingClientRect().width)),
        ulBelowVis: ul.top >= vis.bottom - 1 && ul.top >= desc.bottom - 1,
        ulSpansFull: ul.width >= card.getBoundingClientRect().width - 40,
        cols: new Set(items).size,
        scrollW: document.documentElement.scrollWidth,
        innerW: window.innerWidth,
      };
    });
    assert.deepEqual(desktopOpen.afterLefts, beforeOpen.cards.map(c => c.left), `${label}: opening area must not push any card sideways`);
    assert.deepEqual(desktopOpen.afterWidths, beforeOpen.cards.map(c => c.width), `${label}: opening area must keep card widths stable`);
    assert.equal(desktopOpen.ulBelowVis, true, `${label}: open list must sit below drawing and description with zero overlap`);
    assert.equal(desktopOpen.ulSpansFull, true, `${label}: open list must span full card width`);
    assert.equal(desktopOpen.cols, 2, `${label}: open desktop area list should render in 2 columns`);
    assert.ok(desktopOpen.scrollW <= desktopOpen.innerW, `${label}: opening desktop area must not overflow`);
    await page.keyboard.press("Enter"); // close again

    // Check rendered SVG text size via getScreenCTM():
    // - Desktop (1440, 1100, 900): 13-15.5px in area cards, <= 17.5px in Agents.
    // - Narrow phones (360, 375, 390): >= 11px everywhere.
    // - Below 360px (320): drawings hidden by CSS while headings, sentences and lists stay visible.
    if (!wideFont) {
      for (const [w, minPx, areaMaxPx, agentMaxPx] of [
        [1440, 13, 16, 17.5],
        [1100, 13, 16, 17.5],
        [900, 13, 16, 17.5],
        [390, 11, 16, 16],
        [375, 11, 16, 16],
        [360, 11, 16, 16],
      ]) {
        await page.setViewportSize({ width: w, height: 844 });
        await nextFrame(page);
        const badSvg = await page.evaluate(({ min, areaMax, agentMax }) => {
          const bad = [];
          for (const svg of document.querySelectorAll("#features svg, #agents svg")) {
            const r = svg.getBoundingClientRect();
            if (r.width === 0 || r.height === 0) {
              bad.push({ sec: svg.closest("section").id, reason: "hidden above 359px" });
              continue;
            }
            const max = svg.closest("#agents") ? agentMax : areaMax;
            for (const t of svg.querySelectorAll("text")) {
              const ctm = t.getScreenCTM();
              const scale = ctm ? Math.hypot(ctm.a, ctm.b) : 0;
              const px = parseFloat(getComputedStyle(t).fontSize) * scale;
              if (px < min || px > max) {
                bad.push({ sec: svg.closest("section").id, text: t.textContent.trim(), px: Number(px.toFixed(2)), range: `${min}-${max}` });
              }
            }
          }
          return bad;
        }, { min: minPx, areaMax: areaMaxPx, agentMax: agentMaxPx });
        assert.deepEqual(badSvg, [], `${label} @${w}px SVG text outside scale range (getScreenCTM): ${JSON.stringify(badSvg)}`);
      }
      // Below 360px (320px): drawings are hidden, and all text/controls stay visible.
      await page.setViewportSize({ width: 320, height: 844 });
      await nextFrame(page);
      const narrow = await page.evaluate(() => ({
        drawingsVisible: [...document.querySelectorAll("#features .area-visual, #agents .agents-visual")].filter(el => getComputedStyle(el).display !== "none").length,
        headingsVisible: [...document.querySelectorAll("#features .area-card h3, #features .area-desc, #features summary, #agents h2, #agents .ag-p")].every(el => {
          const r = el.getBoundingClientRect();
          return r.width > 0 && r.height > 0;
        }),
      }));
      assert.equal(narrow.drawingsVisible, 0, "drawings must be hidden below 360px");
      assert.equal(narrow.headingsVisible, true, "headings, descriptions, and summaries must stay visible below 360px");

      // Regression check: end.css must NOT alter middle section .band padding (48px) or .band-lead margin (24px) on phone.
      await page.setViewportSize({ width: 390, height: 844 });
      await nextFrame(page);
      const middleSpacing = await page.evaluate(() =>
        ["#webapp", "#service-bus", "#how-it-works", "#code"].map(sel => {
          const s = document.querySelector(sel);
          const cs = getComputedStyle(s);
          const lead = s.querySelector(".band-lead");
          return {
            sel,
            pt: Math.round(parseFloat(cs.paddingTop)),
            pb: Math.round(parseFloat(cs.paddingBottom)),
            leadMb: lead ? Math.round(parseFloat(getComputedStyle(lead).marginBottom)) : null,
          };
        })
      );
      for (const m of middleSpacing) {
        assert.equal(m.pt, 48, `${m.sel} phone paddingTop must remain 48px, got ${m.pt}px`);
        assert.equal(m.pb, 48, `${m.sel} phone paddingBottom must remain 48px, got ${m.pb}px`);
        if (m.leadMb !== null) assert.equal(m.leadMb, 24, `${m.sel} .band-lead phone marginBottom must remain 24px, got ${m.leadMb}px`);
      }

      // Check code tokens (--trust, nimbus-ops, provisioner) never break inside at 320px and 390px.
      for (const w of [320, 390]) {
        await page.setViewportSize({ width: w, height: 844 });
        await nextFrame(page);
        const wrappedTokens = await page.evaluate(() =>
          [...document.querySelectorAll("#run-locally .nw, #run-locally figcaption code")]
            .map(el => ({ text: el.textContent.trim(), rects: el.getClientRects().length }))
            .filter(x => x.rects > 1)
        );
        assert.deepEqual(wrappedTokens, [], `${label} @${w}px code token split across lines: ${JSON.stringify(wrappedTokens)}`);
      }
      await page.setViewportSize({ width: 1440, height: 900 });
    }

    for (const openAll of [false, true]) {
      if (openAll) {
        await page.evaluate(() => document.querySelectorAll("#features details").forEach(d => (d.open = true)));
      }
      for (const width of widths) {
        await page.setViewportSize({ width, height: 844 });
        await nextFrame(page);
        const res = await page.evaluate(() => {
          const vw = window.innerWidth;
          const outside = [];
          const tooSmall = [];
          for (const sec of document.querySelectorAll("#features, #run-locally, #agents, #behind, footer.site-footer")) {
            for (const el of sec.querySelectorAll("*")) {
              if (el.closest("pre, .scroll-x") && !el.matches("pre, .scroll-x")) continue;
              if (el.closest("svg")) continue;
              const s = getComputedStyle(el);
              if (s.display === "none" || s.visibility === "hidden" || el.classList.contains("sr-only")) continue;
              const r = el.getBoundingClientRect();
              if (r.width === 0 || r.height === 0) continue;
              if (r.right > vw + 0.5 || r.left < -0.5) {
                outside.push({ tag: el.tagName.toLowerCase(), cls: String(el.className || ""), right: Math.round(r.right), vw });
              }
              const hasDirectText = [...el.childNodes].some(n => n.nodeType === 3 && n.textContent.trim().length > 0);
              if (hasDirectText) {
                const fs = parseFloat(s.fontSize);
                if (fs < 12) {
                  tooSmall.push({ tag: el.tagName.toLowerCase(), cls: String(el.className || ""), fs: Number(fs.toFixed(2)) });
                }
              }
            }
          }
          const cardHeights = [...document.querySelectorAll("#features .area-card")].map(c => Math.round(c.getBoundingClientRect().height));
          return { scrollWidth: document.documentElement.scrollWidth, innerWidth: vw, outside, tooSmall, cardHeights };
        });

        assert.ok(res.scrollWidth <= res.innerWidth, `${label} open=${openAll} @${width}px overflowed (${res.scrollWidth} > ${res.innerWidth})`);
        assert.deepEqual(res.outside, [], `${label} open=${openAll} @${width}px elements outside viewport: ${JSON.stringify(res.outside)}`);
        assert.deepEqual(res.tooSmall, [], `${label} open=${openAll} @${width}px text < 12px: ${JSON.stringify(res.tooSmall)}`);
        if (!openAll && width === 390 && !wideFont) {
          const maxH = Math.max(...res.cardHeights);
          assert.ok(maxH <= 265, `closed phone area card height must stay <= ~260px, got ${maxH}px (${res.cardHeights.join(", ")})`);
        }
      }
    }
  };

  const checkContrastAndSvgs = async colorScheme => {
    const { page } = await openPage(t, { viewport: { width: 1280, height: 900 }, colorScheme });
    // Open all details so expanded feature lists & links are checked for contrast too.
    await page.evaluate(() => document.querySelectorAll("#features details").forEach(d => (d.open = true)));
    await nextFrame(page);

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
      for (const sec of document.querySelectorAll("#features, #run-locally, #agents, #behind, footer.site-footer")) {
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
            failures.push({ sec: sec.id || "footer", tag: el.tagName.toLowerCase(), text: el.textContent.trim().slice(0, 32), cr: Number(cr.toFixed(2)), threshold });
          }
        }
      }

      // Check SVG <text> fill contrast inside all area and agents drawings.
      for (const svg of document.querySelectorAll("#features .area-visual svg, #agents .agents-visual svg")) {
        const rects = [...svg.querySelectorAll("rect")]
          .map(r => ({ box: r.getBoundingClientRect(), fill: parse(getComputedStyle(r).fill) }))
          .filter(r => r.fill && r.fill.a > 0);
        const fallbackBg = effBg(svg);
        for (const tEl of svg.querySelectorAll("text")) {
          const tb = tEl.getBoundingClientRect();
          if (tb.width === 0 || tb.height === 0) continue;
          const cx = tb.left + tb.width / 2;
          const cy = tb.top + tb.height / 2;
          const enclosing = rects
            .filter(r => cx >= r.box.left && cx <= r.box.right && cy >= r.box.top && cy <= r.box.bottom)
            .sort((a, b) => a.box.width * a.box.height - b.box.width * b.box.height)[0];
          const bg = enclosing ? enclosing.fill : fallbackBg;
          const fg = parse(getComputedStyle(tEl).fill);
          const cr = fg && bg ? ratio(fg, bg) : 0;
          if (cr < 4.5) {
            failures.push({ sec: "area-svg", text: tEl.textContent.trim(), cr: Number(cr.toFixed(2)), threshold: 4.5 });
          }
        }
      }
      return failures;
    });

    assert.deepEqual(bad, [], `WCAG AA contrast failures in ${colorScheme} theme: ${JSON.stringify(bad)}`);
  };

  const checkPhoneClsAndBudget = async () => {
    const { page, getTransferBytes, getTransferCrlfBytes } = await openPage(t, {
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
    const firstViewBytes = getTransferBytes();
    const firstViewCrlfBytes = getTransferCrlfBytes();
    assert.ok(firstViewBytes < 500 * 1024, `phone first-view transfer must stay < 500 KiB, got ${(firstViewBytes / 1024).toFixed(2)} KiB`);
    assert.ok(firstViewCrlfBytes < 500 * 1024, `phone first-view transfer with CRLF must stay < 500 KiB, got ${(firstViewCrlfBytes / 1024).toFixed(2)} KiB`);

    for (const id of ["#features", "#run-locally", "#agents", "#behind"]) {
      await page.locator(id).scrollIntoViewIfNeeded();
      await nextFrame(page);
    }
    await page.waitForFunction(() =>
      [...document.querySelectorAll("#features img, #run-locally img")].every(img => img.complete && img.naturalWidth > 0)
    );
    await nextFrame(page);
    const cls = await page.evaluate(() => window.__cls);
    assert.ok(cls < 0.02, `CLS on phone must stay < 0.02, got ${cls.toFixed(4)}`);
  };

  await Promise.all([
    checkWidths("default", false),
    checkWidths("wide-font", true),
    checkContrastAndSvgs("dark"),
    checkContrastAndSvgs("light"),
    checkPhoneClsAndBudget(),
  ]);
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

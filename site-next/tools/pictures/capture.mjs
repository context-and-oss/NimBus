#!/usr/bin/env node
// Captures NimBus v5.15.1 WebApp screenshots against the real v5.15.1 ASP.NET Core host.
// Usage: node site-next/tools/pictures/capture.mjs --host-dll <PictureHost.dll> --nimbus-source <v5.15.1-dir> [--only <id>] [--out <dir>]

import { spawn } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { launchBrowser } from "./browser.mjs";
import { buildShots } from "./shots.mjs";

const MAX_BYTES = 150 * 1024;
const VARIANTS = [
  { key: "desktop-dark", layout: "desktop", theme: "dark" },
  { key: "desktop-light", layout: "desktop", theme: "light" },
  { key: "mobile-dark", layout: "mobile", theme: "dark" },
  { key: "mobile-light", layout: "mobile", theme: "light" },
];

function parseArgs(argv) {
  const args = {
    hostDll: process.env.NIMBUS_PICTURE_HOST_DLL || "",
    nimbusSource: process.env.NIMBUS_SOURCE || "",
    outDir: path.resolve(import.meta.dirname, "../../images/webapp"),
    only: null,
  };
  for (let i = 0; i < argv.length; i++) {
    if (argv[i] === "--host-dll" && argv[i + 1]) args.hostDll = argv[++i];
    else if (argv[i] === "--nimbus-source" && argv[i + 1]) args.nimbusSource = argv[++i];
    else if (argv[i] === "--out" && argv[i + 1]) args.outDir = path.resolve(argv[++i]);
    else if (argv[i] === "--only" && argv[i + 1]) args.only = argv[++i];
  }
  if (!args.hostDll || !fs.existsSync(args.hostDll)) throw new Error(`--host-dll missing: '${args.hostDll}'`);
  if (!args.nimbusSource || !fs.existsSync(path.join(args.nimbusSource, "src", "NimBus.WebApp", "ClientApp", "build", "public"))) {
    throw new Error(`--nimbus-source must contain built ClientApp/build/public: '${args.nimbusSource}'`);
  }
  return args;
}

async function startHost(hostDll, nimbusSource) {
  const proc = spawn("dotnet", [hostDll, "--nimbus-source", nimbusSource], { stdio: ["ignore", "pipe", "pipe"] });
  let stdout = "";
  let stderr = "";
  const info = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => { proc.kill(); reject(new Error(`Host timed out.\n${stdout}\n${stderr}`)); }, 60_000);
    proc.stdout.on("data", (c) => {
      stdout += c.toString("utf8");
      const m = stdout.match(/^READY (http:\/\/127\.0\.0\.1:\d+) ([0-9a-f-]+) ([0-9a-f-]+) ([0-9a-f-]+)\s*$/mi);
      if (m) { clearTimeout(timer); resolve({ baseUrl: m[1], primaryEventId: m[2], primaryFailedMessageId: m[3], primarySessionId: m[4] }); }
    });
    proc.stderr.on("data", (c) => { stderr += c.toString("utf8"); });
    proc.once("exit", (code) => { clearTimeout(timer); reject(new Error(`Host exited (${code}).\n${stdout}\n${stderr}`)); });
  });
  return {
    ...info,
    getStderr: () => stderr.trim(),
    async stop() {
      proc.kill();
      await new Promise((r) => { const t = setTimeout(r, 2000); proc.once("exit", () => { clearTimeout(t); r(); }); });
    },
  };
}

async function apiJson(baseUrl, route, init) {
  const r = await fetch(`${baseUrl}${route}`, init);
  const text = await r.text();
  if (!r.ok) throw new Error(`API ${init?.method ?? "GET"} ${route} -> ${r.status}: ${text.slice(0, 300)}`);
  return text ? JSON.parse(text) : null;
}

async function serverTotals(baseUrl) {
  const metrics = await apiJson(baseUrl, "/api/v1/metrics/overview?period=1d");
  const monitor = await apiJson(baseUrl, "/api/v1/monitor/feed/status");
  return {
    handled: (metrics.handled || []).reduce((s, r) => s + r.count, 0),
    failedAttempts: (metrics.failed || []).reduce((s, r) => s + r.count, 0),
    // EndpointStatusCount.failedCount already sums failed + deadlettered + unsupported (Mapper.cs).
    unresolved: (monitor.endpoints || []).reduce((s, e) => s + (e.status?.failedCount ?? 0), 0),
    blocked: (monitor.endpoints || []).reduce((s, e) => s + (e.blockedSessionCount ?? 0), 0),
  };
}

async function captureUnderBudget(browser, opts) {
  let last = null;
  for (const quality of [86, 80, 74, 68, 60, 52, 44]) {
    last = await browser.capture({ ...opts, quality });
    if (last.buffer.length <= MAX_BYTES) return { ...last, quality };
  }
  throw new Error(`${opts.url} exceeded ${MAX_BYTES} bytes even at q=44 (${last.buffer.length} bytes)`);
}

const args = parseArgs(process.argv.slice(2));
const host = await startHost(args.hostDll, args.nimbusSource);
const browser = await launchBrowser();
console.log(`Host: ${host.baseUrl} | Engine: ${browser.engine}`);

const stagedFiles = new Map();
const manifestImages = [];

try {
  const pre = await serverTotals(host.baseUrl);
  console.log(`Pre-recovery (24h): handled=${pre.handled}, failedAttempts=${pre.failedAttempts}, unresolved=${pre.unresolved}, blockedSessions=${pre.blocked}`);
  if (pre.failedAttempts !== 4 || pre.unresolved !== 4 || pre.blocked !== 4) {
    throw new Error(`Expected 4/4/4 pre-recovery, got ${pre.failedAttempts}/${pre.unresolved}/${pre.blocked}`);
  }

  const allShots = buildShots(host);
  const shots = args.only ? allShots.filter((s) => s.id === args.only) : allShots;
  if (shots.length === 0) throw new Error(`No shot matched --only '${args.only}'`);

  const runShot = async (shot, expectedFailed) => {
    const files = {};
    const dimensions = {};
    for (const v of VARIANTS) {
      const cfg = shot[v.layout];
      if (!cfg) continue;
      const fileName = `${shot.id}-${v.key}.webp`;
      const result = await captureUnderBudget(browser, {
        url: `${host.baseUrl}${shot.route}`, viewport: cfg.viewport, dpr: cfg.dpr,
        theme: v.theme, collapsed: cfg.collapsed, readyFn: shot.readyFn,
        actionFn: shot.actionFn, postReadyFn: shot.postReadyFn,
        clipFn: cfg.clipFn, clipArg: cfg.clipArg, extractFn: shot.extractFailedFn,
      });
      if (result.width !== result.cssWidth * cfg.dpr) {
        throw new Error(`${fileName}: expected ${result.cssWidth * cfg.dpr} real px (${cfg.dpr}x), got ${result.width}x${result.height}`);
      }
      if (v.layout === "mobile" && result.cssWidth !== 390) {
        throw new Error(`${fileName}: mobile CSS width must be 390, got ${result.cssWidth}`);
      }
      if (shot.extractFailedFn && result.extracted !== null && result.extracted !== expectedFailed) {
        throw new Error(`Consistency check failed on ${fileName}: got ${result.extracted}, expected ${expectedFailed}`);
      }
      stagedFiles.set(fileName, result.buffer);
      files[v.key] = fileName;
      dimensions[v.key] = {
        width: result.width, height: result.height, bytes: result.buffer.length,
        cssWidth: result.cssWidth, cssHeight: result.cssHeight,
      };
      console.log(`  ${fileName.padEnd(42)} ${result.width}x${result.height} (${result.cssWidth}x${result.cssHeight} CSS) ${(result.buffer.length / 1024).toFixed(1)} KB q=${result.quality} failed=${result.extracted ?? "-"}`);
    }
    const entry = { id: shot.id, route: shot.route, mode: shot.mode, alt: shot.alt, mobileAlt: shot.mobileAlt, sentence: shot.sentence, files, dimensions };
    if (shot.mobileNote) entry.mobileNote = shot.mobileNote;
    manifestImages.push(entry);
  };

  for (const shot of shots.filter((s) => s.mode === "incident")) await runShot(shot, pre.unresolved);

  const recoveredShots = shots.filter((s) => s.mode === "recovered");
  let recoveryViaApi = false;
  if (recoveredShots.length > 0) {
    // Plain resubmission through the real WebApp API (no comment).
    await apiJson(host.baseUrl, `/api/v1/event/resubmit/${host.primaryEventId}/${host.primaryFailedMessageId}`, { method: "POST" });
    recoveryViaApi = true;
    await new Promise((r) => setTimeout(r, 5500));

    const post = await serverTotals(host.baseUrl);
    console.log(`Post-recovery (24h): historicalFailedAttempts=${post.failedAttempts}, unresolved=${post.unresolved}, blockedSessions=${post.blocked}`);
    if (post.failedAttempts !== 4 || post.unresolved !== 3 || post.blocked !== 3) {
      throw new Error(`Expected 4/3/3 post-recovery, got ${post.failedAttempts}/${post.unresolved}/${post.blocked}`);
    }
    for (const shot of recoveredShots) await runShot(shot, post.unresolved);
  }

  fs.mkdirSync(args.outDir, { recursive: true });
  for (const [fileName, buffer] of stagedFiles) fs.writeFileSync(path.join(args.outDir, fileName), buffer);
  if (!args.only) {
    const manifest = {
      tag: "v5.15.1",
      source: "NimBus.WebApp (real server + InMemoryMessageStore + CrmErpDemo.Contracts)",
      user: { name: "Alex Wilber", email: "alex.wilber@example.com", siteRole: "Owner", isPiiReader: false },
      recoveryViaApi,
      images: manifestImages,
    };
    fs.writeFileSync(path.join(args.outDir, "images.json"), `${JSON.stringify(manifest, null, 2)}\n`, "utf8");
  }
  console.log(`Published ${stagedFiles.size} WebP images${args.only ? "" : " and images.json"} to ${args.outDir}`);
} finally {
  await browser.close();
  await host.stop();
  const err = host.getStderr();
  if (err) console.log("Host stderr:", err.slice(0, 600));
}

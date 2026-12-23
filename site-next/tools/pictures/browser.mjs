// Browser driver: uses website/'s installed Playwright when available, and falls back
// to driving local Chromium/Edge over Chrome DevTools Protocol (CDP) using Node's
// built-in WebSocket when website/node_modules has not been installed yet.

import { spawn } from "node:child_process";
import fs from "node:fs";
import { createRequire } from "node:module";
import os from "node:os";
import path from "node:path";

const HARD_TIMEOUT_MS = 60_000;

function initScript({ theme, collapsed, frozenNowIso }) {
  return `(() => {
    const fixedNow = Date.parse(${JSON.stringify(frozenNowIso)});
    const RealDate = Date;
    class FrozenDate extends RealDate {
      constructor(...args) {
        if (args.length === 0) super(fixedNow);
        else super(...args);
      }
      static now() { return fixedNow; }
    }
    FrozenDate.parse = RealDate.parse;
    FrozenDate.UTC = RealDate.UTC;
    window.Date = FrozenDate;

    const origFetch = window.fetch.bind(window);
    window.fetch = (input, init) => {
      if (typeof input === "string") {
        input = input.replace(/^https:\\/\\/127\\.0\\.0\\.1:/, "http://127.0.0.1:");
      } else if (input instanceof Request) {
        const rewritten = input.url.replace(/^https:\\/\\/127\\.0\\.0\\.1:/, "http://127.0.0.1:");
        if (rewritten !== input.url) input = new Request(rewritten, input);
      }
      return origFetch(input, init);
    };

    try {
      window.localStorage.setItem("dis-theme", ${JSON.stringify(theme)});
      window.localStorage.setItem("nimbus.sidebar.collapsed", ${JSON.stringify(String(collapsed))});
    } catch {}
  })();`;
}

function tryLoadWebsitePlaywright() {
  const websitePkg = path.resolve(
    import.meta.dirname,
    "../../../website/package.json",
  );
  if (!fs.existsSync(websitePkg)) return null;
  try {
    const req = createRequire(websitePkg);
    return req("playwright");
  } catch {
    return null;
  }
}

function findLocalChromiumExecutable() {
  const candidates = [];
  const pwCache = path.join(os.homedir(), "AppData", "Local", "ms-playwright");
  if (fs.existsSync(pwCache)) {
    const dirs = fs
      .readdirSync(pwCache)
      .filter((d) => /^chromium-\d+$/.test(d))
      .sort()
      .reverse();
    for (const d of dirs) {
      candidates.push(path.join(pwCache, d, "chrome-win64", "chrome.exe"));
      candidates.push(path.join(pwCache, d, "chrome-win", "chrome.exe"));
    }
  }
  candidates.push(
    "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
    "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
    "C:/Program Files/Google/Chrome/Application/chrome.exe",
  );
  for (const exe of candidates) {
    if (fs.existsSync(exe)) return exe;
  }
  throw new Error(
    "No browser found. Install website dependencies (npm --prefix website ci) or ensure Edge/Chrome is installed.",
  );
}

class RawCdpClient {
  constructor(ws) {
    this.ws = ws;
    this.nextId = 1;
    this.pending = new Map();
    this.listeners = new Map();
    ws.addEventListener("message", (ev) => {
      const msg = JSON.parse(String(ev.data));
      if (msg.id && this.pending.has(msg.id)) {
        const { resolve, reject } = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        if (msg.error) reject(new Error(msg.error.message || JSON.stringify(msg.error)));
        else resolve(msg.result);
      } else if (msg.method) {
        for (const fn of this.listeners.get(msg.method) ?? []) fn(msg.params);
      }
    });
  }

  on(method, fn) {
    if (!this.listeners.has(method)) this.listeners.set(method, []);
    this.listeners.get(method).push(fn);
  }

  send(method, params = {}) {
    const id = this.nextId++;
    return new Promise((resolve, reject) => {
      this.pending.set(id, { resolve, reject });
      this.ws.send(JSON.stringify({ id, method, params }));
    });
  }

  close() {
    this.ws.close();
  }
}

async function launchRawCdp() {
  const exe = findLocalChromiumExecutable();
  const userDataDir = fs.mkdtempSync(path.join(os.tmpdir(), "nimbus-pictures-"));
  const proc = spawn(
    exe,
    [
      "--headless=new",
      "--disable-gpu",
      "--lang=en-US",
      "--no-first-run",
      "--no-default-browser-check",
      "--hide-scrollbars",
      "--remote-debugging-port=0",
      `--user-data-dir=${userDataDir}`,
      "about:blank",
    ],
    { stdio: ["ignore", "pipe", "pipe"] },
  );

  let stderr = "";
  const wsUrl = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      proc.kill();
      reject(new Error(`Browser startup timed out:\n${stderr}`));
    }, 20_000);
    proc.stderr.on("data", (chunk) => {
      stderr += chunk.toString("utf8");
      const m = stderr.match(/DevTools listening on (ws:\/\/[^\s]+)/);
      if (m) {
        clearTimeout(timer);
        resolve(m[1]);
      }
    });
    proc.once("exit", (code) => {
      clearTimeout(timer);
      reject(new Error(`Browser exited (${code}) before DevTools ready:\n${stderr}`));
    });
  });

  const debugOrigin = wsUrl.replace(/^ws:/, "http:").replace(/\/devtools\/.*$/, "");

  return {
    engine: `cdp (${path.basename(exe)})`,
    async capture({ url, viewport, dpr, theme, collapsed, frozenNowIso, readyFn, actionFn, postReadyFn, clipFn, clipArg, extractFn, quality }) {
      const targetResp = await fetch(`${debugOrigin}/json/new?about:blank`, { method: "PUT" });
      const target = await targetResp.json();
      const ws = new WebSocket(target.webSocketDebuggerUrl);
      await new Promise((resolve, reject) => {
        ws.addEventListener("open", resolve, { once: true });
        ws.addEventListener("error", reject, { once: true });
      });
      const cdp = new RawCdpClient(ws);
      const errors = [];
      cdp.on("Runtime.exceptionThrown", (p) => {
        errors.push(p.exceptionDetails?.exception?.description || p.exceptionDetails?.text || "Runtime exception");
      });

      const deadline = Date.now() + HARD_TIMEOUT_MS;
      try {
        await cdp.send("Page.enable");
        await cdp.send("Runtime.enable");
        await cdp.send("Emulation.setTimezoneOverride", { timezoneId: "UTC" });
        await cdp.send("Emulation.setEmulatedMedia", {
          features: [
            { name: "prefers-color-scheme", value: theme },
            { name: "prefers-reduced-motion", value: "reduce" },
          ],
        });
        await cdp.send("Emulation.setDeviceMetricsOverride", {
          width: viewport.width,
          height: viewport.height,
          deviceScaleFactor: dpr,
          mobile: false,
        });
        await cdp.send("Page.addScriptToEvaluateOnNewDocument", {
          source: initScript({ theme, collapsed, frozenNowIso }),
        });

        await cdp.send("Page.navigate", { url });

        const evalInPage = async (expression) => {
          const r = await cdp.send("Runtime.evaluate", {
            expression,
            returnByValue: true,
            awaitPromise: true,
          });
          if (r.exceptionDetails) {
            throw new Error(r.exceptionDetails.exception?.description || r.exceptionDetails.text);
          }
          return r.result?.value;
        };

        await pollUntil(async () => {
          const ready = await evalInPage(`(${readyFn.toString()})()`);
          return Boolean(ready);
        }, deadline, "page ready", async () => {
          const diag = await evalInPage(
            `JSON.stringify({ href: location.href, text: (document.body?.innerText || "").slice(0, 500) })`,
          ).catch(() => "{}");
          return `diag=${diag} errors=${JSON.stringify(errors)}`;
        });

        if (actionFn) {
          await evalInPage(`(${actionFn.toString()})()`);
          await new Promise((r) => setTimeout(r, 250));
          const afterFn = postReadyFn ?? readyFn;
          await pollUntil(async () => {
            const ready = await evalInPage(`(${afterFn.toString()})()`);
            return Boolean(ready);
          }, deadline, "post-action ready");
        }

        // Wait for fonts, finish transitions, freeze infinite animations at t=0, and wait two frames.
        await evalInPage(
          `document.fonts.ready.then(() => {
            for (const a of document.getAnimations()) {
              if (a.effect?.getTiming?.().iterations === Infinity) { a.pause(); a.currentTime = 0; }
              else if (a.playState === "running") { a.finish(); }
            }
            return new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
          })`,
        );

        const extracted = extractFn
          ? await evalInPage(`(${extractFn.toString()})()`)
          : undefined;
        const clip = clipFn
          ? await evalInPage(`(${clipFn.toString()})(${JSON.stringify(clipArg)})`)
          : undefined;
        const shotParams = {
          format: "webp",
          quality,
          fromSurface: true,
          ...(clip ? { clip: { ...clip, scale: 1 } } : {}),
        };
        const { data } = await cdp.send("Page.captureScreenshot", shotParams);
        if (errors.length > 0) {
          throw new Error(`Page runtime errors: ${errors.join("; ")}`);
        }
        return {
          buffer: Buffer.from(data, "base64"),
          width: Math.round((clip ? clip.width : viewport.width) * dpr),
          height: Math.round((clip ? clip.height : viewport.height) * dpr),
          extracted,
        };
      } finally {
        cdp.close();
        await fetch(`${debugOrigin}/json/close/${target.id}`).catch(() => {});
      }
    },
    async close() {
      proc.kill();
      await new Promise((r) => {
        const t = setTimeout(r, 1000);
        proc.once("exit", () => {
          clearTimeout(t);
          r();
        });
      });
      try {
        fs.rmSync(userDataDir, { recursive: true, force: true });
      } catch {
        // Windows may hold a lock on Crashpad briefly after exit.
      }
    },
  };
}

async function launchPlaywright(pw) {
  const browser = await pw.chromium.launch({ headless: true });
  return {
    engine: "playwright (website/)",
    async capture({ url, viewport, dpr, theme, collapsed, frozenNowIso, readyFn, actionFn, postReadyFn, clipFn, clipArg, extractFn, quality }) {
      const context = await browser.newContext({
        viewport,
        deviceScaleFactor: dpr,
        colorScheme: theme,
        reducedMotion: "reduce",
        locale: "en-US",
        timezoneId: "UTC",
      });
      await context.addInitScript(initScript({ theme, collapsed, frozenNowIso }));
      const page = await context.newPage();
      page.setDefaultTimeout(HARD_TIMEOUT_MS);
      const errors = [];
      page.on("pageerror", (err) => errors.push(err.message));

      const deadline = Date.now() + HARD_TIMEOUT_MS;
      try {
        await page.goto(url, { waitUntil: "domcontentloaded" });
        await pollUntil(() => page.evaluate(readyFn), deadline, "page ready");
        if (actionFn) {
          await page.evaluate(actionFn);
          await page.waitForTimeout(250);
          await pollUntil(() => page.evaluate(postReadyFn ?? readyFn), deadline, "post-action ready");
        }
        await page.evaluate(() =>
          document.fonts.ready.then(() => {
            for (const a of document.getAnimations()) {
              if (a.effect?.getTiming?.().iterations === Infinity) {
                a.pause();
                a.currentTime = 0;
              } else if (a.playState === "running") {
                a.finish();
              }
            }
            return new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
          }),
        );
        const extracted = extractFn ? await page.evaluate(extractFn) : undefined;
        const clip = clipFn ? await page.evaluate(clipFn, clipArg) : undefined;
        const cdp = await context.newCDPSession(page);
        const { data } = await cdp.send("Page.captureScreenshot", {
          format: "webp",
          quality,
          fromSurface: true,
          ...(clip ? { clip: { ...clip, scale: 1 } } : {}),
        });
        if (errors.length > 0) {
          throw new Error(`Page runtime errors: ${errors.join("; ")}`);
        }
        return {
          buffer: Buffer.from(data, "base64"),
          width: Math.round((clip ? clip.width : viewport.width) * dpr),
          height: Math.round((clip ? clip.height : viewport.height) * dpr),
          extracted,
        };
      } finally {
        await context.close();
      }
    },
    async close() {
      await browser.close();
    },
  };
}

async function pollUntil(fn, deadline, label, diagFn) {
  while (Date.now() < deadline) {
    try {
      if (await fn()) return;
    } catch {
      // keep polling until deadline
    }
    await new Promise((r) => setTimeout(r, 150));
  }
  const extra = diagFn ? `\n${await diagFn()}` : "";
  throw new Error(`Timed out waiting for ${label}${extra}`);
}

export async function launchBrowser() {
  const pw = tryLoadWebsitePlaywright();
  if (pw) return launchPlaywright(pw);
  return launchRawCdp();
}

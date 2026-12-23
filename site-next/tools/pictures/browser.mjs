// Playwright-only browser driver (loaded from website/). Blocks service workers,
// aborts/fails on any traffic leaving 127.0.0.1:<port>, renders at deviceScaleFactor=2,
// and reads the actual pixel dimensions from the encoded WebP header.

import fs from "node:fs";
import { createRequire } from "node:module";
import path from "node:path";

const HARD_TIMEOUT_MS = 60_000;

function loadWebsitePlaywright() {
  const websitePkg = path.resolve(import.meta.dirname, "../../../website/package.json");
  if (!fs.existsSync(websitePkg)) throw new Error(`website/package.json not found at ${websitePkg}`);
  try {
    return createRequire(websitePkg)("playwright");
  } catch (err) {
    throw new Error(`Playwright not installed in website/. Run 'npm --prefix website ci' first. (${err.message})`);
  }
}

export function readWebpDimensions(buf) {
  if (buf.toString("ascii", 0, 4) !== "RIFF" || buf.toString("ascii", 8, 12) !== "WEBP") {
    throw new Error("Invalid WebP header");
  }
  const chunk = buf.toString("ascii", 12, 16);
  if (chunk === "VP8 ") {
    return { width: buf.readUInt16LE(26) & 0x3fff, height: buf.readUInt16LE(28) & 0x3fff };
  }
  if (chunk === "VP8L") {
    const bits = buf.readUInt32LE(21);
    return { width: (bits & 0x3fff) + 1, height: ((bits >> 14) & 0x3fff) + 1 };
  }
  if (chunk === "VP8X") {
    return {
      width: (buf[24] | (buf[25] << 8) | (buf[26] << 16)) + 1,
      height: (buf[27] | (buf[28] << 8) | (buf[29] << 16)) + 1,
    };
  }
  throw new Error(`Unsupported WebP chunk '${chunk}'`);
}

function initScript({ theme, collapsed, allowedOrigin }) {
  const httpsLocal = allowedOrigin.replace(/^http:/, "https:");
  return `(() => {
    const origFetch = window.fetch.bind(window);
    window.fetch = (input, init) => {
      if (typeof input === "string" && input.startsWith(${JSON.stringify(httpsLocal)})) {
        input = ${JSON.stringify(allowedOrigin)} + input.slice(${httpsLocal.length});
      } else if (input instanceof Request && input.url.startsWith(${JSON.stringify(httpsLocal)})) {
        input = new Request(${JSON.stringify(allowedOrigin)} + input.url.slice(${httpsLocal.length}), input);
      }
      return origFetch(input, init);
    };
    try {
      window.localStorage.setItem("dis-theme", ${JSON.stringify(theme)});
      window.localStorage.setItem("nimbus.sidebar.collapsed", ${JSON.stringify(String(collapsed))});
    } catch {}
  })();`;
}

async function pollUntil(fn, deadline, label, diagFn) {
  while (Date.now() < deadline) {
    try { if (await fn()) return; } catch {}
    await new Promise((r) => setTimeout(r, 150));
  }
  throw new Error(`Timed out waiting for ${label}\n${diagFn ? await diagFn() : ""}`);
}

export async function launchBrowser() {
  const browser = await loadWebsitePlaywright().chromium.launch({ headless: true });

  return {
    engine: "playwright (website/)",
    async capture({ url, viewport, dpr, theme, collapsed, readyFn, actionFn, postReadyFn, clipFn, clipArg, extractFn, quality }) {
      const allowedOrigin = new URL(url).origin;
      const allowedWsOrigin = allowedOrigin.replace(/^http:/, "ws:");
      const context = await browser.newContext({
        viewport, deviceScaleFactor: dpr, colorScheme: theme, reducedMotion: "reduce",
        locale: "en-US", timezoneId: "UTC", serviceWorkers: "block",
      });
      await context.addInitScript(initScript({ theme, collapsed, allowedOrigin }));

      const foreignTraffic = [];
      await context.route("**/*", async (route) => {
        const u = route.request().url();
        if (u.startsWith(allowedOrigin) || u.startsWith("data:") || u.startsWith("blob:")) await route.continue();
        else { foreignTraffic.push(`HTTP ${u}`); await route.abort("blockedbyclient"); }
      });

      const page = await context.newPage();
      page.setDefaultTimeout(HARD_TIMEOUT_MS);
      const errors = [];
      page.on("pageerror", (err) => errors.push(err.message));
      page.on("websocket", (ws) => { if (!ws.url().startsWith(allowedWsOrigin)) foreignTraffic.push(`WS ${ws.url()}`); });

      const deadline = Date.now() + HARD_TIMEOUT_MS;
      const diagFn = () => page.evaluate(() => ({ href: location.href, text: (document.body?.innerText || "").slice(0, 600) }))
        .then((d) => JSON.stringify({ ...d, errors, foreignTraffic }))
        .catch(() => JSON.stringify({ errors, foreignTraffic }));

      try {
        await page.goto(url, { waitUntil: "domcontentloaded" });
        await pollUntil(() => page.evaluate(readyFn), deadline, "page ready", diagFn);
        if (actionFn) {
          await page.evaluate(actionFn);
          await page.waitForTimeout(250);
          await pollUntil(() => page.evaluate(postReadyFn ?? readyFn), deadline, "post-action ready", diagFn);
        }
        await page.evaluate(() => document.fonts.ready.then(() => {
          for (const a of document.getAnimations()) {
            if (a.effect?.getTiming?.().iterations === Infinity) { a.pause(); a.currentTime = 0; }
            else if (a.playState === "running") a.finish();
          }
          return new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
        }));

        const extracted = extractFn ? await page.evaluate(extractFn) : undefined;
        const clip = clipFn ? await page.evaluate(clipFn, clipArg) : { x: 0, y: 0, width: viewport.width, height: viewport.height };
        const cdp = await context.newCDPSession(page);
        const { data } = await cdp.send("Page.captureScreenshot", {
          format: "webp",
          quality,
          fromSurface: true,
          clip: { x: clip.x, y: clip.y, width: clip.width, height: clip.height, scale: dpr },
        });
        if (foreignTraffic.length > 0) throw new Error(`Outbound traffic left ${allowedOrigin}: ${foreignTraffic.join("; ")}`);
        if (errors.length > 0) throw new Error(`Page runtime errors: ${errors.join("; ")}`);

        const buffer = Buffer.from(data, "base64");
        const { width, height } = readWebpDimensions(buffer);
        return { buffer, width, height, cssWidth: Math.round(clip.width), cssHeight: Math.round(clip.height), extracted };
      } finally {
        await context.close();
      }
    },
    async close() { await browser.close(); },
  };
}

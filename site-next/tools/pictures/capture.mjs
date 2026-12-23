#!/usr/bin/env node
// Captures real dark & light desktop and 390px-readable phone screenshots of the
// released NimBus v5.15.1 WebApp from a built ClientApp directory.
//
// Usage:
//   node site-next/tools/pictures/capture.mjs --build C:/Git/NimBus-v5151/src/NimBus.WebApp/ClientApp/build/public
//   node site-next/tools/pictures/capture.mjs --build <path> --only event-details-failed

import fs from "node:fs";
import path from "node:path";
import { launchBrowser } from "./browser.mjs";
import { startMockServer } from "./mock-server.mjs";
import { SHOTS } from "./shots.mjs";

const MAX_BYTES = 150 * 1024;
const TARGET_BYTES = 80 * 1024;
const THEMES = ["dark", "light"];

function parseArgs(argv) {
  const args = {
    build: process.env.NIMBUS_CLIENTAPP_BUILD ?? "",
    out: path.resolve(import.meta.dirname, "../../images/webapp"),
    only: null,
  };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === "--build") args.build = argv[++i];
    else if (a === "--out") args.out = path.resolve(argv[++i]);
    else if (a === "--only") args.only = new Set(argv[++i].split(",").map((s) => s.trim()).filter(Boolean));
    else throw new Error(`Unknown argument: ${a}`);
  }
  if (!args.build) {
    throw new Error("Pass --build <path/to/ClientApp/build/public> (or set NIMBUS_CLIENTAPP_BUILD).");
  }
  return args;
}

async function captureWithBudget(browser, options) {
  let quality = 80;
  let result = await browser.capture({ ...options, quality });
  while (result.buffer.length > MAX_BYTES && quality > 50) {
    quality -= 8;
    result = await browser.capture({ ...options, quality });
  }
  if (result.buffer.length > MAX_BYTES) {
    throw new Error(
      `File exceeds ${MAX_BYTES} byte budget (${result.buffer.length} bytes even at quality ${quality})`,
    );
  }
  return { ...result, quality };
}

async function main() {
  const args = parseArgs(process.argv.slice(2));
  const selected = args.only ? SHOTS.filter((s) => args.only.has(s.id)) : SHOTS;
  if (selected.length === 0) {
    throw new Error("No matching shots selected.");
  }

  fs.mkdirSync(args.out, { recursive: true });
  const server = await startMockServer(path.resolve(args.build));
  const browser = await launchBrowser();
  console.log(`Server: ${server.baseUrl} | Engine: ${browser.engine}`);

  const manifestPath = path.join(args.out, "images.json");
  const existingManifest = fs.existsSync(manifestPath)
    ? JSON.parse(fs.readFileSync(manifestPath, "utf8"))
    : { version: "5.15.1", images: {} };

  const renderedFailedTotals = {};

  try {
    for (const shot of selected) {
      server.setMode(shot.mode);
      const frozenNowIso = server.getModeData().nowIso;
      const entry = {
        id: shot.id,
        route: shot.route,
        alt: shot.alt,
        sentence: shot.sentence,
        files: {},
      };

      for (const form of ["desktop", "mobile"]) {
        const spec = shot[form];
        for (const theme of THEMES) {
          server.takeUnhandled();
          const fileName = `${shot.id}-${form}-${theme}.webp`;
          const filePath = path.join(args.out, fileName);

          const res = await captureWithBudget(browser, {
            url: `${server.baseUrl}${shot.route}`,
            viewport: spec.viewport,
            dpr: spec.dpr,
            theme,
            collapsed: spec.collapsed,
            frozenNowIso,
            readyFn: shot.readyFn,
            actionFn: shot.actionFn,
            postReadyFn: shot.postReadyFn,
            clipFn: spec.clipFn,
            clipArg: spec.clipArg,
            extractFn: form === "desktop" && theme === "dark" ? shot.extractFailedFn : undefined,
          });

          if (form === "desktop" && theme === "dark" && shot.extractFailedFn) {
            if (typeof res.extracted !== "number" || !Number.isFinite(res.extracted)) {
              throw new Error(`Consistency check could not read failed total from rendered DOM of ${shot.id}`);
            }
            renderedFailedTotals[shot.id] = res.extracted;
          }

          const unhandled = server.takeUnhandled();
          if (unhandled.length > 0) {
            throw new Error(
              `Shot ${fileName} requested unmocked API route(s):\n  ${unhandled.join("\n  ")}`,
            );
          }

          fs.writeFileSync(filePath, res.buffer);
          const kb = (res.buffer.length / 1024).toFixed(1);
          const flag = res.buffer.length > TARGET_BYTES ? " (>80 KB)" : "";
          console.log(`  ok ${fileName}  ${res.width}x${res.height}  ${kb} KB (q=${res.quality})${flag}`);

          entry.files[`${form}-${theme}`] = {
            file: fileName,
            width: res.width,
            height: res.height,
            bytes: res.buffer.length,
          };
        }
      }

      existingManifest.images[shot.id] = entry;
    }

    // Verify every rendered screen reports the exact same unresolved-failure total.
    const counts = Object.values(renderedFailedTotals);
    if (counts.length > 1) {
      const unique = new Set(counts);
      if (unique.size !== 1) {
        throw new Error(
          `Rendered DOM failed totals disagree across screens: ${JSON.stringify(renderedFailedTotals)}`,
        );
      }
      console.log(`Consistency OK across rendered screens: ${JSON.stringify(renderedFailedTotals)}`);
    }

    fs.writeFileSync(manifestPath, JSON.stringify(existingManifest, null, 2) + "\n");
    console.log(`Wrote ${manifestPath}`);
  } finally {
    const unhandled = server.takeUnhandled();
    if (unhandled.length > 0) {
      console.error("Unhandled API routes during run:\n  " + unhandled.join("\n  "));
    }
    await browser.close();
    await server.close();
  }
}

main().catch((err) => {
  console.error(err);
  process.exit(1);
});

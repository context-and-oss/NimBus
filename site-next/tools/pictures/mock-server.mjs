// Local HTTP server serving a built ClientApp (build/public), strict /api/v1/* mocks,
// and a minimal SignalR SSE hub (/hubs/gridevents) so the Flow page reports "Live".
// Any unhandled API request returns 501 and is recorded so the capture run fails loudly
// instead of saving a half-empty screen.

import fs from "node:fs";
import http from "node:http";
import path from "node:path";
import { createMockData } from "./mock-data.mjs";

const MIME = {
  ".html": "text/html; charset=utf-8",
  ".js": "application/javascript; charset=utf-8",
  ".css": "text/css; charset=utf-8",
  ".json": "application/json; charset=utf-8",
  ".svg": "image/svg+xml",
  ".png": "image/png",
  ".webp": "image/webp",
  ".ico": "image/x-icon",
  ".woff2": "font/woff2",
  ".woff": "font/woff",
  ".txt": "text/plain; charset=utf-8",
};

const RECORD_SEP = "\x1e";

function readBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    req.on("data", (chunk) => chunks.push(chunk));
    req.on("end", () => {
      const raw = Buffer.concat(chunks).toString("utf8");
      if (!raw) return resolve(undefined);
      try {
        resolve(JSON.parse(raw));
      } catch {
        resolve(raw);
      }
    });
    req.on("error", reject);
  });
}

function sendJson(res, status, data) {
  const body = JSON.stringify(data);
  res.writeHead(status, {
    "Content-Type": "application/json; charset=utf-8",
    "Cache-Control": "no-store",
  });
  res.end(body);
}

function resolveApi(method, pathname, _query, body, data) {
  if (method === "GET" && pathname === "/api/v1/app/stats") return [200, data.appStats];
  if (method === "GET" && pathname === "/api/v1/access-control/me") return [200, data.accessMe];
  if (method === "GET" && pathname === "/api/v1/auth/me") return [200, data.authMe];
  if (method === "GET" && pathname === "/api/v1/me") return [200, data.me];
  if (method === "GET" && pathname === "/api/v1/approvals") return [200, data.approvalsPending];
  if (method === "GET" && pathname === "/api/v1/admin/simulation") return [200, data.simulationStatus];
  if (method === "GET" && pathname === "/api/v1/admin/cost/status") return [200, data.costStatus];
  if (method === "GET" && pathname === "/api/v1/admin/agent-keys/anomalies") return [200, data.anomalies];

  if (method === "GET" && pathname === "/api/v1/endpoint/endpoints") return [200, data.endpointIds];
  if (method === "GET" && pathname === "/api/v1/endpoint/status/count") {
    return [200, data.endpointStatusCounts];
  }
  if (method === "POST" && pathname === "/api/v1/endpoint/status/count") {
    const requested = Array.isArray(body) ? new Set(body) : null;
    const rows = requested
      ? data.endpointStatusCounts.filter((r) => requested.has(r.endpointId))
      : data.endpointStatusCounts;
    return [200, rows];
  }
  if (method === "GET" && pathname === "/api/v1/alert-rules/firing") return [200, data.firingEndpoints];
  if (method === "GET" && pathname === "/api/v1/event-types") return [200, data.eventTypes];

  if (method === "GET" && pathname === "/api/v1/integration-intelligence/status") {
    return [200, { status: "Disabled", contractVersion: 1 }];
  }

  let m;
  if (method === "GET" && (m = pathname.match(/^\/api\/v1\/metadata\/([^/]+)$/))) {
    const meta = data.metadataByEndpoint[decodeURIComponent(m[1])];
    if (meta) return [200, meta];
  }

  if (method === "GET" && (m = pathname.match(/^\/api\/v1\/event\/data\/([^/]+)\/([^/]+)$/))) {
    const key = `${decodeURIComponent(m[1])}/${decodeURIComponent(m[2])}`;
    if (key in data.eventsByKey) return [200, data.eventsByKey[key]];
  }

  if (
    method === "GET" &&
    (m = pathname.match(/^\/api\/v1\/event\/details\/([^/]+)\/([^/]+)\/history$/))
  ) {
    const key = `${decodeURIComponent(m[1])}/${decodeURIComponent(m[2])}`;
    if (key in data.historyByKey) return [200, data.historyByKey[key]];
  }

  if (method === "GET" && (m = pathname.match(/^\/api\/v1\/event\/audit\/([^/]+)$/))) {
    const id = decodeURIComponent(m[1]);
    if (id in data.auditsByEventId) return [200, data.auditsByEventId[id]];
  }

  if (
    method === "GET" &&
    (m = pathname.match(/^\/api\/v1\/event\/blocked\/([^/]+)\/([^/]+)$/))
  ) {
    const key = `${decodeURIComponent(m[1])}/${decodeURIComponent(m[2])}`;
    if (key in data.blockedByKey) return [200, data.blockedByKey[key]];
  }

  if (method === "GET" && (m = pathname.match(/^\/api\/v1\/event\/([^/]+)\/([^/]+)$/))) {
    const key = `${decodeURIComponent(m[1])}/${decodeURIComponent(m[2])}`;
    if (key in data.blockedMessagesByKey) return [200, data.blockedMessagesByKey[key]];
  }

  if (method === "POST" && pathname === "/api/v1/audits/search") {
    const eventId = body?.filter?.eventId;
    if (eventId && eventId in data.auditSearchByEventId) {
      return [200, { audits: data.auditSearchByEventId[eventId], continuationToken: null }];
    }
    return [200, { audits: Object.values(data.auditSearchByEventId).flat(), continuationToken: null }];
  }

  if (method === "POST" && pathname === "/api/v1/failed/histogram") return [200, data.failedHistogram];
  if (method === "POST" && pathname === "/api/v1/failed/search") return [200, data.failedSearch];
  if (method === "POST" && pathname === "/api/v1/failed/error-groups") {
    return [200, data.failedErrorGroups];
  }

  if (
    method === "POST" &&
    (m = pathname.match(/^\/api\/v1\/endpoint\/([^/]+)\/sessions\/batch$/))
  ) {
    const ep = decodeURIComponent(m[1]);
    if (ep in data.sessionsBatchByEndpoint) return [200, data.sessionsBatchByEndpoint[ep]];
  }

  if (method === "GET" && pathname === "/api/v1/metrics/overview") return [200, data.metricsOverview];
  if (method === "GET" && pathname === "/api/v1/metrics/latency") return [200, data.metricsLatency];
  if (method === "GET" && pathname === "/api/v1/metrics/timeseries") {
    return [200, data.metricsTimeseries];
  }
  if (method === "GET" && pathname === "/api/v1/metrics/timeseries-by-eventtype") {
    return [200, data.metricsTimeseriesByEventtype];
  }

  if (method === "GET" && pathname === "/api/v1/access-control") return [200, data.accessControlSite];
  if (
    method === "GET" &&
    (m = pathname.match(/^\/api\/v1\/access-control\/endpoint\/([^/]+)$/))
  ) {
    const ep = decodeURIComponent(m[1]);
    if (ep in data.accessControlByEndpoint) return [200, data.accessControlByEndpoint[ep]];
  }

  if (method === "GET" && pathname === "/api/v1/monitor/feed/status") {
    return [200, data.monitorFeedStatus];
  }
  if (method === "GET" && pathname === "/api/v1/monitor/feed/metrics") {
    return [200, data.monitorFeedMetrics];
  }
  if (method === "GET" && pathname === "/api/v1/monitor/feed/history") {
    return [200, data.monitorFeedHistory];
  }

  if (method === "POST" && pathname === "/api/v1/messages/search") {
    return [200, { messages: data.liveMessages, continuationToken: null }];
  }

  return null;
}

export async function startMockServer(buildDir) {
  const indexHtml = path.join(buildDir, "index.html");
  if (!fs.existsSync(indexHtml)) {
    throw new Error(`ClientApp build not found at ${indexHtml}`);
  }

  const datasets = {
    incident: createMockData("incident"),
    recovered: createMockData("recovered"),
  };
  let activeMode = "incident";
  const unhandled = [];
  const handled = new Set();
  const sseStreams = new Map();
  let nextConnId = 1;

  const server = http.createServer(async (req, res) => {
    const url = new URL(req.url ?? "/", "http://127.0.0.1");
    const method = (req.method ?? "GET").toUpperCase();
    const pathname = url.pathname;

    // Minimal SignalR ServerSentEvents hub (/hubs/gridevents) so Flow reports "Live".
    if (pathname === "/hubs/gridevents/negotiate" && method === "POST") {
      const token = `mock-conn-${nextConnId++}`;
      sendJson(res, 200, {
        negotiateVersion: 1,
        connectionId: token,
        connectionToken: token,
        availableTransports: [
          { transport: "ServerSentEvents", transferFormats: ["Text"] },
        ],
      });
      return;
    }

    if (pathname === "/hubs/gridevents" && method === "GET") {
      const id = url.searchParams.get("id") ?? "default";
      res.writeHead(200, {
        "Content-Type": "text/event-stream; charset=utf-8",
        "Cache-Control": "no-cache",
        Connection: "keep-alive",
      });
      // Initial SSE comment flushes headers so EventSource opens immediately.
      res.write(":\n\n");
      sseStreams.set(id, res);
      req.on("close", () => {
        if (sseStreams.get(id) === res) sseStreams.delete(id);
      });
      return;
    }

    if (pathname === "/hubs/gridevents" && method === "POST") {
      const id = url.searchParams.get("id") ?? "default";
      const raw = await readBody(req);
      const stream = sseStreams.get(id);
      // Respond to the SignalR JSON protocol handshake with an empty handshake ack.
      if (stream && typeof raw === "string" && raw.includes('"protocol"')) {
        stream.write(`data: {}${RECORD_SEP}\n\n`);
      }
      res.writeHead(200, { "Content-Type": "text/plain; charset=utf-8" });
      res.end("");
      return;
    }

    if (pathname === "/hubs/gridevents" && method === "DELETE") {
      const id = url.searchParams.get("id") ?? "default";
      const stream = sseStreams.get(id);
      if (stream) {
        sseStreams.delete(id);
        stream.end();
      }
      res.writeHead(202);
      res.end();
      return;
    }

    if (pathname.startsWith("/api/") || pathname.startsWith("/hubs/")) {
      const body = method === "POST" || method === "PUT" ? await readBody(req) : undefined;
      const match = resolveApi(method, pathname, url.searchParams, body, datasets[activeMode]);
      if (!match) {
        const entry = `${method} ${pathname}${url.search}`;
        unhandled.push(entry);
        sendJson(res, 501, { error: "Unmocked API route", request: entry });
        return;
      }
      handled.add(`${method} ${pathname}`);
      sendJson(res, match[0], match[1]);
      return;
    }

    // Serve static files from ClientApp build/public, falling back to index.html for SPA routes.
    const safeRel = path.normalize(pathname).replace(/^(\.\.[/\\])+/, "");
    let filePath = path.join(buildDir, safeRel === "/" || safeRel === "\\" ? "index.html" : safeRel);
    if (!fs.existsSync(filePath) || fs.statSync(filePath).isDirectory()) {
      filePath = indexHtml;
    }
    const ext = path.extname(filePath).toLowerCase();
    res.writeHead(200, {
      "Content-Type": MIME[ext] ?? "application/octet-stream",
      "Cache-Control": "no-store",
    });
    fs.createReadStream(filePath).pipe(res);
  });

  await new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", resolve);
  });
  const { port } = server.address();

  return {
    baseUrl: `http://127.0.0.1:${port}`,
    setMode(mode) {
      if (!(mode in datasets)) throw new Error(`Unknown mock mode: ${mode}`);
      activeMode = mode;
    },
    getModeData() {
      return datasets[activeMode];
    },
    takeUnhandled() {
      return unhandled.splice(0, unhandled.length);
    },
    getHandledRoutes() {
      return Array.from(handled).sort();
    },
    close() {
      for (const stream of sseStreams.values()) {
        try {
          stream.end();
        } catch {}
      }
      sseStreams.clear();
      return new Promise((resolve) => server.close(() => resolve()));
    },
  };
}

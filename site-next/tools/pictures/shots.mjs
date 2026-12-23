// Declarative shot definitions for the released v5.15.1 WebApp.
// Pictures 1 (event-details-failed) and 4 (endpoints) include the full sidebar;
// all other desktop shots crop to the main content column while keeping the page title.
// Every shot produces desktop and true-scale 390px-readable phone cuts in dark and light themes.

import { PRIMARY_ENDPOINT_ID, PRIMARY_EVENT_ID } from "./mock-data.mjs";

const EVENT_ROUTE = `/Message/Index/${PRIMARY_ENDPOINT_ID}/${PRIMARY_EVENT_ID}/0`;

// Evaluated inside the browser to crop the main content column (excluding the
// sidebar and sticky topbar, keeping the page's own title, actions, and content).
function contentClip(opts) {
  const maxHeight = typeof opts === "number" ? opts : opts?.maxHeight ?? 800;
  const maxWidth = typeof opts === "object" && opts?.maxWidth ? opts.maxWidth : null;
  const aside = document.querySelector("aside");
  const header = document.querySelector("header");
  const x = aside ? Math.round(aside.getBoundingClientRect().right) : 0;
  const y = header ? Math.round(header.getBoundingClientRect().bottom) : 0;
  const availWidth = Math.max(320, window.innerWidth - x);
  const width = maxWidth ? Math.min(maxWidth, availWidth) : availWidth;
  const main = document.querySelector("main");
  const mainBottom = main ? Math.round(main.getBoundingClientRect().bottom) : window.innerHeight;
  const height = Math.min(maxHeight, Math.max(400, mainBottom - y));
  return { x, y, width, height };
}

// Crops the main content column horizontally to end cleanly at the right edge of
// the given 1-based table column (before the next column starts).
function tableColumnEdgeClip(opts) {
  const { colIndex, maxHeight = 640, padRight = 14 } = opts;
  const aside = document.querySelector("aside");
  const header = document.querySelector("header");
  const x = aside ? Math.round(aside.getBoundingClientRect().right) : 0;
  const y = header ? Math.round(header.getBoundingClientRect().bottom) : 0;
  const table = document.querySelector("main table");
  let right = window.innerWidth;
  if (table) {
    const ths = Array.from(table.querySelectorAll("thead th"));
    const nextTh = ths[colIndex];
    const targetTh = ths[colIndex - 1];
    if (nextTh) {
      right = Math.floor(nextTh.getBoundingClientRect().left) - 4;
    } else if (targetTh) {
      right = Math.ceil(targetTh.getBoundingClientRect().right) + padRight;
    }
  }
  const width = Math.max(320, right - x);
  const main = document.querySelector("main");
  const mainBottom = main ? Math.round(main.getBoundingClientRect().bottom) : window.innerHeight;
  const height = Math.min(maxHeight, Math.max(400, mainBottom - y));
  return { x, y, width, height };
}

// True-scale mobile slice of Metrics: captures title, range pill, the first two
// full KPI tiles (Total Messages + Failure Rate), and the Activity & failures chart
// cleanly ending in the gap before tile 3.
function metricsMobileClip(maxHeight) {
  const aside = document.querySelector("aside");
  const header = document.querySelector("header");
  const x = aside ? Math.round(aside.getBoundingClientRect().right) : 0;
  const y = header ? Math.round(header.getBoundingClientRect().bottom) : 0;
  const grid = document.querySelector("main .grid");
  let width = 480;
  if (grid && grid.children.length >= 2) {
    const secondTile = grid.children[1].getBoundingClientRect();
    width = Math.round(secondTile.right - x) + 6;
  }
  return { x, y, width, height: maxHeight ?? 625 };
}

// True-scale mobile slice of Flow: captures Event Types -> Subscribers (with the
// failing CrmAccountCreated -> ErpEndpoint and ErpStockReserved -> OrderProcessEndpoint
// routes) cleanly without slicing cards in half.
function flowMobileClip() {
  const svg = document.querySelector("main svg");
  const header = document.querySelector("header");
  const aside = document.querySelector("aside");
  const fallbackX = aside ? Math.round(aside.getBoundingClientRect().right) : 0;
  const fallbackY = header ? Math.round(header.getBoundingClientRect().bottom) : 0;
  if (!svg) return { x: fallbackX, y: fallbackY, width: 640, height: 640 };

  const svgRect = svg.getBoundingClientRect();
  // Find the Event Types column label and Subscribers column edge inside the spine SVG.
  const texts = Array.from(svg.querySelectorAll("text"));
  const evTypesHeading = texts.find((t) => (t.textContent || "").trim() === "EVENT TYPES");
  const x = evTypesHeading
    ? Math.max(fallbackX, Math.floor(evTypesHeading.getBoundingClientRect().left) - 108)
    : Math.round(svgRect.left + svgRect.width * 0.34);
  const right = Math.min(window.innerWidth, Math.ceil(svgRect.right) + 8);
  const y = Math.max(fallbackY, Math.floor(svgRect.top) - 44);
  const height = Math.min(680, Math.ceil(svgRect.bottom - y) + 12);
  return { x, y, width: Math.max(420, right - x), height };
}

export const SHOTS = [
  {
    id: "event-details-failed",
    mode: "incident",
    route: EVENT_ROUTE,
    desktop: { viewport: { width: 1360, height: 884 }, dpr: 1.5, collapsed: false },
    mobile: {
      viewport: { width: 454, height: 1100 },
      dpr: 2,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 736,
    },
    readyFn: () => {
      const text = document.body.innerText || "";
      return (
        text.includes("CrmAccountCreated") &&
        text.includes("CrmEndpoint → ErpEndpoint") &&
        text.toLowerCase().includes("why it failed") &&
        text.includes("2 later events are waiting behind it") &&
        text.includes("Northwind Traders") &&
        text.includes("account-1042")
      );
    },
    extractFailedFn: () => {
      const badge = document.querySelector('aside [aria-label*="unresolved failures"]');
      return badge ? Number.parseInt((badge.textContent || "").replace(/[^\d]/g, ""), 10) : null;
    },
    alt: "Event details for a failed CrmAccountCreated event from CrmEndpoint to ErpEndpoint on account-1042 (Northwind Traders), showing a 30 s ERP timeout, two waiting session updates, masked TaxId, queue and processing times, identifiers, and Skip, Resubmit with changes, and Resubmit buttons.",
    sentence:
      "A retryable handler failure blocks its session, showing the error, queue and processing times, identifiers, and Resubmit, Resubmit with changes, or Skip actions in the header.",
  },
  {
    id: "event-details-blocked",
    mode: "incident",
    route: EVENT_ROUTE,
    desktop: {
      viewport: { width: 1204, height: 900 },
      dpr: 1.5,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 540,
    },
    mobile: {
      viewport: { width: 540, height: 960 },
      dpr: 2,
      collapsed: true,
      clipFn: tableColumnEdgeClip,
      clipArg: { colIndex: 2, maxHeight: 580 },
    },
    readyFn: () => {
      const text = document.body.innerText || "";
      const buttons = Array.from(document.querySelectorAll('button, [role="tab"]'));
      const blockedTab = buttons.find((el) => (el.textContent || "").includes("Blocked"));
      return (
        text.includes("CrmAccountCreated") &&
        text.includes("2 later events are waiting behind it") &&
        Boolean(blockedTab && !blockedTab.disabled)
      );
    },
    actionFn: () => {
      const buttons = Array.from(document.querySelectorAll('button, [role="tab"]'));
      const blockedTab = buttons.find((el) => (el.textContent || "").includes("Blocked"));
      blockedTab?.click();
    },
    postReadyFn: () => {
      const text = document.body.innerText || "";
      return (
        text.includes("CrmAccountUpdated") &&
        text.includes("7a9c4e12-1042-4c8b-9f31-8b2d4e6f1a02")
      );
    },
    alt: "CrmAccountCreated event details with the Blocked tab open, listing the two deferred CrmAccountUpdated messages waiting in order behind the failure on session account-1042.",
    sentence:
      "Later updates for the same session stay deferred and visible in the Blocked tab until the failing message is resubmitted or skipped.",
  },
  {
    id: "failed-group-by-error",
    mode: "incident",
    route: "/Failed?view=error",
    desktop: {
      viewport: { width: 1204, height: 1300 },
      dpr: 1.5,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 1030,
    },
    mobile: {
      viewport: { width: 564, height: 1300 },
      dpr: 2,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 955,
    },
    readyFn: () => {
      const text = document.body.innerText || "";
      return (
        text.includes("TimeoutException") &&
        text.includes("HttpRequestException") &&
        text.includes("RoutingKeyRejectedException") &&
        document.querySelectorAll("svg").length > 2
      );
    },
    extractFailedFn: () => {
      const m = (document.body.innerText || "").match(/(\d+)\s+unresolved failures between/i);
      return m ? Number.parseInt(m[1], 10) : null;
    },
    alt: "Failed messages with the stacked failures-over-time histogram and Group by error table listing HttpRequestException on OrderProcessEndpoint, RoutingKeyRejectedException on UnroutedHubEndpoint, and TimeoutException on ErpEndpoint with Resubmit, Skip, and Report buttons.",
    sentence:
      "Unresolved failures across readable endpoints appear with a stacked failures-over-time chart and a Group by error view for bulk recovery or reporting.",
  },
  {
    id: "endpoints",
    mode: "incident",
    route: "/Endpoints",
    desktop: { viewport: { width: 1360, height: 860 }, dpr: 1.5, collapsed: false },
    mobile: {
      viewport: { width: 482, height: 960 },
      dpr: 2,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 580,
    },
    readyFn: () => {
      const text = document.body.innerText || "";
      return (
        text.includes("ErpEndpoint") &&
        text.includes("CrmEndpoint") &&
        text.includes("OrderProcessEndpoint") &&
        text.includes("UnroutedHubEndpoint") &&
        text.includes("Firing")
      );
    },
    extractFailedFn: () => {
      const rows = Array.from(document.querySelectorAll("main table tbody tr"));
      return rows.reduce((sum, tr) => {
        const cell = tr.querySelectorAll("td")[1];
        const n = cell ? Number.parseInt((cell.textContent || "").trim(), 10) : 0;
        return sum + (Number.isFinite(n) ? n : 0);
      }, 0);
    },
    alt: "Endpoints list with sidebar navigation showing CrmEndpoint and DataPlatformEndpoint healthy, ErpEndpoint with 1 failed, 2 deferred, and a Firing alert badge, OrderProcessEndpoint with 2 failed, and UnroutedHubEndpoint with 1 failed.",
    sentence:
      "The Endpoints overview tracks failed, deferred, and pending counts per endpoint alongside firing alert badges and subscription status.",
  },
  {
    id: "metrics",
    mode: "incident",
    route: "/Metrics",
    desktop: {
      viewport: { width: 1204, height: 1400 },
      dpr: 1.5,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 642,
    },
    mobile: {
      viewport: { width: 1204, height: 1200 },
      dpr: 2,
      collapsed: true,
      clipFn: metricsMobileClip,
      clipArg: 642,
    },
    readyFn: () => {
      const text = document.body.innerText || "";
      return (
        text.toLowerCase().includes("total messages") &&
        text.toLowerCase().includes("failure rate") &&
        text.toLowerCase().includes("avg latency") &&
        !text.includes("Updating")
      );
    },
    extractFailedFn: () => {
      const m = (document.body.innerText || "").match(/[\d,]+\s+handled\s+·\s+([\d,]+)\s+failed/i);
      return m ? Number.parseInt(m[1].replace(/,/g, ""), 10) : null;
    },
    alt: "Metrics dashboard showing 2,009 total messages, 0.20% failure rate, average and 30.5 s maximum processing latency, 2 outlier routes, and the 24-hour Activity and failures chart.",
    sentence:
      "Metrics reports throughput, failure rate, queue and processing latency by route, and event volume over time.",
  },
  {
    id: "access-control",
    mode: "incident",
    route: "/AccessControl",
    desktop: {
      viewport: { width: 1204, height: 1000 },
      dpr: 1.5,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 740,
    },
    mobile: {
      viewport: { width: 484, height: 1250 },
      dpr: 2,
      collapsed: true,
      clipFn: tableColumnEdgeClip,
      clipArg: { colIndex: 3, maxHeight: 836 },
    },
    readyFn: () => {
      const text = document.body.innerText || "";
      return (
        text.includes("Access Control") &&
        text.includes("PII Reader") &&
        text.includes("adele.vance@example.com") &&
        text.includes("agent:failure-triage")
      );
    },
    alt: "Access Control for site-wide roles listing Owner, Contributor (including agent:failure-triage), Reader, and the separate PII Reader grant held by adele.vance@example.com, with endpoint scope chips above.",
    sentence:
      "Access Control manages Reader, Contributor, and Owner roles site-wide or per endpoint, with PII Reader granted separately to reveal masked fields.",
  },
  {
    id: "monitor",
    mode: "incident",
    route: "/Monitor",
    desktop: { viewport: { width: 1440, height: 780 }, dpr: 1.5, collapsed: false },
    mobile: {
      viewport: { width: 420, height: 1100 },
      dpr: 2,
      collapsed: true,
      clipFn: () => ({ x: 0, y: 0, width: 420, height: 595 }),
    },
    readyFn: () => {
      const text = document.body.innerText || "";
      return (
        text.includes("Live monitor") &&
        text.includes("HEALTHY") &&
        text.includes("ErpEndpoint") &&
        text.includes("UnroutedHubEndpoint") &&
        !text.includes("Loading")
      );
    },
    extractFailedFn: () => {
      const m = (document.body.innerText || "").match(/UNRESOLVED FAILURES\s+(\d+)/i);
      return m ? Number.parseInt(m[1], 10) : null;
    },
    alt: "Fullscreen Live Monitor wallboard showing 2 of 5 endpoints healthy, 4 unresolved failures, 3 blocked sessions, 1 firing rule, 2 deferred backlog, last-hour and 3-day charts, and the failing-first endpoint table with ACK status.",
    sentence:
      "The Live Monitor wallboard displays fleet health, unresolved failures, blocked sessions, firing alerts, throughput charts, and shared acknowledgements.",
  },
  {
    id: "flow",
    mode: "incident",
    route: "/Flow",
    desktop: {
      viewport: { width: 1204, height: 1300 },
      dpr: 1.5,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 875,
    },
    mobile: {
      viewport: { width: 1160, height: 1200 },
      dpr: 2,
      collapsed: true,
      clipFn: flowMobileClip,
    },
    readyFn: () => {
      const text = document.body.innerText || "";
      return (
        text.includes("Live message feed") &&
        text.includes("Live") &&
        !text.includes("Degraded") &&
        !text.includes("Connecting") &&
        text.includes("CrmAccountCreated") &&
        text.includes("IssueOrderInvoice") &&
        text.includes("OrderProcessEndpoint")
      );
    },
    alt: "Live Flow event-type spine mapping publishers (CrmEndpoint, ErpEndpoint, OrderProcessEndpoint) through event types to subscribers, flagging failures on ErpEndpoint, OrderProcessEndpoint, and UnroutedHubEndpoint.",
    sentence:
      "The Flow view maps live traffic from publishers through event types to subscribers alongside the recent message feed.",
  },
  {
    id: "event-details-recovered",
    mode: "recovered",
    route: EVENT_ROUTE,
    desktop: {
      viewport: { width: 1204, height: 1000 },
      dpr: 1.5,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 540,
    },
    mobile: {
      viewport: { width: 570, height: 960 },
      dpr: 2,
      collapsed: true,
      clipFn: tableColumnEdgeClip,
      clipArg: { colIndex: 3, maxHeight: 535 },
    },
    readyFn: () => {
      const text = document.body.innerText || "";
      const buttons = Array.from(document.querySelectorAll('button, [role="tab"]'));
      const auditTab = buttons.find((el) => (el.textContent || "").trim() === "Audit");
      return (
        text.includes("CrmAccountCreated") &&
        text.includes("Completed") &&
        Boolean(auditTab && !auditTab.disabled)
      );
    },
    actionFn: () => {
      const buttons = Array.from(document.querySelectorAll('button, [role="tab"]'));
      const auditTab = buttons.find((el) => (el.textContent || "").trim() === "Audit");
      auditTab?.click();
    },
    postReadyFn: () => {
      const text = document.body.innerText || "";
      return (
        text.includes("resubmit") &&
        text.includes("Alex Wilber") &&
        text.includes("ERP connection pool recovered")
      );
    },
    alt: "Recovered CrmAccountCreated event marked Completed with the Audit tab open, showing the comment and resubmit audit entries recorded by Alex Wilber with timestamps and metadata.",
    sentence:
      "After resubmission succeeds, the event shows Completed and its Audit tab records the operator comment and resubmit action with timestamps.",
  },
];

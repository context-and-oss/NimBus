// Declarative shot definitions for the released v5.15.1 WebApp.
// Pictures 1 (event-details-failed) and 4 (endpoints) include the full sidebar;
// all other desktop shots crop to the main content column while keeping the page title.
// Every shot produces desktop and 390px-readable mobile cuts in dark and light themes.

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
      viewport: { width: 520, height: 960 },
      dpr: 2,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 560,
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
        text.includes("ValidationException") &&
        document.querySelectorAll("svg").length > 2
      );
    },
    alt: "Failed messages with the stacked failures-over-time histogram and Group by error table listing HttpRequestException on OrderProcessEndpoint, TimeoutException on ErpEndpoint, and ValidationException on PartnerPortalEndpoint with Resubmit, Skip, and Report buttons.",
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
        text.includes("Firing")
      );
    },
    alt: "Endpoints list with sidebar navigation showing CrmEndpoint and DataPlatformEndpoint healthy, ErpEndpoint with 1 failed, 2 deferred, and a Firing alert badge, OrderProcessEndpoint with 2 failed, and PartnerPortalEndpoint with 1 failed.",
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
      viewport: { width: 694, height: 1200 },
      dpr: 2,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 696,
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
    alt: "Metrics dashboard showing 1,733 total messages, 0.23% failure rate, 276 ms average latency, 30.5 s maximum processing latency, 2 outlier routes, and the 24-hour Activity and failures chart.",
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
      viewport: { width: 544, height: 1250 },
      dpr: 2,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 880,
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
        !text.includes("Loading")
      );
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
      clipArg: 785,
    },
    mobile: {
      viewport: { width: 1024, height: 1200 },
      dpr: 2,
      collapsed: true,
      clipFn: contentClip,
      clipArg: { maxHeight: 785, maxWidth: 645 },
    },
    readyFn: () => {
      const text = document.body.innerText || "";
      return (
        text.includes("Live message feed") &&
        text.includes("CrmAccountCreated") &&
        text.includes("ErpEndpoint")
      );
    },
    alt: "Flow event-type spine mapping publishers (CrmEndpoint, ErpEndpoint, PartnerPortalEndpoint) through event types to subscribers, flagging failures on ErpEndpoint and OrderProcessEndpoint.",
    sentence:
      "The Flow view maps traffic from publishers through event types to subscribers alongside the recent message feed.",
  },
  {
    id: "event-details-recovered",
    mode: "recovered",
    route: EVENT_ROUTE,
    desktop: {
      viewport: { width: 1204, height: 1200 },
      dpr: 1.5,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 870,
    },
    mobile: {
      viewport: { width: 544, height: 1400 },
      dpr: 2,
      collapsed: true,
      clipFn: contentClip,
      clipArg: 995,
    },
    readyFn: () => {
      const text = document.body.innerText || "";
      const buttons = Array.from(document.querySelectorAll('button, [role="tab"]'));
      const flowTab = buttons.find((el) => (el.textContent || "").trim().startsWith("Flow"));
      return (
        text.includes("CrmAccountCreated") &&
        text.includes("Completed") &&
        Boolean(flowTab && !flowTab.disabled)
      );
    },
    actionFn: () => {
      const buttons = Array.from(document.querySelectorAll('button, [role="tab"]'));
      const flowTab = buttons.find((el) => (el.textContent || "").trim().startsWith("Flow"));
      flowTab?.click();
    },
    postReadyFn: () => {
      const text = document.body.innerText || "";
      return (
        text.includes("Resubmission") &&
        text.includes("Alex Wilber") &&
        text.includes("ERP connection pool recovered")
      );
    },
    alt: "Recovered CrmAccountCreated event marked Completed with its chronological Flow timeline showing the initial request, timeout error, operator comment and resubmit audit by Alex Wilber, resubmission request, and completion.",
    sentence:
      "After resubmission succeeds, the event shows Completed and its Flow timeline preserves the original error, operator comment, resubmission, and completion.",
  },
];

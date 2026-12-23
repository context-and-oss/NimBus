// Declarative shot definitions for the real v5.15.1 WebApp served by PictureHost.
// Every shot renders at deviceScaleFactor=2 (phone cuts: 390 CSS px = 780 real px).
// Pictures 1 and 4 keep the desktop sidebar; Endpoints cuts above the footer line.
// Flow omits a phone cut; Metrics mobile cuts to the Activity & failures chart card alone.

function contentClip(opts) {
  const maxHeight = typeof opts === "number" ? opts : opts?.maxHeight ?? 800;
  const fixedWidth = typeof opts === "object" ? opts?.width : null;
  const xOffset = typeof opts === "object" ? opts?.xOffset ?? 0 : 0;
  const aside = document.querySelector("aside");
  const header = document.querySelector("header");
  const x = (aside ? Math.round(aside.getBoundingClientRect().right) : 0) + xOffset;
  const y = header ? Math.round(header.getBoundingClientRect().bottom) : 0;
  const width = fixedWidth ?? Math.max(320, window.innerWidth - x);
  const main = document.querySelector("main");
  const mainBottom = main ? Math.round(main.getBoundingClientRect().bottom) : window.innerHeight;
  return { x, y, width, height: Math.min(maxHeight, Math.max(400, mainBottom - y)) };
}

function aboveFooterClip(fallbackHeight) {
  const footer = document.querySelector("footer");
  const top = footer ? Math.floor(footer.getBoundingClientRect().top) - 2 : fallbackHeight;
  return { x: 0, y: 0, width: window.innerWidth, height: Math.min(window.innerHeight, Math.max(400, top)) };
}

function metricsActivityCardClip() {
  const aside = document.querySelector("aside");
  const x = aside ? Math.round(aside.getBoundingClientRect().right) : 0;
  const cards = Array.from(document.querySelectorAll("main > div, main section, main div"));
  const card = cards.find((el) => {
    const r = el.getBoundingClientRect();
    return r.width >= 300 && r.width <= 420 && r.height >= 260 && r.height <= 600
      && (el.textContent || "").includes("Activity & failures") && el.querySelector("svg");
  });
  if (!card) return { x, y: 300, width: 390, height: 420 };
  const r = card.getBoundingClientRect();
  return { x, y: Math.max(0, Math.floor(r.top) - 10), width: 390, height: Math.ceil(r.height) + 20 };
}

const mobile390 = (viewportHeight, maxHeight, opts = {}) => ({
  viewport: { width: opts.viewportWidth ?? 454, height: viewportHeight },
  dpr: 2,
  collapsed: true,
  clipFn: contentClip,
  clipArg: { width: 390, maxHeight, xOffset: opts.xOffset ?? 0 },
});

const sidebarFailedBadge = () => {
  const badge = document.querySelector('aside [aria-label*="unresolved failures"]');
  return badge ? Number.parseInt((badge.textContent || "").replace(/[^\d]/g, ""), 10) : null;
};

export function buildShots({ primaryEventId }) {
  const eventRoute = `/Message/Index/ErpEndpoint/${primaryEventId}/0`;
  return [
    {
      id: "event-details-failed",
      mode: "incident",
      route: eventRoute,
      desktop: { viewport: { width: 1360, height: 884 }, dpr: 2, collapsed: false },
      mobile: mobile390(1250, 1080),
      readyFn: () => {
        const t = document.body.innerText || "";
        return t.includes("CrmAccountCreated") && t.includes("CrmEndpoint → ErpEndpoint")
          && t.includes("ERP pricing service did not respond within 30s")
          && t.includes("2 later events are waiting behind it")
          && t.includes("Northwind Traders") && t.includes("******5678") && t.includes("$piiMasked");
      },
      extractFailedFn: sidebarFailedBadge,
      alt: "Event details with sidebar navigation for a failed CrmAccountCreated event from CrmEndpoint to ErpEndpoint for Northwind Traders, showing the 30 s ERP pricing timeout, two waiting session updates, masked TaxId with $piiMasked, queue and processing times, routing and GUID identifiers, and Skip, Resubmit with changes, and Resubmit actions.",
      mobileAlt: "Mobile view of the failed CrmAccountCreated event for Northwind Traders on ErpEndpoint, showing the Failed status, Skip, Resubmit with changes, and Resubmit buttons, the 30 s ERP pricing timeout, the banner noting two waiting session events, and the masked JSON payload with TaxId ******5678 and $piiMasked.",
      sentence: "A retryable handler failure blocks its session, showing the error, queue and processing times, identifiers, and Resubmit, Resubmit with changes, or Skip actions in the header.",
    },
    {
      id: "event-details-blocked",
      mode: "incident",
      route: eventRoute,
      desktop: { viewport: { width: 1204, height: 900 }, dpr: 2, collapsed: true, clipFn: contentClip, clipArg: 540 },
      mobile: mobile390(960, 560),
      readyFn: () => {
        const t = document.body.innerText || "";
        const tab = Array.from(document.querySelectorAll('button, [role="tab"]')).find((el) => (el.textContent || "").includes("Blocked"));
        return t.includes("CrmAccountCreated") && t.includes("2 later events are waiting behind it") && Boolean(tab && !tab.disabled);
      },
      actionFn: () => {
        Array.from(document.querySelectorAll('button, [role="tab"]')).find((el) => (el.textContent || "").includes("Blocked"))?.click();
      },
      postReadyFn: () => {
        const rows = document.querySelectorAll("main table tbody tr");
        if (rows.length < 2 || !(document.body.innerText || "").includes("CrmAccountUpdated")) return false;
        // On 390px mobile, scroll the Blocked table wrapper to the right so Event Type and Added show complete columns.
        if (window.innerWidth <= 500) {
          let el = document.querySelector("main table")?.parentElement;
          while (el && el.scrollWidth <= el.clientWidth) el = el.parentElement;
          if (el) el.scrollLeft = el.scrollWidth;
        }
        return true;
      },
      extractFailedFn: sidebarFailedBadge,
      alt: "CrmAccountCreated event details with the Blocked tab open, listing the two deferred CrmAccountUpdated messages waiting in order behind the failure on Northwind Traders' session.",
      mobileAlt: "Mobile view of the CrmAccountCreated Blocked tab showing the header actions and the two deferred CrmAccountUpdated rows with their timestamps.",
      sentence: "Later messages for the same session are deferred and listed in the Blocked tab until the blocking failure is resubmitted or skipped.",
    },
    {
      id: "failed-group-by-error",
      mode: "incident",
      route: "/Failed?view=error",
      desktop: { viewport: { width: 1204, height: 1300 }, dpr: 2, collapsed: true, clipFn: contentClip, clipArg: 980 },
      mobile: mobile390(1300, 860),
      readyFn: () => {
        const t = document.body.innerText || "";
        return t.includes("has no workflow") && t.includes("ERP pricing service did not respond within 30s")
          && t.includes("routing key 'JP'") && document.querySelectorAll("main svg rect").length >= 3;
      },
      extractFailedFn: () => {
        const m = (document.body.innerText || "").match(/(\d+)\s+unresolved failures between/i);
        return m ? Number.parseInt(m[1], 10) : null;
      },
      alt: "Failed messages with the stacked failures-over-time histogram (3 failed, 1 dead-lettered across 3 endpoints) and Group by error table listing the OrderProcessEndpoint workflow failures, the ErpEndpoint pricing timeout, and the UnroutedHubEndpoint JP routing-key rejection with Resubmit, Skip, and Report buttons.",
      mobileAlt: "Mobile view of Failed messages showing the filter bar, 4 unresolved failures over the last 24 hours, and the failures-over-time histogram with range brush.",
      sentence: "Unresolved failures across readable endpoints appear with a stacked failures-over-time chart and a Group by error view for bulk recovery or reporting.",
    },
    {
      id: "endpoints",
      mode: "incident",
      route: "/Endpoints",
      desktop: { viewport: { width: 1360, height: 880 }, dpr: 2, collapsed: false, clipFn: aboveFooterClip, clipArg: 810 },
      mobile: mobile390(1000, 640, { viewportWidth: 494, xOffset: 10 }),
      readyFn: () => {
        const t = document.body.innerText || "";
        return t.includes("ErpEndpoint") && t.includes("OrderProcessEndpoint")
          && t.includes("UnroutedHubEndpoint") && t.includes("NordicHubEndpoint") && t.includes("Firing");
      },
      extractFailedFn: sidebarFailedBadge,
      alt: "Endpoints list with sidebar navigation showing all eight CrmErpDemo endpoints, with ErpEndpoint reporting 1 failed, 2 deferred, and a Firing alert badge, OrderProcessEndpoint reporting 2 failed, and UnroutedHubEndpoint reporting 1 dead-lettered.",
      mobileAlt: "Mobile view of the Endpoints table listing all eight CrmErpDemo endpoints with their Failed and Deferred counts and the Firing alert badge on ErpEndpoint.",
      sentence: "The Endpoints overview tracks failed, dead-lettered, deferred, and pending counts per endpoint alongside firing alert badges and subscription status.",
    },
    {
      id: "metrics",
      mode: "incident",
      route: "/Metrics",
      desktop: { viewport: { width: 1204, height: 1400 }, dpr: 2, collapsed: true, clipFn: contentClip, clipArg: 642 },
      mobile: { viewport: { width: 454, height: 1200 }, dpr: 2, collapsed: true, clipFn: metricsActivityCardClip },
      readyFn: () => {
        const t = (document.body.innerText || "").toLowerCase();
        return t.includes("total messages") && t.includes("failure rate") && t.includes("avg latency")
          && !t.includes("updating") && document.querySelectorAll("main svg path.recharts-rectangle, main svg rect").length >= 10;
      },
      extractFailedFn: () => {
        const m = (document.body.innerText || "").match(/[\d,]+\s+handled\s+·\s+([\d,]+)\s+failed/i);
        return m ? Number.parseInt(m[1].replace(/,/g, ""), 10) : null;
      },
      alt: "Metrics dashboard showing 24-hour message volume, failure rate, average and maximum processing latency, outlier route count, and the Activity and failures chart computed by the server.",
      mobileAlt: "Mobile view of the Metrics Activity and failures card showing 24-hour published, handled, and failed volume by hour.",
      sentence: "Metrics reports throughput, failure rate, queue and processing latency by route, and event volume over time.",
    },
    {
      id: "access-control",
      mode: "incident",
      route: "/AccessControl",
      desktop: { viewport: { width: 1204, height: 1000 }, dpr: 2, collapsed: true, clipFn: contentClip, clipArg: 740 },
      mobile: mobile390(1200, 840),
      readyFn: () => {
        const t = document.body.innerText || "";
        return t.includes("Access Control") && t.includes("PII Reader")
          && t.includes("adele.vance@example.com") && t.includes("agent:failure-triage");
      },
      extractFailedFn: sidebarFailedBadge,
      alt: "Access Control for site-wide roles listing Reader, Contributor (including agent:failure-triage), Owner, and the separate PII Reader grant held by adele.vance@example.com, with endpoint scope chips above.",
      mobileAlt: "Mobile view of Access Control showing the scope chips, current user summary (site owner, no PII access), and all six site-wide role grants including PII Reader.",
      sentence: "Access Control manages Reader, Contributor, and Owner roles site-wide or per endpoint, with PII Reader granted separately to reveal masked fields.",
    },
    {
      id: "monitor",
      mode: "incident",
      route: "/Monitor",
      desktop: { viewport: { width: 1440, height: 820 }, dpr: 2, collapsed: false },
      mobile: { viewport: { width: 390, height: 1200 }, dpr: 2, collapsed: true, clipFn: () => ({ x: 0, y: 0, width: 390, height: 812 }) },
      readyFn: () => {
        const t = document.body.innerText || "";
        return t.includes("Live monitor") && t.includes("HEALTHY") && t.includes("ErpEndpoint")
          && t.includes("UnroutedHubEndpoint") && t.includes("ACK") && !t.includes("Loading")
          && document.querySelectorAll("svg path, svg rect").length >= 12;
      },
      extractFailedFn: () => {
        const m = (document.body.innerText || "").match(/UNRESOLVED FAILURES\s+(\d+)/i);
        return m ? Number.parseInt(m[1], 10) : null;
      },
      alt: "Fullscreen Live Monitor wallboard showing fleet health across all eight endpoints, 4 unresolved failures, 4 blocked sessions, 1 endpoint with a firing rule, 2 deferred messages, live throughput, last-hour and 3-day charts, and the failing-first endpoint table with ACK status.",
      mobileAlt: "Mobile view of the Live Monitor wallboard showing fleet health, 4 unresolved failures, 4 blocked sessions, 1 firing rule, 2 deferred backlog, live throughput, handle time, and the full last-hour per-minute chart.",
      sentence: "The Live Monitor wallboard displays fleet health, unresolved failures, blocked sessions, endpoints with firing rules, throughput charts, and shared acknowledgements.",
    },
    {
      id: "flow",
      mode: "incident",
      route: "/Flow",
      desktop: { viewport: { width: 1204, height: 1300 }, dpr: 2, collapsed: true, clipFn: contentClip, clipArg: 970 },
      mobile: null,
      mobileNote: "Omitted on narrow screens: the multi-column Flow spine needs horizontal space; pages fall back to another view on mobile.",
      readyFn: () => {
        const t = document.body.innerText || "";
        const liveBadge = Array.from(document.querySelectorAll("main span")).some(
          (el) => (el.textContent || "").trim() === "Live" && Boolean(el.querySelector(".bg-emerald-500")),
        );
        return liveBadge && document.querySelectorAll("main svg path").length >= 8
          && t.includes("CrmAccountCreated") && t.includes("IssueOrderInvoice") && t.includes("OrderProcessEndpoint");
      },
      extractFailedFn: sidebarFailedBadge,
      alt: "Live Flow event-type spine with a connected Live badge mapping publishers through event types to all eight subscribers across the last hour, highlighting the failing ErpEndpoint and OrderProcessEndpoint nodes.",
      mobileAlt: null,
      sentence: "The Flow view maps live traffic from publishers through event types to subscribers alongside the recent message feed.",
    },
    {
      id: "event-details-recovered",
      mode: "recovered",
      route: eventRoute,
      desktop: { viewport: { width: 1204, height: 1120 }, dpr: 2, collapsed: true, clipFn: contentClip, clipArg: 850 },
      mobile: mobile390(1200, 820),
      readyFn: () => {
        const t = document.body.innerText || "";
        const tab = Array.from(document.querySelectorAll('button, [role="tab"]')).find((el) => (el.textContent || "").trim().startsWith("Flow"));
        return t.includes("CrmAccountCreated") && t.includes("Completed") && Boolean(tab && !tab.disabled);
      },
      actionFn: () => {
        if (window.innerWidth > 500) {
          Array.from(document.querySelectorAll('button, [role="tab"]')).find((el) => (el.textContent || "").trim().startsWith("Flow"))?.click();
        }
      },
      postReadyFn: () => {
        const t = document.body.innerText || "";
        return window.innerWidth > 500
          ? t.includes("Event Request") && t.includes("Error") && t.includes("Resubmission") && t.includes("Completed")
          : t.includes("Completed") && t.includes("Northwind Traders") && t.includes("TIMING");
      },
      extractFailedFn: sidebarFailedBadge,
      alt: "Recovered CrmAccountCreated event marked Completed with Blocked 0 and the Flow tab open, tracing the original Event Request, the ERP timeout Error, Alex Wilber's Resubmit, the Resubmission, and the final Completed response.",
      mobileAlt: "Mobile view of the recovered CrmAccountCreated event marked Completed with Flow 5, Blocked 0, the masked JSON payload, and the green Completed timing card.",
      sentence: "After resubmission succeeds, the event settles as Completed with Blocked at zero and its Flow timeline records the request, error, resubmission, and completion while Metrics retains the earlier failure.",
    },
  ];
}

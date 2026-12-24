// Pure per-session flow state machine + DOM renderer for site-next/index.html.
// Usable directly in Node (CommonJS) for browserless state-machine tests and as a
// deferred plain script in the browser.
(function (root) {
  "use strict";

  const FEATURED_ACCOUNT_ID = 1042;
  const GATE_FRAC = 0.8;
  const COMPLETED_HOLD_MS = 1000;
  const COMPLETED_FADE_MS = 350;
  const COMPLETED_TOTAL_MS = COMPLETED_HOLD_MS + COMPLETED_FADE_MS;
  const MAX_DEFERRED = 3;
  const POST_FAIL_ARRIVAL_MS = 1800;
  const REPLAY_STEP_MS = 500;
  const INTERNAL_MAX_DT_MS = 100;

  const ACCOUNTS = [
    { id: 1041, label: "Account 1041", name: "Contoso", desktopOnly: true },
    { id: 1042, label: "Account 1042", name: "Northwind", desktopOnly: false },
    { id: 1043, label: "Account 1043", name: "Fabrikam", desktopOnly: false },
    { id: 1044, label: "Account 1044", name: "Proseware", desktopOnly: false },
    { id: 1045, label: "Account 1045", name: "Tailspin", desktopOnly: true },
    { id: 1046, label: "Account 1046", name: "Litware", desktopOnly: true },
    { id: 1047, label: "Account 1047", name: "Woodgrove", desktopOnly: true },
  ];

  // Staggered starts and speeds ensure another visible lane crosses the gate
  // within ~1-2 s while Account 1042 is blocked (both desktop and phone).
  const LANE_CONFIG = {
    1041: {
      speed: 0.128,
      startsDesktop: [0.06, 0.40, 0.72],
      startsPhone: [0.10, 0.56],
      events: [
        ["Update billing", "Billing"],
        ["Sync invoice", "Invoice"],
        ["Update contact", "Contact"],
        ["Sync credit", "Credit"],
      ],
    },
    1042: {
      speed: 0.132,
      startsDesktop: [0.12, 0.50],
      startsPhone: [0.12, 0.52],
      events: [
        ["Create customer", "Create"],
        ["Update name", "Name"],
        ["Update tax ID", "Tax ID"],
        ["Update address", "Address"],
        ["Sync credit", "Credit"],
      ],
    },
    1043: {
      speed: 0.145,
      startsDesktop: [0.08, 0.40, 0.68],
      startsPhone: [0.12, 0.58],
      events: [
        ["Create customer", "Create"],
        ["Update name", "Name"],
        ["Update address", "Address"],
        ["Sync credit", "Credit"],
      ],
    },
    1044: {
      speed: 0.135,
      startsDesktop: [0.16, 0.48, 0.75],
      startsPhone: [0.28, 0.71],
      events: [
        ["Update address", "Address"],
        ["Update tax ID", "Tax ID"],
        ["Sync invoice", "Invoice"],
        ["Update contact", "Contact"],
      ],
    },
    1045: {
      speed: 0.13,
      startsDesktop: [0.04, 0.34, 0.64],
      startsPhone: [0.12, 0.56],
      events: [
        ["Update billing", "Billing"],
        ["Sync credit", "Credit"],
        ["Sync invoice", "Invoice"],
        ["Update address", "Address"],
      ],
    },
    1046: {
      speed: 0.12,
      startsDesktop: [0.12, 0.44, 0.74],
      startsPhone: [0.10, 0.52],
      events: [
        ["Update address", "Address"],
        ["Update contact", "Contact"],
        ["Sync invoice", "Invoice"],
        ["Sync credit", "Credit"],
      ],
    },
    1047: {
      speed: 0.134,
      startsDesktop: [0.10, 0.38, 0.66],
      startsPhone: [0.12, 0.56],
      events: [
        ["Sync credit", "Credit"],
        ["Sync invoice", "Invoice"],
        ["Update billing", "Billing"],
        ["Update contact", "Contact"],
      ],
    },
  };

  const INCIDENT_INITIAL = [
    { full: "Create customer", short: "Create" },
    { full: "Update name", short: "Name" },
    { full: "Update tax ID", short: "Tax ID" },
  ];

  const INCIDENT_ARRIVALS = [
    { full: "Update address", short: "Address" },
    { full: "Sync credit", short: "Credit" },
  ];

  const ANNOUNCEMENTS = {
    initial: "Each account's session keeps its messages in order.",
    reset: "Simulation reset: all accounts are moving in session order again.",
    failed:
      "Account 1042 failed (ERP timeout); later updates wait in order while other accounts can keep moving.",
    replaying:
      "The ERP is answering again; 01 Create customer is resubmitted and waiting updates replay in order.",
    recovered:
      "The ERP answered again: 01 Create customer succeeded and waiting updates completed in order.",
  };

  function nextLaneEvent(laneId, emittedIndex) {
    const events = LANE_CONFIG[laneId].events;
    return events[emittedIndex % events.length];
  }

  function createLane(id, isPhone, idCounter) {
    const starts = isPhone ? LANE_CONFIG[id].startsPhone : LANE_CONFIG[id].startsDesktop;
    // Earlier message IDs start closer to the ERP gate so FIFO order holds from frame 0.
    const sortedDesc = [...starts].sort((a, b) => b - a);
    let emitted = 0;
    const messages = sortedDesc.map((progress) => {
      const [full, short] = nextLaneEvent(id, emitted++);
      return {
        id: idCounter.next++,
        seq: null,
        full,
        short,
        status: "moving",
        progress,
        completedAgeMs: 0,
      };
    });
    return {
      id,
      emitted,
      completedCount: 0,
      completedIds: [],
      messages,
    };
  }

  function cloneLanes(lanes) {
    const copy = {};
    for (const account of ACCOUNTS) {
      const lane = lanes[account.id];
      copy[account.id] = {
        id: lane.id,
        emitted: lane.emitted,
        completedCount: lane.completedCount,
        completedIds: lane.completedIds.slice(),
        messages: lane.messages.map((m) => ({ ...m })),
      };
    }
    return copy;
  }

  function cloneIncident(incident) {
    if (!incident) return null;
    return {
      queue: incident.queue.map((m) => ({ ...m })),
      nextSeq: incident.nextSeq,
      arrivalElapsedMs: incident.arrivalElapsedMs,
      replayElapsedMs: incident.replayElapsedMs,
      replayIndex: incident.replayIndex,
    };
  }

  function createInitialState(options = {}) {
    const reducedMotion = Boolean(options.reducedMotion);
    const isPhone = Boolean(options.isPhone);
    const paused = Boolean(options.paused);
    const idCounter = { next: options.startMsgId || 1 };
    const lanes = {};
    for (const account of ACCOUNTS) {
      lanes[account.id] = createLane(account.id, isPhone, idCounter);
    }
    return {
      phase: "running",
      paused,
      reducedMotion,
      isPhone,
      lanes,
      incident: null,
      announcement: ANNOUNCEMENTS.initial,
      announcementSeq: 0,
      nextMsgId: idCounter.next,
    };
  }

  function controls(state) {
    return {
      failEnabled: state.phase === "running" || state.phase === "recovered",
      resubmitEnabled: state.phase === "failed",
      resetEnabled: state.phase !== "running",
    };
  }

  function fail(state) {
    if (state.phase !== "running" && state.phase !== "recovered") {
      return state;
    }
    const lanes = cloneLanes(state.lanes);
    let nextMsgId = state.nextMsgId;
    const queue = INCIDENT_INITIAL.map((item, idx) => ({
      id: nextMsgId++,
      seq: String(idx + 1).padStart(2, "0"),
      full: item.full,
      short: item.short,
      status: idx === 0 ? "failed" : "deferred",
      progress: 0,
      completedAgeMs: 0,
    }));
    lanes[FEATURED_ACCOUNT_ID].messages = [];

    return {
      ...state,
      phase: "failed",
      lanes,
      incident: {
        queue,
        nextSeq: queue.length + 1,
        arrivalElapsedMs: 0,
        replayElapsedMs: 0,
        replayIndex: 0,
      },
      announcement: ANNOUNCEMENTS.failed,
      announcementSeq: state.announcementSeq + 1,
      nextMsgId,
    };
  }

  function completeRemainingIncident(lanes, incident) {
    const featured = lanes[FEATURED_ACCOUNT_ID];
    for (let i = incident.replayIndex; i < incident.queue.length; i++) {
      const msg = incident.queue[i];
      if (msg.status !== "completed") {
        msg.status = "completed";
        featured.completedCount += 1;
        featured.completedIds.push(msg.id);
      }
    }
    incident.replayIndex = incident.queue.length;
  }

  function resubmit(state) {
    if (state.phase !== "failed" || !state.incident) {
      return state;
    }
    const lanes = cloneLanes(state.lanes);
    const incident = cloneIncident(state.incident);

    if (state.reducedMotion) {
      completeRemainingIncident(lanes, incident);
      return {
        ...state,
        phase: "recovered",
        lanes,
        incident,
        announcement: ANNOUNCEMENTS.recovered,
        announcementSeq: state.announcementSeq + 1,
      };
    }

    incident.replayIndex = 0;
    incident.replayElapsedMs = 0;
    incident.queue[0].status = "moving";

    return {
      ...state,
      phase: "replaying",
      lanes,
      incident,
      announcement: ANNOUNCEMENTS.replaying,
      announcementSeq: state.announcementSeq + 1,
    };
  }

  function reset(state) {
    if (state.phase === "running") {
      return state;
    }
    const fresh = createInitialState({
      reducedMotion: state.reducedMotion,
      isPhone: state.isPhone,
      paused: state.paused,
      startMsgId: state.nextMsgId,
    });
    return {
      ...fresh,
      announcement: ANNOUNCEMENTS.reset,
      announcementSeq: state.announcementSeq + 1,
    };
  }

  function setPaused(state, paused) {
    const nextPaused = Boolean(paused);
    if (nextPaused === state.paused) return state;
    return { ...state, paused: nextPaused };
  }

  function setReducedMotion(state, reducedMotion) {
    const nextReduced = Boolean(reducedMotion);
    if (nextReduced === state.reducedMotion) return state;
    if (nextReduced && state.phase === "replaying" && state.incident) {
      const lanes = cloneLanes(state.lanes);
      const incident = cloneIncident(state.incident);
      completeRemainingIncident(lanes, incident);
      return {
        ...state,
        reducedMotion: true,
        phase: "recovered",
        lanes,
        incident,
        announcement: ANNOUNCEMENTS.recovered,
        announcementSeq: state.announcementSeq + 1,
      };
    }
    return { ...state, reducedMotion: nextReduced };
  }

  function setViewport(state, options = {}) {
    const nextPhone = Boolean(options.isPhone);
    if (nextPhone === state.isPhone) return state;
    const lanes = cloneLanes(state.lanes);
    const idCounter = { next: state.nextMsgId };
    for (const account of ACCOUNTS) {
      if (account.id === FEATURED_ACCOUNT_ID && state.phase !== "running") continue;
      const oldLane = lanes[account.id];
      const rebuilt = createLane(account.id, nextPhone, idCounter);
      rebuilt.completedCount = oldLane.completedCount;
      rebuilt.completedIds = oldLane.completedIds;
      lanes[account.id] = rebuilt;
    }
    return {
      ...state,
      isPhone: nextPhone,
      lanes,
      nextMsgId: idCounter.next,
    };
  }

  function stepOnce(state, dtMs) {
    const lanes = cloneLanes(state.lanes);
    const incident = cloneIncident(state.incident);
    let phase = state.phase;
    let announcement = state.announcement;
    let announcementSeq = state.announcementSeq;
    let nextMsgId = state.nextMsgId;
    const dtSec = dtMs / 1000;

    // Advance healthy moving lanes.
    for (const account of ACCOUNTS) {
      if (account.id === FEATURED_ACCOUNT_ID && phase !== "running") continue;
      const lane = lanes[account.id];
      const speed = LANE_CONFIG[account.id].speed;

      // Sort by ascending ID (oldest / leading first) so completions are strictly FIFO.
      lane.messages.sort((a, b) => a.id - b.id);
      const kept = [];
      let exitedCount = 0;

      for (const msg of lane.messages) {
        if (msg.status === "completed") {
          msg.completedAgeMs += dtMs;
          msg.progress = Math.min(1, GATE_FRAC + (1 - GATE_FRAC) * (msg.completedAgeMs / COMPLETED_TOTAL_MS));
          if (msg.completedAgeMs >= COMPLETED_TOTAL_MS) {
            exitedCount += 1;
          } else {
            kept.push(msg);
          }
          continue;
        }

        msg.progress += speed * dtSec;
        if (msg.progress >= GATE_FRAC) {
          msg.status = "completed";
          msg.completedAgeMs = 0;
          msg.progress = GATE_FRAC;
          lane.completedCount += 1;
          lane.completedIds.push(msg.id);
        }
        kept.push(msg);
      }

      for (let i = 0; i < exitedCount; i++) {
        const [full, short] = nextLaneEvent(account.id, lane.emitted++);
        kept.push({
          id: nextMsgId++,
          seq: null,
          full,
          short,
          status: "moving",
          progress: 0,
          completedAgeMs: 0,
        });
      }
      lane.messages = kept;
    }

    // Post-failure arrivals on Account 1042 while blocked (up to MAX_DEFERRED waiting).
    if (phase === "failed" && incident) {
      incident.arrivalElapsedMs += dtMs;
      while (incident.arrivalElapsedMs >= POST_FAIL_ARRIVAL_MS) {
        incident.arrivalElapsedMs -= POST_FAIL_ARRIVAL_MS;
        const deferredCount = incident.queue.filter((m) => m.status === "deferred").length;
        if (deferredCount >= MAX_DEFERRED) {
          incident.arrivalElapsedMs = 0;
          break;
        }
        const arrivalIdx = incident.nextSeq - INCIDENT_INITIAL.length - 1;
        const tpl = INCIDENT_ARRIVALS[arrivalIdx % INCIDENT_ARRIVALS.length];
        incident.queue.push({
          id: nextMsgId++,
          seq: String(incident.nextSeq).padStart(2, "0"),
          full: tpl.full,
          short: tpl.short,
          status: "deferred",
          progress: 0,
          completedAgeMs: 0,
        });
        incident.nextSeq += 1;
      }
    }

    // One-by-one FIFO replay on Account 1042 until the last waiting message completes.
    if (phase === "replaying" && incident) {
      incident.replayElapsedMs += dtMs;
      const featured = lanes[FEATURED_ACCOUNT_ID];
      while (incident.replayElapsedMs >= REPLAY_STEP_MS && phase === "replaying") {
        incident.replayElapsedMs -= REPLAY_STEP_MS;
        const current = incident.queue[incident.replayIndex];
        if (current && current.status !== "completed") {
          current.status = "completed";
          featured.completedCount += 1;
          featured.completedIds.push(current.id);
        }
        incident.replayIndex += 1;
        if (incident.replayIndex >= incident.queue.length) {
          phase = "recovered";
          announcement = ANNOUNCEMENTS.recovered;
          announcementSeq += 1;
        } else {
          incident.queue[incident.replayIndex].status = "moving";
        }
      }
    }

    return {
      ...state,
      phase,
      lanes,
      incident,
      announcement,
      announcementSeq,
      nextMsgId,
    };
  }

  function tick(state, dtMs) {
    if (state.paused || state.reducedMotion || !(dtMs > 0)) {
      return state;
    }
    let cur = state;
    let remaining = dtMs;
    while (remaining > 0) {
      const slice = Math.min(INTERNAL_MAX_DT_MS, remaining);
      cur = stepOnce(cur, slice);
      remaining -= slice;
    }
    return cur;
  }

  const api = {
    ACCOUNTS,
    FEATURED_ACCOUNT_ID,
    GATE_FRAC,
    COMPLETED_HOLD_MS,
    COMPLETED_FADE_MS,
    MAX_DEFERRED,
    POST_FAIL_ARRIVAL_MS,
    REPLAY_STEP_MS,
    createInitialState,
    controls,
    fail,
    resubmit,
    reset,
    tick,
    setPaused,
    setReducedMotion,
    setViewport,
  };

  if (typeof module === "object" && module.exports) {
    module.exports = api;
  }

  /* =========================================================================
     Browser renderer: purely reflects state machine output; zero layout reads
     inside requestAnimationFrame.
     ========================================================================= */
  if (typeof document === "undefined") return;

  const wall = document.querySelector(".flow-wall");
  const btnFail = document.getElementById("btnFail");
  const btnResubmit = document.getElementById("btnResubmit");
  const btnReset = document.getElementById("btnReset");
  const sessionPill = document.getElementById("sessionPill");
  const sessionText = document.getElementById("sessionText");
  const statusStrip = document.getElementById("statusStrip");
  const statusLabel = document.getElementById("statusLabel");
  const statusText = document.getElementById("statusText");
  const lane1042 = document.getElementById("lane-1042");
  const badge1042 = document.getElementById("badge-1042");
  const countLabel1042 = document.getElementById("countLabel-1042");

  if (!wall || !btnFail || !btnResubmit || !btnReset || !lane1042) return;

  const rails = Object.fromEntries(
    ACCOUNTS.map((a) => [a.id, document.getElementById(`rail-${a.id}`)])
  );
  const countEls = Object.fromEntries(
    ACCOUNTS.map((a) => [a.id, document.getElementById(`count-${a.id}`)])
  );
  const laneEls = Object.fromEntries(
    ACCOUNTS.map((a) => [a.id, document.getElementById(`lane-${a.id}`)])
  );

  const reduceMotionQuery = window.matchMedia("(prefers-reduced-motion: reduce)");
  const phoneQuery = window.matchMedia("(max-width: 820px)");

  const GLYPHS = {
    moving: "●",
    deferred: "‖",
    failed: "×",
    completed: "✓",
  };

  const STATIC_HEALTHY_ITEMS = {
    1041: [
      { status: "moving", full: "Update billing", short: "Billing" },
      { status: "completed", full: "Sync invoice", short: "Invoice" },
    ],
    1042: [
      { status: "moving", full: "Update name", short: "Name" },
      { status: "completed", full: "Create customer", short: "Create" },
    ],
    1043: [
      { status: "moving", full: "Update name", short: "Name" },
      { status: "completed", full: "Create customer", short: "Create" },
    ],
    1044: [
      { status: "moving", full: "Update tax ID", short: "Tax ID" },
      { status: "completed", full: "Update address", short: "Address" },
    ],
    1045: [
      { status: "moving", full: "Sync credit", short: "Credit" },
      { status: "completed", full: "Update billing", short: "Billing" },
    ],
    1046: [
      { status: "moving", full: "Update contact", short: "Contact" },
      { status: "completed", full: "Update address", short: "Address" },
    ],
    1047: [
      { status: "moving", full: "Sync invoice", short: "Invoice" },
      { status: "completed", full: "Sync credit", short: "Credit" },
    ],
  };

  const railWidths = Object.fromEntries(ACCOUNTS.map((a) => [a.id, 0]));
  const pillWidthCache = new Map();
  const liveContainers = {};
  const liveNodes = Object.fromEntries(ACCOUNTS.map((a) => [a.id, new Map()]));
  const lastMode = Object.fromEntries(ACCOUNTS.map((a) => [a.id, ""]));
  const lastStaticKey = Object.fromEntries(ACCOUNTS.map((a) => [a.id, ""]));
  const lastCountText = Object.fromEntries(ACCOUNTS.map((a) => [a.id, ""]));

  let state = createInitialState({
    reducedMotion: reduceMotionQuery.matches,
    isPhone: phoneQuery.matches,
    paused: document.hidden,
  });
  let inView = true;
  let rafId = null;
  let lastTs = 0;
  let lastRenderedAnnouncementSeq = -1;
  let lastUiKey = "";

  function createPacketElement(item, isLive) {
    const el = document.createElement("span");
    el.className = isLive ? "pkt pkt-live" : "pkt";
    el.setAttribute("data-tone", item.status);
    // On narrow phones, trailing incident pills (02, 03, 04) show symbol + number
    // visually while keeping the full event name accessible to screen readers.
    if (!isLive && item.seq && item.seq !== "01") {
      el.setAttribute("data-compact-mobile", "true");
    }

    const glyphEl = document.createElement("span");
    glyphEl.setAttribute("aria-hidden", "true");
    glyphEl.textContent = GLYPHS[item.status] || "●";
    el.appendChild(glyphEl);

    if (item.seq) {
      const seqEl = document.createElement("span");
      seqEl.className = "pkt-seq";
      seqEl.textContent = item.seq;
      el.appendChild(seqEl);
    }

    const fullEl = document.createElement("span");
    fullEl.className = "ev-full";
    fullEl.textContent = item.full;
    el.appendChild(fullEl);

    const shortEl = document.createElement("span");
    shortEl.className = "ev-short";
    shortEl.textContent = item.short;
    el.appendChild(shortEl);

    return { el, glyphEl, tone: item.status, width: 0 };
  }

  function clearRailContent(id) {
    const rail = rails[id];
    const gate = rail.querySelector(".gate");
    while (rail.lastChild && rail.lastChild !== gate) {
      rail.removeChild(rail.lastChild);
    }
    liveContainers[id] = null;
    liveNodes[id].clear();
    lastStaticKey[id] = "";
  }

  function ensureLiveContainer(id) {
    if (lastMode[id] === "live" && liveContainers[id]) return liveContainers[id];
    clearRailContent(id);
    const container = document.createElement("div");
    container.className = "packets";
    rails[id].appendChild(container);
    liveContainers[id] = container;
    lastMode[id] = "live";
    return container;
  }

  function renderStaticRail(id, items, align) {
    const key = `${align}|${items.map((i) => `${i.seq || ""}:${i.status}:${i.full}`).join(",")}`;
    if (lastMode[id] === "static" && lastStaticKey[id] === key) return;
    clearRailContent(id);
    const wrap = document.createElement("div");
    wrap.className = "rail-static";
    if (align) wrap.setAttribute("data-align", align);
    for (const item of items) {
      wrap.appendChild(createPacketElement(item, false).el);
    }
    rails[id].appendChild(wrap);
    lastMode[id] = "static";
    lastStaticKey[id] = key;
  }

  function setBadge1042(tone, glyph, text) {
    badge1042.setAttribute("data-tone", tone);
    const glyphSpan = badge1042.querySelector(".state-glyph");
    const textSpan = badge1042.querySelector(".state-text");
    if (glyphSpan) glyphSpan.textContent = glyph;
    if (textSpan) textSpan.textContent = text;
  }

  function setCount(id, text, label) {
    const key = `${text}|${label ?? ""}`;
    if (lastCountText[id] === key) return;
    lastCountText[id] = key;
    countEls[id].textContent = text;
    if (id === FEATURED_ACCOUNT_ID && countLabel1042 && label !== undefined) {
      countLabel1042.textContent = label;
    }
  }

  function renderControlsAndChrome() {
    const c = controls(state);
    const incidentLen = state.incident ? state.incident.queue.length : 0;
    const deferredCount = state.incident
      ? state.incident.queue.filter((m) => m.status === "deferred").length
      : 0;
    const replayIdx = state.incident ? state.incident.replayIndex : 0;

    const uiKey = `${state.phase}|${state.reducedMotion}|${incidentLen}|${deferredCount}|${replayIdx}`;
    if (uiKey !== lastUiKey) {
      lastUiKey = uiKey;

      btnFail.setAttribute("aria-disabled", String(!c.failEnabled));
      btnResubmit.setAttribute("aria-disabled", String(!c.resubmitEnabled));
      btnReset.setAttribute("aria-disabled", String(!c.resetEnabled));

      if (c.failEnabled) btnFail.setAttribute("data-emphasis", "action");
      else btnFail.removeAttribute("data-emphasis");

      if (c.resubmitEnabled) btnResubmit.setAttribute("data-emphasis", "action");
      else btnResubmit.removeAttribute("data-emphasis");

      if (state.phase === "running") {
        lane1042.setAttribute("data-state", "moving");
        setBadge1042("moving", GLYPHS.moving, "Moving");
        sessionPill.setAttribute("data-alert", "ok");
        sessionText.textContent = "All sessions moving";
        statusStrip.setAttribute("data-tone", "neutral");
        statusLabel.textContent = state.reducedMotion ? "Static" : "Live";
      } else if (state.phase === "failed") {
        lane1042.setAttribute("data-state", "failed");
        setBadge1042("failed", GLYPHS.failed, `Failed · ${deferredCount} deferred`);
        sessionPill.setAttribute("data-alert", "blocked");
        sessionText.textContent = "1 session blocked";
        statusStrip.setAttribute("data-tone", "failed");
        statusLabel.textContent = "Failed";
      } else if (state.phase === "replaying") {
        lane1042.setAttribute("data-state", "replaying");
        const stepNum = Math.min(incidentLen, replayIdx + 1);
        setBadge1042("moving", GLYPHS.moving, `Replaying ${stepNum}/${incidentLen}`);
        sessionPill.setAttribute("data-alert", "ok");
        sessionText.textContent = "Replaying 1042";
        statusStrip.setAttribute("data-tone", "moving");
        statusLabel.textContent = "Replaying";
      } else if (state.phase === "recovered") {
        lane1042.setAttribute("data-state", "recovered");
        setBadge1042("recovered", GLYPHS.completed, "Recovered");
        sessionPill.setAttribute("data-alert", "ok");
        sessionText.textContent = "All sessions moving";
        statusStrip.setAttribute("data-tone", "recovered");
        statusLabel.textContent = "Recovered";
      }
    }

    if (state.announcementSeq !== lastRenderedAnnouncementSeq) {
      lastRenderedAnnouncementSeq = state.announcementSeq;
      statusText.textContent = state.announcement;
    }
  }

  function prepareLiveLane(id, uncachedEntries) {
    const railW = railWidths[id];
    const lane = state.lanes[id];
    setCount(id, String(lane.completedCount), id === FEATURED_ACCOUNT_ID ? "completed" : undefined);
    if (!railW) return;

    const container = ensureLiveContainer(id);
    const nodeMap = liveNodes[id];
    const activeIds = new Set();

    for (const msg of lane.messages) {
      activeIds.add(msg.id);
      let entry = nodeMap.get(msg.id);
      if (!entry) {
        entry = createPacketElement(msg, true);
        const cacheKey = `${state.isPhone ? "p" : "d"}|${msg.full}`;
        entry.cacheKey = cacheKey;
        const cached = pillWidthCache.get(cacheKey);
        if (cached) {
          entry.width = cached;
        } else {
          uncachedEntries.push(entry);
        }
        container.appendChild(entry.el);
        nodeMap.set(msg.id, entry);
      } else if (entry.tone !== msg.status) {
        entry.tone = msg.status;
        entry.el.setAttribute("data-tone", msg.status);
        entry.glyphEl.textContent = GLYPHS[msg.status] || "●";
      }
    }

    for (const [msgId, entry] of nodeMap.entries()) {
      if (!activeIds.has(msgId)) {
        entry.el.remove();
        nodeMap.delete(msgId);
      }
    }
  }

  function paintLiveLane(id) {
    const railW = railWidths[id];
    if (!railW) return;
    const lane = state.lanes[id];
    const nodeMap = liveNodes[id];

    // Rightmost (oldest) packet first to prevent overlap without layout reads.
    const ordered = [...lane.messages].sort((a, b) => b.progress - a.progress);
    const gateFrac = state.isPhone ? 0.87 : GATE_FRAC;
    const gateX = railW * gateFrac;
    let rightLimit = railW - 14;

    for (const msg of ordered) {
      const entry = nodeMap.get(msg.id);
      if (!entry) continue;
      const w = entry.width || 96;
      const minX = 4;
      const maxX = Math.max(minX + 10, railW - w - 14);
      let x;

      if (msg.status === "completed") {
        // Hold clearly green right past the gate for ~1s, then glide out while fading.
        const startX = Math.min(maxX, Math.max(minX, gateX - w * 0.15));
        const glide = Math.min(1, msg.completedAgeMs / COMPLETED_TOTAL_MS);
        x = startX + glide * (maxX - startX);
      } else {
        const preGateMax = Math.max(minX + 8, gateX - w - 8);
        const frac = Math.min(1, Math.max(0, msg.progress / GATE_FRAC));
        x = minX + frac * (preGateMax - minX);
      }

      if (x + w > rightLimit) {
        x = Math.max(minX, rightLimit - w);
      }
      rightLimit = x - 12;

      let alpha = 1;
      if (msg.status === "completed") {
        if (msg.completedAgeMs > COMPLETED_HOLD_MS) {
          alpha = Math.max(0, 1 - (msg.completedAgeMs - COMPLETED_HOLD_MS) / COMPLETED_FADE_MS);
        }
      } else if (msg.progress < 0.05) {
        alpha = Math.max(0, msg.progress / 0.05);
      }

      entry.el.style.transform = `translate3d(${x.toFixed(1)}px, -50%, 0)`;
      entry.el.style.opacity = alpha.toFixed(2);
    }
  }

  function renderLanes() {
    const liveIds = [];
    const uncachedEntries = [];

    for (const account of ACCOUNTS) {
      const id = account.id;
      if (id === FEATURED_ACCOUNT_ID && state.phase !== "running" && state.incident) {
        // FIFO visual order: left (CRM) -> right (ERP), so 01 is always nearest the gate.
        const visualQueue = [...state.incident.queue].reverse();
        const align = state.phase === "recovered" ? "" : "blocked";
        renderStaticRail(id, visualQueue, align);

        if (state.phase === "failed") {
          setCount(id, "Blocked", "");
        } else {
          setCount(id, String(state.lanes[id].completedCount), "completed");
        }
        continue;
      }

      if (state.reducedMotion) {
        const items = STATIC_HEALTHY_ITEMS[id];
        const visibleCompleted = items.filter((i) => i.status === "completed").length;
        renderStaticRail(id, items, "");
        setCount(id, String(visibleCompleted), id === FEATURED_ACCOUNT_ID ? "completed" : undefined);
      } else {
        liveIds.push(id);
        prepareLiveLane(id, uncachedEntries);
      }
    }

    // Batch any one-time width measurements before compositor transform writes.
    for (const entry of uncachedEntries) {
      const w = entry.el.offsetWidth || 96;
      entry.width = w;
      if (entry.cacheKey) pillWidthCache.set(entry.cacheKey, w);
    }

    for (const id of liveIds) {
      paintLiveLane(id);
    }
  }

  function render() {
    renderControlsAndChrome();
    renderLanes();
  }

  function updatePauseState() {
    const shouldPause = document.hidden || !inView;
    state = setPaused(state, shouldPause);
    if (shouldPause || state.reducedMotion) {
      stopLoop();
    } else {
      startLoop();
    }
  }

  function frame(ts) {
    if (!lastTs) lastTs = ts;
    const dtMs = Math.min(80, Math.max(0, ts - lastTs));
    lastTs = ts;

    state = tick(state, dtMs);
    render();

    if (!state.paused && !state.reducedMotion) {
      rafId = requestAnimationFrame(frame);
    } else {
      rafId = null;
    }
  }

  function startLoop() {
    if (rafId !== null || state.paused || state.reducedMotion) return;
    lastTs = 0;
    rafId = requestAnimationFrame(frame);
  }

  function stopLoop() {
    if (rafId !== null) {
      cancelAnimationFrame(rafId);
      rafId = null;
    }
  }

  function measureRails() {
    for (const account of ACCOUNTS) {
      const rail = rails[account.id];
      if (!rail) continue;
      const laneEl = laneEls[account.id];
      const hidden = laneEl && getComputedStyle(laneEl).display === "none";
      railWidths[account.id] = hidden ? 0 : rail.clientWidth;
    }
  }

  function ensureFailedLaneVisible() {
    if (state.reducedMotion || typeof lane1042.getBoundingClientRect !== "function") return;
    requestAnimationFrame(() => {
      const rect = lane1042.getBoundingClientRect();
      if (rect.top < 0 || rect.bottom > window.innerHeight) {
        lane1042.scrollIntoView({ behavior: "smooth", block: "nearest" });
      }
    });
  }

  // Reveal interactive buttons now that JS is running.
  btnFail.hidden = false;
  btnResubmit.hidden = false;
  btnReset.hidden = false;

  btnFail.addEventListener("click", () => {
    if (btnFail.getAttribute("aria-disabled") === "true") return;
    state = fail(state);
    render();
    ensureFailedLaneVisible();
  });

  btnResubmit.addEventListener("click", () => {
    if (btnResubmit.getAttribute("aria-disabled") === "true") return;
    state = resubmit(state);
    render();
  });

  btnReset.addEventListener("click", () => {
    if (btnReset.getAttribute("aria-disabled") === "true") return;
    state = reset(state);
    render();
    startLoop();
  });

  if (typeof ResizeObserver === "function") {
    const ro = new ResizeObserver((entries) => {
      for (const entry of entries) {
        const id = Number(entry.target.getAttribute("data-rail-id"));
        if (id) railWidths[id] = Math.round(entry.contentRect.width);
      }
      if (!state.reducedMotion) renderLanes();
    });
    for (const account of ACCOUNTS) {
      const rail = rails[account.id];
      if (rail) {
        rail.setAttribute("data-rail-id", String(account.id));
        ro.observe(rail);
      }
    }
  }

  if (typeof IntersectionObserver === "function") {
    const io = new IntersectionObserver(
      (entries) => {
        for (const entry of entries) {
          inView = entry.isIntersecting;
        }
        updatePauseState();
      },
      { threshold: 0.01 }
    );
    io.observe(wall);
  }

  document.addEventListener("visibilitychange", updatePauseState);

  function handleResize() {
    state = setViewport(state, { isPhone: phoneQuery.matches });
    measureRails();
    renderLanes();
  }

  window.addEventListener("resize", handleResize);

  phoneQuery.addEventListener("change", () => {
    handleResize();
  });

  reduceMotionQuery.addEventListener("change", (e) => {
    state = setReducedMotion(state, e.matches);
    measureRails();
    render();
    updatePauseState();
  });

  measureRails();
  render();
  updatePauseState();
})(typeof globalThis !== "undefined" ? globalThis : window);

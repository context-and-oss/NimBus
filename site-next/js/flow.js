// Pure per-session flow state machine + DOM renderer for site-next/index.html.
// Usable directly in Node (CommonJS) for browserless tests and deferred in the browser.
(function () {
  "use strict";

  const FEATURED_ACCOUNT_ID = 1042;
  const GATE_FRAC = 0.8;
  const COMPLETED_HOLD_MS = 1000;
  const COMPLETED_FADE_MS = 350;
  const COMPLETED_TOTAL_MS = COMPLETED_HOLD_MS + COMPLETED_FADE_MS;
  const MAX_DEFERRED = 3;
  const POST_FAIL_ARRIVAL_MS = 1100;
  const REPLAY_STEP_MS = 500;
  const RECOVERY_RESUME_MS = 3000;
  const INTERNAL_MAX_DT_MS = 100;

  const ACCOUNTS = [
    { id: 1041, name: "Contoso", desktopOnly: true },
    { id: 1042, name: "Northwind", desktopOnly: false },
    { id: 1043, name: "Fabrikam", desktopOnly: false },
    { id: 1044, name: "Proseware", desktopOnly: false },
    { id: 1045, name: "Tailspin", desktopOnly: true },
    { id: 1046, name: "Litware", desktopOnly: true },
    { id: 1047, name: "Woodgrove", desktopOnly: true },
  ];

  // Unified starts (2 pending messages per lane) preserve every in-flight message
  // across viewport resizes and ensure another visible lane completes within ~1-2 s.
  const LANE_CONFIG = {
    1041: { speed: 0.142, starts: [0.14, 0.60], events: [["Update billing", "Billing"], ["Sync invoice", "Invoice"], ["Update contact", "Contact"], ["Sync credit", "Credit"]] },
    1042: { speed: 0.140, starts: [0.14, 0.54], events: [["Create customer", "Create"], ["Update name", "Name"], ["Update tax ID", "Tax ID"], ["Update address", "Address"], ["Sync credit", "Credit"]] },
    1043: { speed: 0.150, starts: [0.12, 0.58], events: [["Create customer", "Create"], ["Update name", "Name"], ["Update address", "Address"], ["Sync credit", "Credit"]] },
    1044: { speed: 0.145, starts: [0.26, 0.70], events: [["Update address", "Address"], ["Update tax ID", "Tax ID"], ["Sync invoice", "Invoice"], ["Update contact", "Contact"]] },
    1045: { speed: 0.136, starts: [0.08, 0.52], events: [["Update billing", "Billing"], ["Sync credit", "Credit"], ["Sync invoice", "Invoice"], ["Update address", "Address"]] },
    1046: { speed: 0.132, starts: [0.20, 0.66], events: [["Update address", "Address"], ["Update contact", "Contact"], ["Sync invoice", "Invoice"], ["Sync credit", "Credit"]] },
    1047: { speed: 0.138, starts: [0.16, 0.62], events: [["Sync credit", "Credit"], ["Sync invoice", "Invoice"], ["Update billing", "Billing"], ["Update contact", "Contact"]] },
  };

  const ANNOUNCEMENTS = {
    initial: "Each account's session keeps its messages in order.",
    reset: "Simulation reset: each account's session is ready in order.",
    failed: "Account 1042 failed (ERP timeout); later updates wait, others can move.",
    replaying: "The ERP is back; 01 is resubmitted and waiting updates replay in order.",
    recovered: "The ERP answered again; 01 succeeded and waiting updates finished in order.",
  };

  function makeMessage(id, laneId, emittedIndex, progress, status = "moving", seq = null) {
    const events = LANE_CONFIG[laneId].events;
    const [full, short] = events[emittedIndex % events.length];
    return { id, seq, full, short, status, progress, completedAgeMs: 0 };
  }

  function createLane(id, idCounter) {
    // Earlier message IDs start closer to the gate so FIFO order holds from frame 0.
    const sortedDesc = [...LANE_CONFIG[id].starts].sort((a, b) => b - a);
    let emitted = 0;
    const messages = sortedDesc.map((p) => makeMessage(idCounter.next++, id, emitted++, p));
    return { id, emitted, completedCount: 0, lastCompletedId: 0, messages };
  }

  function cloneLanes(lanes) {
    const copy = {};
    for (const a of ACCOUNTS) {
      const l = lanes[a.id];
      copy[a.id] = { id: l.id, emitted: l.emitted, completedCount: l.completedCount, lastCompletedId: l.lastCompletedId, messages: l.messages.map((m) => ({ ...m })) };
    }
    return copy;
  }

  function createInitialState(options = {}) {
    const idCounter = { next: options.startMsgId || 1 };
    const lanes = {};
    for (const a of ACCOUNTS) lanes[a.id] = createLane(a.id, idCounter);
    return {
      phase: "running",
      userPaused: Boolean(options.userPaused),
      autoPaused: Boolean(options.autoPaused),
      reducedMotion: Boolean(options.reducedMotion),
      hideDesktopOnly: Boolean(options.hideDesktopOnly),
      lanes,
      arrivalElapsedMs: 0,
      replayElapsedMs: 0,
      recoveryHoldMs: 0,
      nextSeq: 1,
      announcement: ANNOUNCEMENTS.initial,
      announcementSeq: 0,
      nextMsgId: idCounter.next,
      justCompleted: [],
    };
  }

  function isFrozen(state) {
    return state.userPaused || state.autoPaused || state.reducedMotion;
  }

  function controls(state) {
    const manualReplay = state.phase === "replaying" && (state.reducedMotion || state.userPaused);
    return {
      failEnabled: state.phase === "running" || state.phase === "recovered",
      resubmitEnabled: state.phase === "failed" || manualReplay,
      resetEnabled: state.phase !== "running",
      pauseEnabled: !state.reducedMotion,
    };
  }

  function fail(state) {
    if (state.phase !== "running" && state.phase !== "recovered") return state;
    const lanes = cloneLanes(state.lanes);
    const featured = lanes[FEATURED_ACCOUNT_ID];
    let nextMsgId = state.nextMsgId;

    const pending = featured.messages.filter((m) => m.status !== "completed");
    while (pending.length < 2) {
      pending.push(makeMessage(nextMsgId++, FEATURED_ACCOUNT_ID, featured.emitted++, 0));
    }
    pending.forEach((msg, idx) => {
      msg.seq = String(idx + 1).padStart(2, "0");
      msg.status = idx === 0 ? "failed" : "deferred";
      msg.progress = 0;
    });
    featured.messages = pending;

    return {
      ...state,
      phase: "failed",
      lanes,
      arrivalElapsedMs: 0,
      replayElapsedMs: 0,
      recoveryHoldMs: 0,
      nextSeq: pending.length + 1,
      announcement: ANNOUNCEMENTS.failed,
      announcementSeq: state.announcementSeq + 1,
      nextMsgId,
      justCompleted: [],
    };
  }

  function completePendingOnFeatured(featured, justCompleted) {
    for (const msg of featured.messages) {
      if (msg.status !== "completed") {
        msg.status = "completed";
        msg.completedAgeMs = 0;
        featured.completedCount += 1;
        featured.lastCompletedId = msg.id;
        justCompleted.push({ laneId: FEATURED_ACCOUNT_ID, id: msg.id });
      }
    }
  }

  function resubmit(state) {
    const canFinishReplay = state.phase === "replaying" && (state.reducedMotion || state.userPaused);
    if (state.phase !== "failed" && !canFinishReplay) return state;
    const lanes = cloneLanes(state.lanes);
    const featured = lanes[FEATURED_ACCOUNT_ID];
    const justCompleted = [];

    if (state.reducedMotion || state.userPaused) {
      completePendingOnFeatured(featured, justCompleted);
      return { ...state, phase: "recovered", lanes, recoveryHoldMs: 0, announcement: ANNOUNCEMENTS.recovered, announcementSeq: state.announcementSeq + 1, justCompleted };
    }

    const head = featured.messages.find((m) => m.status !== "completed");
    if (head) head.status = "moving";
    return { ...state, phase: "replaying", lanes, replayElapsedMs: 0, announcement: ANNOUNCEMENTS.replaying, announcementSeq: state.announcementSeq + 1, justCompleted };
  }

  function reset(state) {
    if (state.phase === "running") return state;
    const fresh = createInitialState({
      userPaused: state.userPaused,
      autoPaused: state.autoPaused,
      reducedMotion: state.reducedMotion,
      hideDesktopOnly: state.hideDesktopOnly,
      startMsgId: state.nextMsgId,
    });
    return { ...fresh, announcement: ANNOUNCEMENTS.reset, announcementSeq: state.announcementSeq + 1 };
  }

  function setUserPaused(state, paused) {
    const next = Boolean(paused);
    return next === state.userPaused ? state : { ...state, userPaused: next, justCompleted: [] };
  }

  function setAutoPaused(state, paused) {
    const next = Boolean(paused);
    return next === state.autoPaused ? state : { ...state, autoPaused: next, justCompleted: [] };
  }

  function setReducedMotion(state, reducedMotion) {
    const next = Boolean(reducedMotion);
    return next === state.reducedMotion ? state : { ...state, reducedMotion: next, justCompleted: [] };
  }

  function setHideDesktopOnly(state, hidden) {
    const next = Boolean(hidden);
    return next === state.hideDesktopOnly ? state : { ...state, hideDesktopOnly: next, justCompleted: [] };
  }

  function stepOnce(state, dtMs, justCompleted) {
    const lanes = cloneLanes(state.lanes);
    let { phase, arrivalElapsedMs, replayElapsedMs, recoveryHoldMs, nextSeq, announcement, announcementSeq, nextMsgId } = state;
    const dtSec = dtMs / 1000;

    for (const a of ACCOUNTS) {
      if (a.id === FEATURED_ACCOUNT_ID && phase !== "running") continue;
      if (state.hideDesktopOnly && a.desktopOnly) continue;
      const lane = lanes[a.id];
      const speed = LANE_CONFIG[a.id].speed;
      const kept = [];
      let spawned = 0;

      for (const msg of lane.messages) {
        if (msg.status === "completed") {
          msg.completedAgeMs += dtMs;
          msg.progress = Math.min(1, GATE_FRAC + (1 - GATE_FRAC) * (msg.completedAgeMs / COMPLETED_TOTAL_MS));
          if (msg.completedAgeMs < COMPLETED_TOTAL_MS) kept.push(msg);
          continue;
        }
        msg.progress += speed * dtSec;
        if (msg.progress >= GATE_FRAC) {
          msg.status = "completed";
          msg.completedAgeMs = 0;
          msg.progress = GATE_FRAC;
          lane.completedCount += 1;
          lane.lastCompletedId = msg.id;
          justCompleted.push({ laneId: a.id, id: msg.id });
          spawned += 1;
        }
        kept.push(msg);
      }
      for (let i = 0; i < spawned; i++) kept.push(makeMessage(nextMsgId++, a.id, lane.emitted++, 0));
      lane.messages = kept;
    }

    const featured = lanes[FEATURED_ACCOUNT_ID];

    if (phase === "failed") {
      arrivalElapsedMs += dtMs;
      while (arrivalElapsedMs >= POST_FAIL_ARRIVAL_MS) {
        arrivalElapsedMs -= POST_FAIL_ARRIVAL_MS;
        if (featured.messages.filter((m) => m.status === "deferred").length >= MAX_DEFERRED) {
          arrivalElapsedMs = 0;
          break;
        }
        featured.messages.push(makeMessage(nextMsgId++, FEATURED_ACCOUNT_ID, featured.emitted++, 0, "deferred", String(nextSeq++).padStart(2, "0")));
      }
    }

    if (phase === "replaying") {
      replayElapsedMs += dtMs;
      while (replayElapsedMs >= REPLAY_STEP_MS && phase === "replaying") {
        replayElapsedMs -= REPLAY_STEP_MS;
        const active = featured.messages.find((m) => m.status !== "completed");
        if (active) {
          active.status = "completed";
          active.completedAgeMs = 0;
          featured.completedCount += 1;
          featured.lastCompletedId = active.id;
          justCompleted.push({ laneId: FEATURED_ACCOUNT_ID, id: active.id });
        }
        const nextPending = featured.messages.find((m) => m.status !== "completed");
        if (nextPending) nextPending.status = "moving";
        else {
          phase = "recovered";
          recoveryHoldMs = 0;
          announcement = ANNOUNCEMENTS.recovered;
          announcementSeq += 1;
        }
      }
    }

    if (phase === "recovered") {
      recoveryHoldMs += dtMs;
      if (recoveryHoldMs >= RECOVERY_RESUME_MS) {
        phase = "running";
        recoveryHoldMs = 0;
        // Restore current-state text silently (without incrementing announcementSeq).
        announcement = ANNOUNCEMENTS.initial;
        const sortedDesc = [...LANE_CONFIG[FEATURED_ACCOUNT_ID].starts].sort((a, b) => b - a);
        featured.messages = sortedDesc.map((p) => makeMessage(nextMsgId++, FEATURED_ACCOUNT_ID, featured.emitted++, p));
      }
    }

    return { ...state, phase, lanes, arrivalElapsedMs, replayElapsedMs, recoveryHoldMs, nextSeq, announcement, announcementSeq, nextMsgId, justCompleted };
  }

  function tick(state, dtMs) {
    if (isFrozen(state) || !(dtMs > 0)) return state;
    const justCompleted = [];
    let cur = state;
    for (let rem = dtMs; rem > 0; rem -= INTERNAL_MAX_DT_MS) {
      cur = stepOnce(cur, Math.min(INTERNAL_MAX_DT_MS, rem), justCompleted);
    }
    return { ...cur, justCompleted };
  }

  const api = {
    ACCOUNTS, FEATURED_ACCOUNT_ID, GATE_FRAC, COMPLETED_HOLD_MS, COMPLETED_FADE_MS,
    MAX_DEFERRED, POST_FAIL_ARRIVAL_MS, REPLAY_STEP_MS, RECOVERY_RESUME_MS,
    createInitialState, controls, fail, resubmit, reset, tick, setUserPaused, setAutoPaused, setReducedMotion, setHideDesktopOnly,
  };
  if (typeof module === "object" && module.exports) module.exports = api;

  /* =========================================================================
     Browser renderer: displays the real state in live, paused, and reduced
     motion modes; caches pill widths per label, weight, and rail bucket.
     ========================================================================= */
  if (typeof document === "undefined") return;

  const $ = (id) => document.getElementById(id);
  const wall = document.querySelector(".flow-wall");
  const btnFail = $("btnFail"), btnResubmit = $("btnResubmit"), btnPause = $("btnPause"), btnReset = $("btnReset");
  const sessionPill = $("sessionPill"), sessionText = $("sessionText"), statusStrip = $("statusStrip"), statusLabel = $("statusLabel"), statusText = $("statusText"), liveAnnouncer = $("liveAnnouncer");
  const lane1042 = $("lane-1042"), badge1042 = $("badge-1042"), countLabel1042 = $("countLabel-1042");
  if (!wall || !btnFail || !btnResubmit || !btnPause || !btnReset || !lane1042) return;

  const rails = Object.fromEntries(ACCOUNTS.map((a) => [a.id, $(`rail-${a.id}`)]));
  const countEls = Object.fromEntries(ACCOUNTS.map((a) => [a.id, $(`count-${a.id}`)]));
  const laneEls = Object.fromEntries(ACCOUNTS.map((a) => [a.id, $(`lane-${a.id}`)]));
  const reduceMotionQuery = window.matchMedia("(prefers-reduced-motion: reduce)");
  const phoneQuery = window.matchMedia("(max-width: 820px)");

  const GLYPHS = { moving: "●", deferred: "‖", failed: "×", completed: "✓" };
  const STATUS_WORDS = { moving: "Moving ", deferred: "Deferred ", failed: "Failed ", completed: "Completed " };

  const railWidths = Object.fromEntries(ACCOUNTS.map((a) => [a.id, 0]));
  const pillWidthCache = new Map();
  const liveContainers = {};
  const liveNodes = Object.fromEntries(ACCOUNTS.map((a) => [a.id, new Map()]));
  const lastMode = Object.fromEntries(ACCOUNTS.map((a) => [a.id, ""]));
  const lastStaticIds = Object.fromEntries(ACCOUNTS.map((a) => [a.id, ""]));
  const staticEntries = Object.fromEntries(ACCOUNTS.map((a) => [a.id, []]));
  const lastStaticKey = Object.fromEntries(ACCOUNTS.map((a) => [a.id, ""]));
  const lastCountText = Object.fromEntries(ACCOUNTS.map((a) => [a.id, ""]));

  let state = createInitialState({
    reducedMotion: reduceMotionQuery.matches,
    autoPaused: document.hidden,
    hideDesktopOnly: phoneQuery.matches,
  });
  let inView = true, rafId = null, lastTs = 0, lastRenderedAnnouncementSeq = 0, lastRenderedStatusText = "", lastUiKey = "", currentVpBucket = "";

  const railBucket = (w) => (w <= 470 ? "c" : w <= 780 ? "s" : "f");
  const viewportBucket = () => (window.innerWidth <= 340 ? "xs" : window.innerWidth <= 820 ? "sm" : "lg");

  function span(cls, text, hidden) {
    const el = document.createElement("span");
    if (cls) el.className = cls;
    if (hidden) el.setAttribute("aria-hidden", "true");
    el.textContent = text;
    return el;
  }

  function createPacketElement(item, isLive) {
    const el = document.createElement("span");
    el.className = isLive ? "pkt pkt-live" : "pkt";
    el.setAttribute("data-tone", item.status);
    if (!isLive && item.seq && item.seq !== "01") el.setAttribute("data-compact", "true");
    const srStatus = span("sr-only", STATUS_WORDS[item.status] || "", false);
    const glyphEl = span("", GLYPHS[item.status] || "●", true);
    el.append(srStatus, glyphEl);
    if (item.seq) el.append(span("pkt-seq", item.seq, false));
    el.append(span("ev-full", item.full, false), span("ev-short", item.short, true));
    return { el, srStatus, glyphEl, tone: item.status, width: 0, cacheKey: "" };
  }

  function clearRailContent(id) {
    const rail = rails[id], gate = rail.querySelector(".gate");
    while (rail.lastChild && rail.lastChild !== gate) rail.removeChild(rail.lastChild);
    liveContainers[id] = null;
    liveNodes[id].clear();
    lastStaticIds[id] = "";
    staticEntries[id] = [];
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
    const key = `${align}|${items.map((i) => `${i.id}:${i.seq || ""}:${i.status}`).join(",")}`;
    if (lastMode[id] === "static" && lastStaticKey[id] === key) return;
    const idsKey = items.map((i) => `${i.id}:${i.seq || ""}`).join(",");
    // Update tone/glyph/status in place during replay steps without tearing down DOM.
    if (lastMode[id] === "static" && lastStaticIds[id] === idsKey && staticEntries[id].length === items.length) {
      const wrap = rails[id].querySelector(".rail-static");
      if (wrap) {
        if (align) wrap.setAttribute("data-align", align);
        else wrap.removeAttribute("data-align");
      }
      for (let i = 0; i < items.length; i++) {
        const entry = staticEntries[id][i], st = items[i].status;
        if (entry.tone !== st) {
          entry.tone = st;
          entry.el.setAttribute("data-tone", st);
          entry.srStatus.textContent = STATUS_WORDS[st] || "";
          entry.glyphEl.textContent = GLYPHS[st] || "●";
        }
      }
      lastStaticKey[id] = key;
      return;
    }
    clearRailContent(id);
    const wrap = document.createElement("div");
    wrap.className = "rail-static";
    if (align) wrap.setAttribute("data-align", align);
    const entries = [];
    for (const item of items) {
      const entry = createPacketElement(item, false);
      entries.push(entry);
      wrap.appendChild(entry.el);
    }
    rails[id].appendChild(wrap);
    lastMode[id] = "static";
    lastStaticIds[id] = idsKey;
    staticEntries[id] = entries;
    lastStaticKey[id] = key;
  }

  function setBadge1042(tone, glyph, text) {
    badge1042.setAttribute("data-tone", tone);
    const g = badge1042.querySelector(".state-glyph"), t = badge1042.querySelector(".state-text");
    if (g) g.textContent = glyph;
    if (t) t.textContent = text;
  }

  function setCount(id, text, label) {
    const key = `${text}|${label ?? ""}`;
    if (lastCountText[id] === key) return;
    lastCountText[id] = key;
    countEls[id].textContent = text;
    if (id === FEATURED_ACCOUNT_ID && countLabel1042 && label !== undefined) countLabel1042.textContent = label;
  }

  function syncPauseButton(enabled) {
    btnPause.setAttribute("aria-disabled", String(!enabled));
    const isPaused = state.userPaused || state.reducedMotion;
    const text = isPaused ? "Resume" : "Pause";
    const label = btnPause.querySelector(".pause-label"), icon = btnPause.querySelector("svg");
    if (label) label.textContent = text;
    btnPause.setAttribute("aria-label", text);
    if (icon) {
      icon.innerHTML = isPaused
        ? '<path d="M5 3.5 13 8 5 12.5V3.5Z" fill="currentColor"/>'
        : '<path d="M5 3.5v9M11 3.5v9" stroke="currentColor" stroke-width="2" stroke-linecap="round"/>';
    }
  }

  function renderControlsAndChrome() {
    const c = controls(state);
    const featured = state.lanes[FEATURED_ACCOUNT_ID];
    const totalQ = featured.messages.length;
    const deferredCount = featured.messages.filter((m) => m.status === "deferred").length;
    const doneQ = featured.messages.filter((m) => m.status === "completed").length;
    const uiKey = `${state.phase}|${state.userPaused}|${state.reducedMotion}|${totalQ}|${deferredCount}|${doneQ}`;

    if (uiKey !== lastUiKey) {
      lastUiKey = uiKey;
      btnFail.setAttribute("aria-disabled", String(!c.failEnabled));
      btnResubmit.setAttribute("aria-disabled", String(!c.resubmitEnabled));
      btnReset.setAttribute("aria-disabled", String(!c.resetEnabled));
      syncPauseButton(c.pauseEnabled);
      btnFail.toggleAttribute("data-emphasis", c.failEnabled);
      if (c.failEnabled) btnFail.setAttribute("data-emphasis", "action");
      btnResubmit.toggleAttribute("data-emphasis", c.resubmitEnabled);
      if (c.resubmitEnabled) btnResubmit.setAttribute("data-emphasis", "action");

      if (state.phase === "running") {
        lane1042.setAttribute("data-state", "moving");
        setBadge1042("moving", GLYPHS.moving, state.userPaused || state.reducedMotion ? "Paused" : "Moving");
        sessionPill.setAttribute("data-alert", "ok");
        sessionText.textContent = "No session blocked";
        statusStrip.setAttribute("data-tone", "neutral");
        statusLabel.textContent = state.reducedMotion ? "Static" : state.userPaused ? "Paused" : "Live";
      } else if (state.phase === "failed") {
        lane1042.setAttribute("data-state", "failed");
        setBadge1042("failed", GLYPHS.failed, `Failed · ${deferredCount} deferred`);
        sessionPill.setAttribute("data-alert", "blocked");
        sessionText.textContent = "1 session blocked";
        statusStrip.setAttribute("data-tone", "failed");
        statusLabel.textContent = "Failed";
      } else if (state.phase === "replaying") {
        lane1042.setAttribute("data-state", "replaying");
        setBadge1042("moving", GLYPHS.moving, `Replaying ${Math.min(totalQ, doneQ + 1)}/${totalQ}`);
        sessionPill.setAttribute("data-alert", "ok");
        sessionText.textContent = "Replaying 1042";
        statusStrip.setAttribute("data-tone", "moving");
        statusLabel.textContent = "Replaying";
      } else {
        lane1042.setAttribute("data-state", "recovered");
        setBadge1042("recovered", GLYPHS.completed, "Recovered");
        sessionPill.setAttribute("data-alert", "ok");
        sessionText.textContent = "No session blocked";
        statusStrip.setAttribute("data-tone", "recovered");
        statusLabel.textContent = "Recovered";
      }
    }

    if (state.announcement !== lastRenderedStatusText) {
      lastRenderedStatusText = state.announcement;
      statusText.textContent = state.announcement;
      if (state.announcementSeq === lastRenderedAnnouncementSeq && liveAnnouncer) {
        liveAnnouncer.textContent = "";
      }
    }
    if (state.announcementSeq !== lastRenderedAnnouncementSeq) {
      lastRenderedAnnouncementSeq = state.announcementSeq;
      if (liveAnnouncer) liveAnnouncer.textContent = state.announcement;
    }
  }

  function assignWidth(entry, cacheKey, uncachedEntries) {
    entry.cacheKey = cacheKey;
    const cached = pillWidthCache.get(cacheKey);
    if (cached) entry.width = cached;
    else uncachedEntries.push(entry);
  }

  function prepareLiveLane(id, uncachedEntries) {
    const railW = railWidths[id], lane = state.lanes[id];
    setCount(id, String(lane.completedCount), id === FEATURED_ACCOUNT_ID ? "completed" : undefined);
    if (!railW) return;

    const bucket = railBucket(railW), container = ensureLiveContainer(id), nodeMap = liveNodes[id], activeIds = new Set();
    for (const msg of lane.messages) {
      activeIds.add(msg.id);
      const cacheKey = `${currentVpBucket}|${bucket}|${msg.status === "completed" ? "c" : "m"}|${msg.full}`;
      let entry = nodeMap.get(msg.id);
      if (!entry) {
        entry = createPacketElement(msg, true);
        assignWidth(entry, cacheKey, uncachedEntries);
        container.appendChild(entry.el);
        nodeMap.set(msg.id, entry);
      } else {
        if (entry.tone !== msg.status) {
          entry.tone = msg.status;
          entry.el.setAttribute("data-tone", msg.status);
          entry.srStatus.textContent = STATUS_WORDS[msg.status] || "";
          entry.glyphEl.textContent = GLYPHS[msg.status] || "●";
        }
        if (entry.cacheKey !== cacheKey) assignWidth(entry, cacheKey, uncachedEntries);
      }
    }
    for (const [msgId, entry] of nodeMap.entries()) {
      if (!activeIds.has(msgId)) { entry.el.remove(); nodeMap.delete(msgId); }
    }
  }

  function paintLiveLane(id) {
    const railW = railWidths[id];
    if (!railW) return;
    const nodeMap = liveNodes[id];
    const ordered = [...state.lanes[id].messages].sort((a, b) => b.progress - a.progress);
    const gateX = railW * (phoneQuery.matches ? 0.87 : GATE_FRAC);
    let rightLimit = railW - 6;

    for (const msg of ordered) {
      const entry = nodeMap.get(msg.id);
      if (!entry) continue;
      const w = Math.min(entry.width || 80, railW - 8);
      const minX = 2, maxX = Math.max(minX, railW - w - 6);
      let x = msg.status === "completed"
        ? Math.min(maxX, Math.max(minX, gateX - w * 0.15)) + Math.min(1, msg.completedAgeMs / COMPLETED_TOTAL_MS) * Math.max(0, maxX - Math.min(maxX, Math.max(minX, gateX - w * 0.15)))
        : minX + Math.min(1, Math.max(0, msg.progress / GATE_FRAC)) * Math.max(0, Math.min(maxX, gateX - w - 6) - minX);

      let hidden = false;
      if (x + w > rightLimit) {
        x = rightLimit - w;
        if (x < minX) { x = minX; hidden = true; }
      }
      if (!hidden) rightLimit = x - 8;

      let alpha = hidden ? 0 : 1;
      if (!hidden) {
        if (msg.status === "completed" && msg.completedAgeMs > COMPLETED_HOLD_MS) {
          alpha = Math.max(0, 1 - (msg.completedAgeMs - COMPLETED_HOLD_MS) / COMPLETED_FADE_MS);
        } else if (msg.status !== "completed" && msg.progress < 0.05) {
          alpha = Math.max(0, msg.progress / 0.05);
        }
      }
      entry.el.style.transform = `translate3d(${x.toFixed(1)}px, -50%, 0)`;
      entry.el.style.opacity = alpha.toFixed(2);
    }
  }

  function renderLanes() {
    const liveIds = [], uncached = [];
    for (const a of ACCOUNTS) {
      const id = a.id;
      if (id === FEATURED_ACCOUNT_ID && state.phase !== "running") {
        renderStaticRail(id, state.lanes[id].messages, state.phase === "recovered" ? "" : "blocked");
        setCount(id, state.phase === "failed" ? "Blocked" : String(state.lanes[id].completedCount), state.phase === "failed" ? "" : "completed");
        continue;
      }
      liveIds.push(id);
      prepareLiveLane(id, uncached);
    }
    for (const entry of uncached) {
      const w = entry.el.offsetWidth || 80;
      entry.width = w;
      if (entry.cacheKey) pillWidthCache.set(entry.cacheKey, w);
    }
    for (const id of liveIds) paintLiveLane(id);
  }

  const render = () => { renderControlsAndChrome(); renderLanes(); };
  const stopLoop = () => { if (rafId !== null) { cancelAnimationFrame(rafId); rafId = null; } };
  const startLoop = () => { if (rafId === null && !isFrozen(state)) { lastTs = 0; rafId = requestAnimationFrame(frame); } };
  const syncLoop = () => (isFrozen(state) ? stopLoop() : startLoop());

  function frame(ts) {
    if (!lastTs) lastTs = ts;
    state = tick(state, Math.min(80, Math.max(0, ts - lastTs)));
    lastTs = ts;
    render();
    rafId = isFrozen(state) ? null : requestAnimationFrame(frame);
  }

  function measureRails() {
    currentVpBucket = viewportBucket();
    state = setHideDesktopOnly(state, phoneQuery.matches);
    for (const a of ACCOUNTS) {
      const rail = rails[a.id], laneEl = laneEls[a.id];
      if (rail) {
        railWidths[a.id] = laneEl && getComputedStyle(laneEl).display === "none" ? 0 : rail.getBoundingClientRect().width;
      }
    }
  }

  const onButton = (btn, fn) => {
    btn.hidden = false;
    btn.addEventListener("click", () => { if (btn.getAttribute("aria-disabled") !== "true") fn(); });
  };

  onButton(btnFail, () => {
    state = fail(state);
    render();
    if (!state.reducedMotion) {
      requestAnimationFrame(() => {
        const r = lane1042.getBoundingClientRect();
        if (r.top < 0 || r.bottom > window.innerHeight) lane1042.scrollIntoView({ behavior: "smooth", block: "nearest" });
      });
    }
  });
  onButton(btnResubmit, () => { state = resubmit(state); render(); });
  onButton(btnPause, () => { state = setUserPaused(state, !state.userPaused); render(); syncLoop(); });
  onButton(btnReset, () => { state = reset(state); render(); syncLoop(); });

  if (typeof ResizeObserver === "function") {
    const ro = new ResizeObserver((entries) => {
      currentVpBucket = viewportBucket();
      state = setHideDesktopOnly(state, phoneQuery.matches);
      for (const e of entries) { const id = Number(e.target.getAttribute("data-rail-id")); if (id) railWidths[id] = e.contentRect.width; }
      renderLanes();
    });
    for (const a of ACCOUNTS) if (rails[a.id]) { rails[a.id].setAttribute("data-rail-id", String(a.id)); ro.observe(rails[a.id]); }
  }
  if (typeof IntersectionObserver === "function") {
    new IntersectionObserver((entries) => {
      for (const e of entries) inView = e.isIntersecting;
      state = setAutoPaused(state, document.hidden || !inView);
      syncLoop();
    }, { threshold: 0.01 }).observe(wall);
  }
  document.addEventListener("visibilitychange", () => { state = setAutoPaused(state, document.hidden || !inView); syncLoop(); });
  window.addEventListener("resize", () => { measureRails(); renderLanes(); });
  reduceMotionQuery.addEventListener("change", (e) => { state = setReducedMotion(state, e.matches); measureRails(); render(); syncLoop(); });

  measureRails();
  render();
  document.documentElement.setAttribute("data-flow-ready", "1");
  syncLoop();
})();

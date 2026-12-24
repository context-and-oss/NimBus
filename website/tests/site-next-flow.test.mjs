// Pure Node unit tests for the site-next opening flow state machine (no browser).
import { test } from "node:test";
import assert from "node:assert/strict";
import { createRequire } from "node:module";

const require = createRequire(import.meta.url);
const flow = require("../../site-next/js/flow.js");

const {
  ACCOUNTS,
  FEATURED_ACCOUNT_ID,
  COMPLETED_HOLD_MS,
  MAX_DEFERRED,
  POST_FAIL_ARRIVAL_MS,
  REPLAY_STEP_MS,
  RECOVERY_RESUME_MS,
  createInitialState,
  controls,
  fail,
  resubmit,
  reset,
  tick,
  setUserPaused,
  setAutoPaused,
  setReducedMotion,
  setHideDesktopOnly,
} = flow;

function laneIds(state, id) {
  return state.lanes[id].messages.filter(m => m.status !== "completed").map(m => m.id);
}

// Tracks full completion history and outstanding message IDs in the test harness (never in prod state).
function createTracker(initialState) {
  const completedByLane = Object.fromEntries(ACCOUNTS.map(a => [a.id, []]));
  const outstandingByLane = Object.fromEntries(ACCOUNTS.map(a => [a.id, new Set(laneIds(initialState, a.id))]));
  return { completedByLane, outstandingByLane };
}

function recordAndCheck(tracker, prevState, nextState, actionName, stepLabel = "") {
  const ctx = stepLabel ? ` (${stepLabel})` : "";

  if (actionName === "reset" && prevState.phase !== "running") {
    for (const a of ACCOUNTS) {
      tracker.completedByLane[a.id] = [];
      tracker.outstandingByLane[a.id] = new Set(laneIds(nextState, a.id));
    }
  } else if (nextState !== prevState) {
    const justCompleted = nextState.justCompleted || [];
    const completedThisStep = Object.fromEntries(ACCOUNTS.map(a => [a.id, new Set()]));
    for (const ev of justCompleted) {
      const history = tracker.completedByLane[ev.laneId];
      assert.ok(history, `unknown lane ${ev.laneId}${ctx}`);
      if (history.length > 0) {
        assert.ok(ev.id > history.at(-1), `lane ${ev.laneId} completed out of order: ${history.at(-1)} -> ${ev.id}${ctx}`);
      }
      assert.equal(history.includes(ev.id), false, `lane ${ev.laneId} duplicated completion of ${ev.id}${ctx}`);
      history.push(ev.id);
      completedThisStep[ev.laneId].add(ev.id);
    }

    // B2 invariant: no outstanding message ever disappears (every prior pending ID is either still pending or just completed).
    for (const a of ACCOUNTS) {
      const nextPending = new Set(laneIds(nextState, a.id));
      for (const oldId of tracker.outstandingByLane[a.id]) {
        assert.ok(
          nextPending.has(oldId) || completedThisStep[a.id].has(oldId),
          `lane ${a.id} dropped pending message ${oldId} on ${actionName}${ctx}`
        );
      }
      tracker.outstandingByLane[a.id] = nextPending;
    }
  }

  // Core invariants after every step.
  for (const a of ACCOUNTS) {
    const lane = nextState.lanes[a.id];
    const history = tracker.completedByLane[a.id];
    assert.equal(lane.completedCount, history.length, `lane ${a.id} completedCount mismatch${ctx}`);
    assert.equal(lane.lastCompletedId, history.length ? history.at(-1) : 0, `lane ${a.id} lastCompletedId mismatch${ctx}`);
    assert.equal("completedIds" in lane, false, `prod state must not keep growing completedIds array${ctx}`);

    // Ascending IDs within lane messages.
    for (let i = 1; i < lane.messages.length; i++) {
      assert.ok(lane.messages[i].id > lane.messages[i - 1].id, `lane ${a.id} messages out of ID order${ctx}`);
    }

    // Only Account 1042 ever holds failed or deferred messages.
    if (a.id !== FEATURED_ACCOUNT_ID) {
      for (const msg of lane.messages) {
        assert.notEqual(msg.status, "failed", `lane ${a.id} must never fail${ctx}`);
        assert.notEqual(msg.status, "deferred", `lane ${a.id} must never defer${ctx}`);
      }
    }
  }

  // Featured lane phase consistency.
  const featured = nextState.lanes[FEATURED_ACCOUNT_ID];
  const pending1042 = featured.messages.filter(m => m.status !== "completed");
  const deferred1042 = featured.messages.filter(m => m.status === "deferred");
  assert.ok(deferred1042.length <= MAX_DEFERRED, `deferred count exceeded MAX_DEFERRED${ctx}`);

  if (nextState.phase === "failed") {
    assert.ok(pending1042.length >= 2, `failed 1042 must have failed + waiting message${ctx}`);
    assert.equal(pending1042[0].status, "failed", `oldest pending on failed 1042 must be failed${ctx}`);
    for (let i = 1; i < pending1042.length; i++) {
      assert.equal(pending1042[i].status, "deferred", `trailing pending ${i} on failed 1042 must be deferred${ctx}`);
    }
  } else if (nextState.phase === "replaying") {
    assert.ok(pending1042.length >= 1, `replaying 1042 must have active replay item${ctx}`);
    assert.equal(pending1042[0].status, "moving", `head of replaying 1042 must be moving${ctx}`);
    for (let i = 1; i < pending1042.length; i++) {
      assert.equal(pending1042[i].status, "deferred", `trailing replaying item ${i} must be deferred${ctx}`);
    }
  } else if (nextState.phase === "recovered") {
    assert.equal(pending1042.length, 0, `recovered 1042 must have zero pending messages${ctx}`);
  }

  const c = controls(nextState);
  assert.equal(c.failEnabled, nextState.phase === "running" || nextState.phase === "recovered");
  assert.equal(
    c.resubmitEnabled,
    nextState.phase === "failed" ||
      (nextState.phase === "replaying" && (nextState.reducedMotion || nextState.userPaused))
  );
  assert.equal(c.resetEnabled, nextState.phase !== "running");
}

test("initial state starts all counters at zero with cleared sample names and constant state shape", () => {
  const state = createInitialState();
  assert.equal(state.phase, "running");
  assert.equal(FEATURED_ACCOUNT_ID, 1042);
  assert.deepEqual(
    ACCOUNTS.map(a => a.name),
    ["Contoso", "Northwind", "Fabrikam", "Proseware", "Tailspin", "Litware", "Woodgrove"]
  );
  for (const a of ACCOUNTS) {
    assert.equal(state.lanes[a.id].completedCount, 0);
    assert.equal(state.lanes[a.id].lastCompletedId, 0);
    assert.equal("completedIds" in state.lanes[a.id], false);
  }
});

test("B2: failing takes the oldest pending message on 1042 and preserves every in-flight message across transitions", () => {
  let state = createInitialState();
  const tracker = createTracker(state);

  // Advance a bit so messages have real progress, then fail.
  for (let i = 0; i < 6; i++) {
    const next = tick(state, 100);
    recordAndCheck(tracker, state, next, "tick", `pre-fail ${i}`);
    state = next;
  }

  const pendingBefore = state.lanes[1042].messages.filter(m => m.status !== "completed");
  assert.ok(pendingBefore.length >= 2);
  const oldestId = pendingBefore[0].id;
  const secondId = pendingBefore[1].id;

  const failedState = fail(state);
  recordAndCheck(tracker, state, failedState, "fail", "fail preserves pending");
  state = failedState;

  const pendingAfter = state.lanes[1042].messages.filter(m => m.status !== "completed");
  assert.equal(pendingAfter[0].id, oldestId, "oldest pending message must become 01 Failed");
  assert.equal(pendingAfter[0].status, "failed");
  assert.equal(pendingAfter[0].seq, "01");
  assert.equal(pendingAfter[1].id, secondId, "second pending message must wait as 02 Deferred");
  assert.equal(pendingAfter[1].status, "deferred");
  assert.equal(pendingAfter[1].seq, "02");

  // Wait for post-failure arrivals (03 and 04) up to MAX_DEFERRED (3 waiting).
  for (let i = 0; i < 50; i++) {
    const next = tick(state, 100);
    recordAndCheck(tracker, state, next, "tick", `failed arrival ${i}`);
    state = next;
  }
  const queued = state.lanes[1042].messages.filter(m => m.status !== "completed");
  assert.equal(queued.length, 1 + MAX_DEFERRED);
  assert.deepEqual(queued.map(m => m.seq), ["01", "02", "03", "04"]);

  // Resubmit replays 01, 02, 03, 04 one at a time until the last completes.
  let next = resubmit(state);
  recordAndCheck(tracker, state, next, "resubmit", "start replay");
  state = next;
  assert.equal(state.phase, "replaying");

  for (let step = 1; step <= 3; step++) {
    next = tick(state, REPLAY_STEP_MS);
    recordAndCheck(tracker, state, next, "tick", `replay ${step}/4`);
    state = next;
    assert.equal(state.phase, "replaying", `must stay replaying after ${step}/4`);
  }

  next = tick(state, REPLAY_STEP_MS);
  recordAndCheck(tracker, state, next, "tick", "replay 4/4");
  state = next;
  assert.equal(state.phase, "recovered");

  // After ~3 s in recovered, 1042 resumes normal moving traffic without losing count
  // and restores the normal status sentence silently (announcementSeq does not increment).
  const recoveredCount = state.lanes[1042].completedCount;
  const seqAtRecovered = state.announcementSeq;
  for (let ms = 0; ms < RECOVERY_RESUME_MS + 200; ms += 100) {
    next = tick(state, 100);
    recordAndCheck(tracker, state, next, "tick", `resume ${ms}`);
    state = next;
  }
  assert.equal(state.phase, "running");
  assert.ok(state.lanes[1042].completedCount >= recoveredCount);
  assert.equal(state.announcement, "Each account's session keeps its messages in order.");
  assert.equal(state.announcementSeq, seqAtRecovered, "silent resume must not re-announce as news");
});

test("B3: state size stays constant after 10,000 completions", () => {
  let state = createInitialState();
  const baseSize = JSON.stringify(state).length;
  let totalCompleted = 0;

  while (totalCompleted < 10000) {
    state = tick(state, 500);
    totalCompleted = ACCOUNTS.reduce((sum, a) => sum + state.lanes[a.id].completedCount, 0);
  }

  const afterSize = JSON.stringify(state).length;
  assert.ok(totalCompleted >= 10000);
  // Only integer digit width changes slightly; no unbounded arrays exist.
  assert.ok(
    afterSize < baseSize * 1.5 + 400,
    `state grew unexpectedly after ${totalCompleted} completions: ${baseSize} -> ${afterSize} bytes`
  );
  for (const a of ACCOUNTS) {
    assert.ok(state.lanes[a.id].messages.length <= 5, `lane ${a.id} message array bounded`);
  }
});

test("B5 & B6: reduced motion and user pause preserve real counters/messages and allow step-by-step fail/resubmit", () => {
  let state = createInitialState();
  const tracker = createTracker(state);

  // Run until several real completions accumulate.
  for (let i = 0; i < 40; i++) {
    const next = tick(state, 100);
    recordAndCheck(tracker, state, next, "tick", `warmup ${i}`);
    state = next;
  }
  const countsBefore = Object.fromEntries(ACCOUNTS.map(a => [a.id, state.lanes[a.id].completedCount]));
  assert.ok(countsBefore[1043] >= 1);

  // Toggling reducedMotion back and forth changes zero messages and zero counters.
  let next = setReducedMotion(state, true);
  recordAndCheck(tracker, state, next, "reducedMotion-on");
  state = next;
  assert.deepEqual(Object.fromEntries(ACCOUNTS.map(a => [a.id, state.lanes[a.id].completedCount])), countsBefore);
  assert.equal(tick(state, 5000), state, "reducedMotion freezes time");

  next = setReducedMotion(state, false);
  recordAndCheck(tracker, state, next, "reducedMotion-off");
  state = next;
  assert.deepEqual(Object.fromEntries(ACCOUNTS.map(a => [a.id, state.lanes[a.id].completedCount])), countsBefore);

  // User Pause freezes motion, keeps Reset/Fail/Resubmit working step-by-step.
  next = setUserPaused(state, true);
  recordAndCheck(tracker, state, next, "userPause-on");
  state = next;
  assert.equal(tick(state, 5000), state, "user pause freezes time");

  next = fail(state);
  recordAndCheck(tracker, state, next, "fail-while-paused");
  state = next;
  assert.equal(state.phase, "failed");
  assert.equal(tick(state, POST_FAIL_ARRIVAL_MS * 3), state, "paused failed state does not auto-arrive");

  next = resubmit(state);
  recordAndCheck(tracker, state, next, "resubmit-while-paused");
  state = next;
  assert.equal(state.phase, "recovered", "resubmit while paused steps straight to recovered like still mode");
  assert.equal(state.userPaused, true);

  next = reset(state);
  recordAndCheck(tracker, state, next, "reset");
  state = next;
  assert.equal(state.phase, "running");
  assert.equal(state.userPaused, true, "reset preserves visitor pause state");
  assert.doesNotMatch(state.announcement, /moving/i, "reset sentence must be motion-neutral");
});

test("B5: enabling reduced motion mid-replay (live, paused, or hidden) never completes messages; Resubmit finishes in order", () => {
  for (const mode of ["live", "userPaused", "autoPaused"]) {
    let state = createInitialState();
    const tracker = createTracker(state);
    let next = fail(state);
    recordAndCheck(tracker, state, next, "fail", `${mode}:fail`);
    state = next;

    // Wait for 4 messages (01..04), then start replay and let only 01 complete.
    for (let i = 0; i < 25; i++) {
      next = tick(state, 100);
      recordAndCheck(tracker, state, next, "tick", `${mode}:arrive-${i}`);
      state = next;
    }
    next = resubmit(state);
    recordAndCheck(tracker, state, next, "resubmit", `${mode}:start`);
    state = next;
    next = tick(state, REPLAY_STEP_MS);
    recordAndCheck(tracker, state, next, "tick", `${mode}:step1`);
    state = next;
    assert.equal(state.phase, "replaying");
    const countAfterOne = state.lanes[1042].completedCount;

    if (mode === "userPaused") {
      next = setUserPaused(state, true);
      recordAndCheck(tracker, state, next, "userPause", `${mode}:pause`);
      state = next;
    } else if (mode === "autoPaused") {
      next = setAutoPaused(state, true);
      recordAndCheck(tracker, state, next, "autoPause", `${mode}:hide`);
      state = next;
    }

    // Enabling reducedMotion must NOT complete remaining messages or change counts.
    next = setReducedMotion(state, true);
    recordAndCheck(tracker, state, next, "reducedMotion-on", `${mode}:rm`);
    state = next;
    assert.equal(state.phase, "replaying", `${mode}: phase must stay replaying`);
    assert.equal(state.lanes[1042].completedCount, countAfterOne, `${mode}: count must not jump`);
    assert.equal(controls(state).resubmitEnabled, true, `${mode}: Resubmit must be enabled to finish still replay`);

    // Clicking Resubmit finishes the rest in FIFO order -> recovered.
    next = resubmit(state);
    recordAndCheck(tracker, state, next, "resubmit-finish", `${mode}:finish`);
    state = next;
    assert.equal(state.phase, "recovered");
    assert.equal(state.lanes[1042].completedCount, countAfterOne + 3);
  }
});

test("SHOULD 3 & 5: hidden desktop-only lanes stand still; reset during replay and duplicate clicks do no harm", () => {
  // Hidden desktop-only lanes accumulate 0 completions while hidden and keep exact IDs/progress.
  let hidden = createInitialState({ hideDesktopOnly: true });
  const hiddenIdsBefore = Object.fromEntries(
    ACCOUNTS.filter(a => a.desktopOnly).map(a => [a.id, hidden.lanes[a.id].messages.map(m => ({ id: m.id, progress: m.progress }))])
  );
  for (let i = 0; i < 30; i++) hidden = tick(hidden, 100);
  for (const a of ACCOUNTS.filter(x => x.desktopOnly)) {
    assert.equal(hidden.lanes[a.id].completedCount, 0, `hidden lane ${a.id} must not complete`);
    assert.deepEqual(
      hidden.lanes[a.id].messages.map(m => ({ id: m.id, progress: m.progress })),
      hiddenIdsBefore[a.id],
      `hidden lane ${a.id} must preserve IDs and progress`
    );
  }
  assert.ok(hidden.lanes[1043].completedCount > 0, "visible phone lanes keep completing");
  hidden = setHideDesktopOnly(hidden, false);
  for (let i = 0; i < 30; i++) hidden = tick(hidden, 100);
  assert.ok(hidden.lanes[1041].completedCount > 0, "unhidden lane resumes completing");

  // Duplicate clicks and reset during replay.
  let state = createInitialState();
  assert.equal(reset(state), state, "reset in running is a no-op");
  assert.equal(resubmit(state), state, "resubmit in running is a no-op");
  state = fail(state);
  assert.equal(fail(state), state, "duplicate fail is a no-op");
  state = resubmit(state);
  assert.equal(state.phase, "replaying");
  assert.equal(fail(state), state, "fail during replay is a no-op");
  assert.equal(resubmit(state), state, "duplicate resubmit during live replay is a no-op");
  state = reset(state);
  assert.equal(state.phase, "running");
  assert.equal(state.lanes[1042].completedCount, 0);
});

test("another visible lane completes within 2s after failure and holds completed badge visible for ~1s", () => {
  let state = createInitialState();
  state = fail(state);
  const phoneOtherIds = [1043, 1044];
  const before = phoneOtherIds.reduce((sum, id) => sum + state.lanes[id].completedCount, 0);
  let sawHeldCompleted = false;

  for (let i = 0; i < 20; i++) {
    state = tick(state, 100);
    for (const id of phoneOtherIds) {
      for (const msg of state.lanes[id].messages) {
        if (msg.status === "completed" && msg.completedAgeMs >= COMPLETED_HOLD_MS - 200) {
          sawHeldCompleted = true;
        }
      }
    }
  }
  const after = phoneOtherIds.reduce((sum, id) => sum + state.lanes[id].completedCount, 0);
  assert.ok(after > before, "expected another visible phone lane to complete within 2s");
  assert.ok(sawHeldCompleted, "expected completed badge to stay visible for ~1s");
});

test("seeded random sequence (LCG) holds all invariants including B2 message preservation after every step", () => {
  // Park-Miller linear congruential generator with fixed seed.
  let seed = 133742;
  const nextRand = () => {
    seed = (seed * 16807) % 2147483647;
    return (seed - 1) / 2147483646;
  };

  let state = createInitialState();
  const tracker = createTracker(state);
  const seenPhases = new Set([state.phase]);
  let sawPostFailArrival = false;
  let sawResetDuringReplay = false;
  let sawUserPause = false;

  for (let step = 0; step < 1000; step++) {
    const r = nextRand();
    let action = "tick";
    let next;
    if (r < 0.56) {
      const dt = [16, 50, 120, 250, 600, 1400][Math.floor(nextRand() * 6)];
      next = tick(state, dt);
    } else if (r < 0.68) {
      action = "fail";
      next = fail(state);
    } else if (r < 0.78) {
      action = "resubmit";
      next = resubmit(state);
    } else if (r < 0.85) {
      action = "reset";
      if (state.phase === "replaying") sawResetDuringReplay = true;
      next = reset(state);
    } else if (r < 0.91) {
      action = "userPause";
      const p = nextRand() < 0.25;
      if (p) sawUserPause = true;
      next = setUserPaused(state, p);
    } else if (r < 0.96) {
      action = "autoPause";
      next = setAutoPaused(state, nextRand() < 0.2);
    } else {
      action = "reducedMotion";
      next = setReducedMotion(state, nextRand() < 0.15);
    }

    recordAndCheck(tracker, state, next, action, `step ${step} (${action})`);
    state = next;
    seenPhases.add(state.phase);
    if (state.lanes[1042].messages.filter(m => m.status === "deferred").length >= 3) {
      sawPostFailArrival = true;
    }
  }

  assert.ok(seenPhases.has("running"));
  assert.ok(seenPhases.has("failed"));
  assert.ok(seenPhases.has("replaying"));
  assert.ok(seenPhases.has("recovered"));
  assert.ok(sawPostFailArrival, "random sequence should exercise post-failure arrivals");
  assert.ok(sawResetDuringReplay, "random sequence should exercise reset during replay");
  assert.ok(sawUserPause, "random sequence should exercise visitor pause");
});

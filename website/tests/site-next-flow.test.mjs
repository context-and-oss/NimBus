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
  createInitialState,
  controls,
  fail,
  resubmit,
  reset,
  tick,
  setPaused,
  setReducedMotion,
} = flow;

function assertInvariants(state, stepLabel = "") {
  const ctx = stepLabel ? ` (${stepLabel})` : "";

  for (const account of ACCOUNTS) {
    const lane = state.lanes[account.id];
    assert.ok(lane, `missing lane ${account.id}${ctx}`);

    // Invariant 1: Order is kept (completedIds strictly ascending per lane).
    for (let i = 1; i < lane.completedIds.length; i++) {
      assert.ok(
        lane.completedIds[i] > lane.completedIds[i - 1],
        `lane ${account.id} completed out of order: ${lane.completedIds[i - 1]} -> ${lane.completedIds[i]}${ctx}`
      );
    }

    // Invariant 3: Every message is completed at most once; counter matches unique completed IDs.
    const completedSet = new Set(lane.completedIds);
    assert.equal(
      completedSet.size,
      lane.completedIds.length,
      `lane ${account.id} has duplicate completed IDs${ctx}`
    );
    assert.equal(
      lane.completedCount,
      lane.completedIds.length,
      `lane ${account.id} completedCount does not match completedIds.length${ctx}`
    );

    const activeMsgs =
      account.id === FEATURED_ACCOUNT_ID && state.incident
        ? state.incident.queue
        : lane.messages;

    for (const msg of activeMsgs) {
      if (msg.status !== "completed") {
        assert.equal(
          completedSet.has(msg.id),
          false,
          `lane ${account.id} non-completed message ${msg.id} already in completedIds${ctx}`
        );
      } else if (account.id === FEATURED_ACCOUNT_ID && state.incident) {
        assert.equal(
          completedSet.has(msg.id),
          true,
          `incident completed message ${msg.id} missing from completedIds${ctx}`
        );
      }
    }

    // Invariant 2: Only the failed account (#1042) ever waits (failed or deferred).
    if (account.id !== FEATURED_ACCOUNT_ID) {
      for (const msg of lane.messages) {
        assert.notEqual(msg.status, "failed", `non-featured lane ${account.id} must never fail${ctx}`);
        assert.notEqual(msg.status, "deferred", `non-featured lane ${account.id} must never defer${ctx}`);
      }
    }
  }

  // Incident queue order and phase consistency.
  if (state.phase === "running") {
    assert.equal(state.incident, null, `running phase must not hold an incident${ctx}`);
  } else {
    assert.ok(state.incident && state.incident.queue.length >= 2, `phase ${state.phase} needs an incident queue${ctx}`);
    const queue = state.incident.queue;
    for (let i = 1; i < queue.length; i++) {
      assert.ok(queue[i].id > queue[i - 1].id, `incident queue IDs must increase${ctx}`);
    }
    const deferredCount = queue.filter(m => m.status === "deferred").length;
    assert.ok(deferredCount <= MAX_DEFERRED, `deferred count ${deferredCount} exceeded MAX_DEFERRED${ctx}`);

    if (state.phase === "failed") {
      assert.equal(queue[0].status, "failed", `head of failed queue must be failed${ctx}`);
      for (let i = 1; i < queue.length; i++) {
        assert.equal(queue[i].status, "deferred", `trailing queue item ${i} must be deferred${ctx}`);
      }
    } else if (state.phase === "replaying") {
      const idx = state.incident.replayIndex;
      assert.ok(idx >= 0 && idx < queue.length, `replayIndex ${idx} out of range${ctx}`);
      for (let i = 0; i < queue.length; i++) {
        const expected = i < idx ? "completed" : i === idx ? "moving" : "deferred";
        assert.equal(queue[i].status, expected, `replaying item ${i} status mismatch${ctx}`);
      }
    } else if (state.phase === "recovered") {
      for (let i = 0; i < queue.length; i++) {
        assert.equal(queue[i].status, "completed", `recovered item ${i} must be completed${ctx}`);
      }
    }
  }

  // Invariant 4: Controls match phase; Reset stays available during replaying.
  const c = controls(state);
  assert.equal(c.failEnabled, state.phase === "running" || state.phase === "recovered");
  assert.equal(c.resubmitEnabled, state.phase === "failed");
  assert.equal(c.resetEnabled, state.phase !== "running");
}

test("initial state starts all counters at zero with cleared sample account names", () => {
  const state = createInitialState();
  assert.equal(state.phase, "running");
  assert.equal(FEATURED_ACCOUNT_ID, 1042);
  assert.deepEqual(
    ACCOUNTS.map(a => a.name),
    ["Contoso", "Northwind", "Fabrikam", "Proseware", "Tailspin", "Litware", "Woodgrove"]
  );
  for (const account of ACCOUNTS) {
    assert.equal(state.lanes[account.id].completedCount, 0);
    assert.equal(state.lanes[account.id].completedIds.length, 0);
  }
  assertInvariants(state, "initial");
});

test("post-failure arrivals wait behind earlier deferred messages and replay in order until the last completes", () => {
  let state = createInitialState();
  state = fail(state);
  assert.equal(state.phase, "failed");
  assert.equal(state.incident.queue.length, 3);
  assertInvariants(state, "right after fail");

  // Tick enough for a new message to arrive after the failure on #1042 while other lanes keep completing.
  const otherBefore = state.lanes[1043].completedCount;
  for (let i = 0; i < 60; i++) {
    state = tick(state, 100);
    assertInvariants(state, `failed tick ${i}`);
  }
  assert.ok(state.lanes[1043].completedCount > otherBefore, "other accounts must keep completing while 1042 is blocked");
  assert.equal(state.incident.queue.length, 1 + MAX_DEFERRED, "arrivals stop cleanly at MAX_DEFERRED waiting messages");
  assert.equal(state.incident.queue.at(-1).status, "deferred");
  assert.equal(state.incident.queue.at(-1).seq, "04");

  // Extra ticking does not add beyond MAX_DEFERRED.
  for (let i = 0; i < 40; i++) {
    state = tick(state, 100);
  }
  assert.equal(state.incident.queue.length, 1 + MAX_DEFERRED);

  // Resubmit replays 01, 02, 03, 04 one at a time — NOT recovered after the 3rd!
  const beforeReplayCount = state.lanes[FEATURED_ACCOUNT_ID].completedCount;
  state = resubmit(state);
  assert.equal(state.phase, "replaying");
  assert.equal(controls(state).resetEnabled, true, "Reset must remain available while replaying");
  assert.match(state.announcement, /ERP is answering again/i);
  assertInvariants(state, "resubmit start");

  // After 3 steps (01, 02, 03), 04 is still moving and phase is still replaying.
  for (let step = 1; step <= 3; step++) {
    state = tick(state, REPLAY_STEP_MS);
    assert.equal(state.phase, "replaying", `must still be replaying after ${step}/4`);
    assert.equal(state.lanes[FEATURED_ACCOUNT_ID].completedCount, beforeReplayCount + step);
    assertInvariants(state, `replay step ${step}`);
  }

  // Only when the 4th (last waiting) message completes does the state reach recovered.
  state = tick(state, REPLAY_STEP_MS);
  assert.equal(state.phase, "recovered");
  assert.equal(state.lanes[FEATURED_ACCOUNT_ID].completedCount, beforeReplayCount + 4);
  assert.match(state.announcement, /ERP answered again/i);
  assertInvariants(state, "recovered after 4th");
});

test("resubmit before any post-failure arrival recovers when the 3rd message completes", () => {
  let state = createInitialState();
  state = fail(state);
  assert.equal(state.incident.queue.length, 3);
  state = resubmit(state);
  state = tick(state, REPLAY_STEP_MS);
  assert.equal(state.phase, "replaying");
  state = tick(state, REPLAY_STEP_MS);
  assert.equal(state.phase, "replaying");
  state = tick(state, REPLAY_STEP_MS);
  assert.equal(state.phase, "recovered");
  assertInvariants(state, "recovered with 3");
});

test("reset works during replaying and repeated clicks do no harm", () => {
  let state = createInitialState();
  // Repeated reset / resubmit in running are no-ops.
  assert.equal(reset(state), state);
  assert.equal(resubmit(state), state);

  state = fail(state);
  // Repeated fail while failed is a no-op.
  assert.equal(fail(state), state);

  state = resubmit(state);
  assert.equal(state.phase, "replaying");
  // Repeated fail / resubmit while replaying are no-ops.
  assert.equal(fail(state), state);
  assert.equal(resubmit(state), state);

  // Reset while replaying succeeds cleanly.
  state = reset(state);
  assert.equal(state.phase, "running");
  assert.equal(state.incident, null);
  for (const account of ACCOUNTS) {
    assert.equal(state.lanes[account.id].completedCount, 0);
  }
  assertInvariants(state, "after reset during replay");
});

test("paused state freezes motion, arrivals, and replay; reduced motion uses 3 static steps", () => {
  let state = createInitialState();
  state = setPaused(state, true);
  const frozenRunning = tick(state, 5000);
  assert.equal(frozenRunning, state);

  state = fail(state);
  const frozenFailed = tick(state, POST_FAIL_ARRIVAL_MS * 3);
  assert.equal(frozenFailed, state);

  state = resubmit(state);
  const frozenReplaying = tick(state, REPLAY_STEP_MS * 5);
  assert.equal(frozenReplaying, state);

  // Reduced motion completes all queued messages in order immediately on resubmit.
  let rm = createInitialState({ reducedMotion: true });
  rm = fail(rm);
  assert.equal(rm.phase, "failed");
  rm = resubmit(rm);
  assert.equal(rm.phase, "recovered");
  assert.equal(rm.lanes[FEATURED_ACCOUNT_ID].completedCount, 3);
  assertInvariants(rm, "reduced motion recovered");
  rm = reset(rm);
  assert.equal(rm.phase, "running");
  assertInvariants(rm, "reduced motion reset");
});

test("seeded random sequence of clicks and time steps holds all four invariants after every step", () => {
  // Deterministic Mulberry32 PRNG with fixed seed.
  let seed = 0x4e696d42;
  const nextRand = () => {
    seed = (seed + 0x6d2b79f5) | 0;
    let t = Math.imul(seed ^ (seed >>> 15), 1 | seed);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };

  let state = createInitialState();
  const seenPhases = new Set([state.phase]);
  let sawPostFailArrival = false;
  let sawResetDuringReplay = false;

  for (let step = 0; step < 600; step++) {
    const r = nextRand();
    if (r < 0.45) {
      const dt = [16, 50, 120, 250, 500, 1200][Math.floor(nextRand() * 6)];
      state = tick(state, dt);
    } else if (r < 0.62) {
      state = fail(state);
    } else if (r < 0.78) {
      state = resubmit(state);
    } else if (r < 0.88) {
      if (state.phase === "replaying") sawResetDuringReplay = true;
      state = reset(state);
    } else if (r < 0.94) {
      state = setPaused(state, nextRand() < 0.35);
    } else {
      state = setReducedMotion(state, nextRand() < 0.2);
    }

    seenPhases.add(state.phase);
    if (state.incident && state.incident.queue.length > 3) sawPostFailArrival = true;
    assertInvariants(state, `seed step ${step}, phase=${state.phase}`);
  }

  assert.ok(seenPhases.has("running"));
  assert.ok(seenPhases.has("failed"));
  assert.ok(seenPhases.has("replaying"));
  assert.ok(seenPhases.has("recovered"));
  assert.ok(sawPostFailArrival, "random sequence should exercise post-failure arrival");
  assert.ok(sawResetDuringReplay, "random sequence should exercise reset during replay");
});

test("another visible lane completes within 2s after failure and holds completed badge visible for ~1s", () => {
  for (const isPhone of [false, true]) {
    let state = createInitialState({ isPhone });
    state = fail(state);
    const visibleOtherIds = ACCOUNTS.filter(a => a.id !== FEATURED_ACCOUNT_ID && (!isPhone || !a.desktopOnly)).map(a => a.id);
    const before = visibleOtherIds.reduce((sum, id) => sum + state.lanes[id].completedCount, 0);

    let sawHeldCompleted = false;
    for (let i = 0; i < 20; i++) {
      state = tick(state, 100);
      for (const id of visibleOtherIds) {
        for (const msg of state.lanes[id].messages) {
          if (msg.status === "completed" && msg.completedAgeMs >= COMPLETED_HOLD_MS - 200) {
            sawHeldCompleted = true;
          }
        }
      }
      assertInvariants(state, `visible completion phone=${isPhone} tick=${i}`);
    }

    const after = visibleOtherIds.reduce((sum, id) => sum + state.lanes[id].completedCount, 0);
    assert.ok(after > before, `expected another lane to complete within 2s (isPhone=${isPhone})`);
    assert.ok(sawHeldCompleted, `expected a completed message to stay visible for ~1s (isPhone=${isPhone})`);
  }
});

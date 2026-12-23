import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
} from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { ToastProvider } from "components/ui";
import { invalidateAccess } from "hooks/use-access";
import {
  getCachedEndpointStatusCounts,
  resetEndpointStatusStoreForTests,
} from "lib/endpoint-status-store";
import EndpointsList from "./endpoints-list";

// These tests use the real table and its real checkboxes. Every request for
// counts after the initial load waits until the test settles it.

const FILTER_STORAGE_KEY = "endpointFilters";
const OPENED_WITH: Record<string, number> = { Alpha: 5, Beta: 6, Gamma: 7 };

type Counts = Record<string, number>;
type Held = {
  ids: string[];
  answer: (failed: Counts) => void;
  send: (body: unknown) => void;
  fail: () => void;
};

let reveals: Held[];
let rowReads: Held[];
let toggles: Held[];
let disabled: string[] = [];

const row = (id: string, failedCount: number) => ({
  endpointId: id,
  failedCount,
  deferredCount: 0,
  pendingCount: 0,
  subscriptionStatus: disabled.includes(id) ? "disabled" : "active",
});
const rows = (failed: Counts) =>
  Object.entries(failed).map(([id, count]) => row(id, count));
const json = (body: unknown) => new Response(JSON.stringify(body));

const hold = (list: Held[], ids: string[], single = false) =>
  new Promise<Response>((resolve) => {
    list.push({
      ids,
      answer: (failed) =>
        resolve(json(single ? rows(failed)[0] : rows(failed))),
      send: (body) => resolve(json(body)),
      fail: () => resolve(new Response("", { status: 503 })),
    });
  });

const settle = (...answers: Array<() => void>) =>
  act(async () => {
    answers.forEach((send) => send());
    await new Promise((resolve) => setTimeout(resolve, 0));
  });

const box = (id: string) => screen.getByLabelText<HTMLInputElement>(id);
const click = (id: string) => fireEvent.click(box(id));
const savedFilter = () => window.localStorage.getItem(FILTER_STORAGE_KEY);
const tableRow = (id: string) =>
  screen
    .getAllByRole<HTMLTableRowElement>("row")
    .find((r) => r.cells[0].textContent?.startsWith(id));
const shown = () =>
  Object.keys(OPENED_WITH).filter((id) => tableRow(id) !== undefined);
/** What the Failed cell shows: a number, "…" while loading, "—" when unavailable. */
const failed = (id: string) =>
  tableRow(id)?.cells[1].textContent?.replace(/[A-Za-z ]/g, "");
const switchOf = (id: string) =>
  screen.queryByRole("switch", { name: new RegExp(`able ${id}$`) });

const open = async (filter = "Alpha") => {
  window.localStorage.setItem(FILTER_STORAGE_KEY, filter);
  const view = render(
    <ToastProvider>
      <MemoryRouter>
        <EndpointsList />
      </MemoryRouter>
    </ToastProvider>,
  );
  await waitFor(() => expect(tableRow(filter.split(",")[0])).toBeDefined());
  fireEvent.click(screen.getByRole("button", { name: /Filter Endpoints/i }));
  return view;
};

beforeEach(() => {
  resetEndpointStatusStoreForTests();
  invalidateAccess();
  window.localStorage.clear();
  reveals = [];
  rowReads = [];
  toggles = [];
  disabled = [];
  const fetchMock = vi.fn((url: RequestInfo | URL, init?: RequestInit) => {
    const path = String(url);
    const post = init?.method === "POST";
    if (path.endsWith("/api/v1/endpoint/status/count")) {
      return post
        ? hold(reveals, JSON.parse(String(init?.body)) as string[])
        : Promise.resolve(json(rows(OPENED_WITH)));
    }
    const single = /\/endpoint\/(\w+)\/status\/count$/.exec(path);
    if (single) return hold(rowReads, [single[1]], true);
    const toggle = /\/endpoint\/(\w+)\/subscriptionstatus$/.exec(path);
    if (toggle) return hold(toggles, [toggle[1]]);
    if (path.endsWith("/access-control/me")) {
      return Promise.resolve(json({ siteRole: "owner" }));
    }
    return Promise.resolve(json([]));
  });
  vi.stubGlobal("fetch", fetchMock);
  window.fetch = fetchMock as unknown as typeof fetch;
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  resetEndpointStatusStoreForTests();
  invalidateAccess();
});

describe("EndpointsList when a click reveals endpoints", () => {
  it("takes the tick at once and shows the endpoint as loading, never with old counts", async () => {
    await open();

    click("Beta");

    expect(box("Beta").checked).toBe(true);
    expect(savedFilter()).toBe("Alpha,Beta");
    expect(shown()).toEqual(["Alpha", "Beta"]);
    const cells = [...tableRow("Beta")!.cells].map((c) => c.textContent);
    expect(cells).toEqual([
      "Beta",
      "…Loading",
      "…Loading",
      "…Loading",
      "",
      "",
      "",
    ]);
    expect(switchOf("Beta")).toBeNull();
    expect(failed("Alpha")).toBe("5");

    expect(reveals.map((r) => r.ids)).toEqual([["Beta"]]);
    await settle(() => reveals[0].answer({ Beta: 8 }));
    expect(failed("Beta")).toBe("8");
    expect(switchOf("Beta")).not.toBeNull();
  });

  it("undoes a tick with a second click before the answer", async () => {
    await open();

    click("Beta");
    click("Beta");

    expect(box("Beta").checked).toBe(false);
    expect(savedFilter()).toBe("Alpha");
    await settle(() => reveals[0].answer({ Beta: 8 }));
    expect(box("Beta").checked).toBe(false);
    expect(shown()).toEqual(["Alpha"]);
    expect(savedFilter()).toBe("Alpha");
    expect(reveals).toHaveLength(1);
  });

  it("asks for all hidden endpoints when the last tick is removed", async () => {
    await open();

    click("Alpha");

    expect(savedFilter()).toBeNull();
    expect(reveals.map((r) => r.ids)).toEqual([["Beta", "Gamma"]]);
    expect(["Alpha", "Beta", "Gamma"].map(failed)).toEqual(["5", "…", "…"]);
    await settle(() => reveals[0].answer({ Gamma: 9, Beta: 8 }));
    expect(["Alpha", "Beta", "Gamma"].map(failed)).toEqual(["5", "8", "9"]);
  });

  it("asks nothing when a click only hides endpoints", async () => {
    window.localStorage.clear();
    await open("Alpha,Beta");

    click("Beta");

    expect(shown()).toEqual(["Alpha"]);
    expect(reveals).toHaveLength(0);
  });

  it("swaps the selection from one endpoint to another", async () => {
    await open();

    click("Beta");
    click("Alpha");

    expect(shown()).toEqual(["Beta"]);
    expect(savedFilter()).toBe("Beta");
    expect(reveals.map((r) => r.ids)).toEqual([["Beta"]]);
    await settle(() => reveals[0].answer({ Beta: 8 }));
    expect(failed("Beta")).toBe("8");
  });

  it("keeps two ticks that are answered in one go, each with its own counts", async () => {
    await open();

    click("Beta");
    click("Gamma");
    await settle(
      () => reveals[1].answer({ Gamma: 9 }),
      () => reveals[0].answer({ Beta: 8 }),
    );

    expect(savedFilter()).toBe("Alpha,Beta,Gamma");
    expect(["Alpha", "Beta", "Gamma"].map(failed)).toEqual(["5", "8", "9"]);
  });

  it("keeps the tick when the page is left before the answer and writes nothing afterwards", async () => {
    const view = await open();
    click("Beta");
    expect(savedFilter()).toBe("Alpha,Beta");

    view.unmount();
    window.localStorage.setItem(FILTER_STORAGE_KEY, "Gamma");
    await settle(() => reveals[0].answer({ Beta: 8 }));

    expect(savedFilter()).toBe("Gamma");
  });
});

describe("EndpointsList when the counts of a revealed endpoint cannot be read", () => {
  const cases: Array<[string, (request: Held) => void]> = [
    ["the request fails", (r) => r.fail()],
    ["the answer leaves it out", (r) => r.answer({})],
    ["the answer is not a list", (r) => r.send({})],
    ["the answer has an empty entry", (r) => r.send([null])],
  ];

  it.each(cases)(
    "shows it as unavailable, keeps the tick and asks again on the next click when %s",
    async (_, settleRequest) => {
      await open();
      click("Beta");

      await settle(() => settleRequest(reveals[0]));

      expect(failed("Beta")).toBe("—");
      expect(box("Beta").checked).toBe(true);
      expect(savedFilter()).toBe("Alpha,Beta");

      // Any click that leaves it on screen tries again.
      click("Gamma");
      expect(reveals.slice(1).map((r) => r.ids)).toEqual([["Gamma"], ["Beta"]]);
      expect(failed("Beta")).toBe("…");
      await settle(
        () => reveals[1].answer({ Gamma: 9 }),
        () => reveals[2].answer({ Beta: 8 }),
      );
      expect(["Alpha", "Beta", "Gamma"].map(failed)).toEqual(["5", "8", "9"]);
    },
  );

  // One endpoint that cannot be read fails its whole request, so it is asked again
  // apart from the endpoints that are new on screen.
  it("shows a new endpoint while the one before it still cannot be read", async () => {
    await open();
    click("Beta");
    await settle(() => reveals[0].fail());

    click("Gamma");
    await settle(
      () => reveals[1].answer({ Gamma: 9 }),
      () => reveals[2].fail(),
    );

    expect(["Alpha", "Beta", "Gamma"].map(failed)).toEqual(["5", "—", "9"]);
  });

  it("asks again when the endpoint itself is unticked and ticked", async () => {
    await open();
    click("Beta");
    await settle(() => reveals[0].fail());

    click("Beta");
    click("Beta");

    expect(reveals.map((r) => r.ids)).toEqual([["Beta"], ["Beta"]]);
    await settle(() => reveals[1].answer({ Beta: 8 }));
    expect(failed("Beta")).toBe("8");
  });

  it("does not ask again for an endpoint the server answered as unavailable", async () => {
    await open();
    click("Beta");
    await settle(() =>
      reveals[0].send([{ endpointId: "Beta", storageStatus: "unavailable" }]),
    );
    expect(failed("Beta")).toBe("—");

    click("Gamma");

    expect(reveals[1].ids).toEqual(["Gamma"]);
    expect(failed("Beta")).toBe("—");
  });
});

describe("EndpointsList when requests for one endpoint overlap", () => {
  const twice = async () => {
    await open();
    click("Beta");
    click("Beta");
    click("Beta");
    expect(reveals.map((r) => r.ids)).toEqual([["Beta"], ["Beta"]]);
    return { older: reveals[0], newer: reveals[1] };
  };

  it.each(["older", "newer"])(
    "shows the counts of the newer request when the %s one is answered first",
    async (first) => {
      const { older, newer } = await twice();
      const answers = [
        () => older.answer({ Beta: 1 }),
        () => newer.answer({ Beta: 8 }),
      ];
      if (first === "newer") answers.reverse();

      for (const answer of answers) await settle(answer);

      expect(failed("Beta")).toBe("8");
    },
  );

  it.each(["older", "newer"])(
    "does not fall back to the older counts when the newer request fails and the %s one ends first",
    async (first) => {
      const { older, newer } = await twice();
      const answers = [() => older.answer({ Beta: 1 }), () => newer.fail()];
      if (first === "newer") answers.reverse();

      for (const answer of answers) await settle(answer);

      expect(failed("Beta")).toBe("—");
    },
  );

  it("does not ask twice while the first request is still running", async () => {
    await open();

    click("Beta");
    click("Gamma");

    expect(reveals.map((r) => r.ids)).toEqual([["Beta"], ["Gamma"]]);
  });

  // Switching an endpoint on reads its row again, with the table's spinner on.
  const switchOnBeta = async () => {
    disabled = ["Beta"];
    await open("Alpha,Beta");
    await waitFor(() =>
      expect(switchOf("Beta")?.hasAttribute("disabled")).toBe(false),
    );
    fireEvent.click(switchOf("Beta")!);
  };

  it("ignores a row's own older answer, and still ends the spinner", async () => {
    await switchOnBeta();
    await settle(() => toggles[0].send("ok"));
    click("Beta");
    click("Beta");
    await settle(() => reveals[0].answer({ Beta: 8 }));

    await settle(() => rowReads[0].answer({ Beta: 1 }));

    expect(failed("Beta")).toBe("8");
  });

  it.each([
    ["names another endpoint", row("Alpha", 1)],
    ["names no endpoint", { failedCount: 1 }],
  ])("treats a row's own answer that %s as a failed read", async (_, answer) => {
    await switchOnBeta();
    await settle(() => toggles[0].send("ok"));
    const shared = getCachedEndpointStatusCounts();

    await settle(() => rowReads[0].send(answer));

    expect(["Alpha", "Beta"].map(failed)).toEqual(["5", "6"]);
    expect(getCachedEndpointStatusCounts()).toEqual(shared);
    expect(screen.getByText(/the list could not be refreshed/)).toBeDefined();
  });

  it("does not let an older reveal replace a row's own newer answer", async () => {
    await switchOnBeta();
    click("Beta");
    click("Beta");
    await settle(() => toggles[0].send("ok"));
    await settle(() => rowReads[0].answer({ Beta: 8 }));

    await settle(() => reveals[0].answer({ Beta: 1 }));

    expect(failed("Beta")).toBe("8");
  });

  it("never leaves a row loading when its own newer request fails", async () => {
    await switchOnBeta();
    click("Beta");
    click("Beta");
    await settle(() => toggles[0].send("ok"));
    await settle(() => rowReads[0].fail());

    expect(failed("Beta")).toBe("—");
    await settle(() => reveals[0].answer({ Beta: 1 }));
    expect(failed("Beta")).toBe("—");
  });
});

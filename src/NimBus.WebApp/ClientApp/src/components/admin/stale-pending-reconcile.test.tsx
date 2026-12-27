import { afterEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { ToastProvider } from "components/ui";
import {
  REPAIR_BATCH_SIZE,
  StalePendingReconcileCard,
} from "./stale-pending-reconcile";

const { previewMock, reconcileMock } = vi.hoisted(() => ({
  previewMock: vi.fn(),
  reconcileMock: vi.fn(),
}));

vi.mock("api-client", async () => {
  const actual =
    await vi.importActual<typeof import("api-client")>("api-client");
  class Client {
    postAdminStalePendingPreview = previewMock;
    postAdminStalePendingReconcile = reconcileMock;
  }
  return { ...actual, Client, CookieAuth: () => ({}) };
});

afterEach(() => {
  cleanup();
  vi.resetAllMocks();
});

const endpoints = [
  { value: "ErpEndpoint", label: "ErpEndpoint" },
  { value: "CrmEndpoint", label: "CrmEndpoint" },
];

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

async function renderCard() {
  render(
    <ToastProvider>
      <StalePendingReconcileCard endpoints={endpoints} />
    </ToastProvider>,
  );
  await userEvent.click(screen.getByPlaceholderText("Select endpoint..."));
  await userEvent.click(screen.getByText("ErpEndpoint"));
}

function previewWith(verdicts: string[], truncated = false) {
  return {
    endpointId: "ErpEndpoint",
    scanned: verdicts.length,
    candidates: verdicts.length,
    repairable: verdicts.filter((v) => v === "Repairable").length,
    truncated,
    rows: verdicts.map((verdict, index) => ({
      eventId: `event-${index}`,
      sessionId: "session-1",
      eventTypeId: "OrderPlaced",
      rowMessageType: "EventRequest",
      staleMessageId: `req-copy-${index}`,
      rowEnqueuedTimeUtc: new Date("2026-09-01T12:02:00Z"),
      rowUpdatedAt: new Date("2026-09-01T12:02:00Z"),
      verdict,
      detail: `why-${index}`,
      responseMessageId: `rsp-${index}`,
      responseEnqueuedTimeUtc: new Date("2026-09-01T12:01:00Z"),
    })),
  };
}

describe("StalePendingReconcileCard", () => {
  it("renders the tiles and a verdict badge per row", async () => {
    previewMock.mockResolvedValue(previewWith(["Repairable", "LaterControlMessage"]));
    await renderCard();

    await userEvent.click(screen.getByRole("button", { name: "Preview" }));

    // "Repairable" is both the stat tile's label and the row's verdict badge.
    await waitFor(() => expect(screen.getAllByText("Repairable")).toHaveLength(2));
    expect(screen.getByText("LaterControlMessage")).toBeTruthy();
    expect(screen.getByText("why-0")).toBeTruthy();
    // candidates 2 / repairable 1 / operator decision 1
    expect(screen.getByText("Candidates")).toBeTruthy();
    expect(screen.getByText("Operator decision")).toBeTruthy();
    expect(
      (screen.getByRole("button", { name: "Repair 1 rows" }) as HTMLButtonElement).disabled,
    ).toBe(false);
  }, 10_000);

  it("keeps Repair and Download above the table so a long preview never buries them", async () => {
    previewMock.mockResolvedValue(previewWith(["Repairable"]));
    await renderCard();

    await userEvent.click(screen.getByRole("button", { name: "Preview" }));

    const repair = await screen.findByRole("button", { name: "Repair 1 rows" });
    const download = screen.getByRole("button", { name: "Download CSV" });
    const table = screen.getByRole("table");
    const precedes = (a: Element, b: Element) =>
      (a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0;
    expect(precedes(repair, table)).toBe(true);
    expect(precedes(download, table)).toBe(true);
  }, 10_000);

  it("repairs a truncated preview in batches until the server reports a short round", async () => {
    // The preview page lists three rows; the backlog behind it is a full batch plus two.
    previewMock
      .mockResolvedValueOnce(previewWith(Array(3).fill("Repairable"), true))
      .mockResolvedValueOnce(previewWith([]));
    reconcileMock
      .mockResolvedValueOnce({
        processed: REPAIR_BATCH_SIZE,
        succeeded: REPAIR_BATCH_SIZE,
        failed: 0,
        skipped: 0,
        errors: [],
      })
      .mockResolvedValueOnce({ processed: 2, succeeded: 1, failed: 0, skipped: 1, errors: [] });
    await renderCard();

    await userEvent.click(screen.getByRole("button", { name: "Preview" }));
    await userEvent.click(
      await screen.findByRole("button", { name: "Repair all repairable rows" }),
    );
    const dialog = within(screen.getByRole("dialog"));
    await userEvent.type(dialog.getByPlaceholderText("ErpEndpoint"), "ErpEndpoint");
    await userEvent.click(dialog.getByRole("button", { name: "Repair all repairable rows" }));

    await waitFor(() => expect(reconcileMock).toHaveBeenCalledTimes(2));
    expect(reconcileMock.mock.calls[0][1].maxRepairs).toBe(REPAIR_BATCH_SIZE);
    expect(reconcileMock.mock.calls[1][1].maxRepairs).toBe(REPAIR_BATCH_SIZE);
    // Totals across both rounds: one skipped, the rest succeeded.
    expect(
      await screen.findByText(`${REPAIR_BATCH_SIZE + 1}/${REPAIR_BATCH_SIZE + 2}`),
    ).toBeTruthy();
    expect(screen.getByText("2 batches · 1 skipped")).toBeTruthy();
    await waitFor(() => expect(previewMock).toHaveBeenCalledTimes(2));
  }, 15_000);

  it("stops batching when a full round repaired nothing, so skipped rows cannot loop forever", async () => {
    previewMock
      .mockResolvedValueOnce(previewWith(["Repairable"], true))
      .mockResolvedValueOnce(previewWith([]));
    reconcileMock.mockResolvedValue({
      processed: REPAIR_BATCH_SIZE,
      succeeded: 0,
      failed: 0,
      skipped: REPAIR_BATCH_SIZE,
      errors: [],
    });
    await renderCard();

    await userEvent.click(screen.getByRole("button", { name: "Preview" }));
    await userEvent.click(
      await screen.findByRole("button", { name: "Repair all repairable rows" }),
    );
    const dialog = within(screen.getByRole("dialog"));
    await userEvent.type(dialog.getByPlaceholderText("ErpEndpoint"), "ErpEndpoint");
    await userEvent.click(dialog.getByRole("button", { name: "Repair all repairable rows" }));

    await waitFor(() => expect(previewMock).toHaveBeenCalledTimes(2));
    expect(reconcileMock).toHaveBeenCalledTimes(1);
  }, 15_000);

  it("disables Repair when nothing is repairable", async () => {
    previewMock.mockResolvedValue(previewWith(["NoTerminal"]));
    await renderCard();

    await userEvent.click(screen.getByRole("button", { name: "Preview" }));

    expect(await screen.findByText("NoTerminal")).toBeTruthy();
    expect(
      (screen.getByRole("button", { name: "Repair 0 rows" }) as HTMLButtonElement).disabled,
    ).toBe(true);
    expect(reconcileMock).not.toHaveBeenCalled();
  }, 10_000);

  it("repairs after the endpoint id is typed, then re-previews", async () => {
    previewMock
      .mockResolvedValueOnce(previewWith(["Repairable"]))
      .mockResolvedValueOnce(previewWith([]));
    reconcileMock.mockResolvedValue({
      processed: 1,
      succeeded: 1,
      failed: 0,
      skipped: 0,
      errors: [],
      repairedEventIds: ["event-0"],
    });
    await renderCard();

    await userEvent.click(screen.getByRole("button", { name: "Preview" }));
    await userEvent.click(await screen.findByRole("button", { name: "Repair 1 rows" }));
    const dialog = within(screen.getByRole("dialog"));
    await userEvent.type(dialog.getByPlaceholderText("ErpEndpoint"), "ErpEndpoint");
    await userEvent.click(dialog.getByRole("button", { name: "Repair 1 rows" }));

    await waitFor(() => expect(reconcileMock).toHaveBeenCalledTimes(1));
    expect(reconcileMock.mock.calls[0][0]).toBe("ErpEndpoint");
    expect(reconcileMock.mock.calls[0][1].enqueuedBefore).toBeInstanceOf(Date);
    expect(await screen.findByText("succeeded")).toBeTruthy();
    // The card re-reads the preview, which now has nothing left.
    await waitFor(() => expect(previewMock).toHaveBeenCalledTimes(2));
    expect(
      await screen.findByText("No Pending rows before that cut-off."),
    ).toBeTruthy();
    // One short round: a preview that lists everything is repaired in a single request.
    expect(reconcileMock.mock.calls[0][1].maxRepairs).toBe(REPAIR_BATCH_SIZE);
  }, 15_000);

  it("explains a too-recent cut-off rejected by the server", async () => {
    previewMock.mockRejectedValue({ status: 400, message: "Bad Request" });
    await renderCard();

    await userEvent.click(screen.getByRole("button", { name: "Preview" }));

    expect(
      await screen.findByText("The cut-off must be at least 15 minutes in the past."),
    ).toBeTruthy();
  }, 10_000);

  it("invalidates the preview when the cut-off changes and keeps Repair off until a new Preview", async () => {
    previewMock
      .mockResolvedValueOnce(previewWith(["Repairable"]))
      .mockResolvedValueOnce(previewWith(["Repairable", "Repairable"]));
    const { container } = render(
      <ToastProvider>
        <StalePendingReconcileCard endpoints={endpoints} initialEndpoint="ErpEndpoint" />
      </ToastProvider>,
    );

    const cutoffInput = container.querySelector('input[type="datetime-local"]') as HTMLInputElement;
    fireEvent.change(cutoffInput, { target: { value: "2026-09-01T10:00" } });
    await userEvent.click(screen.getByRole("button", { name: "Preview" }));
    expect(await screen.findByRole("button", { name: "Repair 1 rows" })).toBeTruthy();

    // Widening the cut-off invalidates the previous preview so Repair cannot run for more rows.
    fireEvent.change(cutoffInput, { target: { value: "2026-09-01T11:00" } });
    expect(screen.queryByRole("button", { name: /Repair/ })).toBeNull();
    expect(reconcileMock).not.toHaveBeenCalled();

    // A fresh Preview re-enables Repair with the updated count.
    await userEvent.click(screen.getByRole("button", { name: "Preview" }));
    expect(await screen.findByRole("button", { name: "Repair 2 rows" })).toBeTruthy();
  }, 10_000);

  it("ignores a late preview response after the cut-off or endpoint changes", async () => {
    const first = deferred<ReturnType<typeof previewWith>>();
    const second = deferred<ReturnType<typeof previewWith>>();
    previewMock
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise);
    const { container } = render(
      <ToastProvider>
        <StalePendingReconcileCard endpoints={endpoints} initialEndpoint="ErpEndpoint" />
      </ToastProvider>,
    );

    const cutoffInput = container.querySelector('input[type="datetime-local"]') as HTMLInputElement;
    fireEvent.change(cutoffInput, { target: { value: "2026-09-01T10:00" } });
    await userEvent.click(screen.getByRole("button", { name: "Preview" }));

    // Edit cut-off before the first preview resolves.
    fireEvent.change(cutoffInput, { target: { value: "2026-09-01T11:00" } });

    await act(async () => {
      first.resolve(previewWith(["Repairable"]));
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(screen.queryByRole("button", { name: /Repair/ })).toBeNull();

    // Start a second preview, then switch endpoints before it resolves.
    await userEvent.click(screen.getByRole("button", { name: "Preview" }));
    await userEvent.click(screen.getByPlaceholderText("ErpEndpoint"));
    await userEvent.click(screen.getByText("CrmEndpoint"));

    await act(async () => {
      second.resolve(previewWith(["Repairable"]));
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(screen.queryByRole("button", { name: /Repair/ })).toBeNull();
  }, 10_000);

  it("keeps the finished repair result readable until the user changes an input", async () => {
    previewMock
      .mockResolvedValueOnce(previewWith(["Repairable"]))
      .mockResolvedValueOnce(previewWith([]));
    reconcileMock.mockResolvedValue({
      processed: 1,
      succeeded: 1,
      failed: 0,
      skipped: 0,
      errors: [],
    });
    const { container } = render(
      <ToastProvider>
        <StalePendingReconcileCard endpoints={endpoints} initialEndpoint="ErpEndpoint" />
      </ToastProvider>,
    );

    const cutoffInput = container.querySelector('input[type="datetime-local"]') as HTMLInputElement;
    fireEvent.change(cutoffInput, { target: { value: "2026-09-01T10:00" } });
    await userEvent.click(screen.getByRole("button", { name: "Preview" }));
    await userEvent.click(await screen.findByRole("button", { name: "Repair 1 rows" }));
    const dialog = within(screen.getByRole("dialog"));
    await userEvent.type(dialog.getByPlaceholderText("ErpEndpoint"), "ErpEndpoint");
    await userEvent.click(dialog.getByRole("button", { name: "Repair 1 rows" }));

    expect(await screen.findByText("1/1")).toBeTruthy();
    expect(screen.getByText("1 batch")).toBeTruthy();
    await waitFor(() => expect(previewMock).toHaveBeenCalledTimes(2));
    // Result remains visible after post-repair refresh completes.
    expect(screen.getByText("1/1")).toBeTruthy();
    expect(screen.getByText("1 batch")).toBeTruthy();

    // Changing the cut-off clears the stale preview and previous result.
    fireEvent.change(cutoffInput, { target: { value: "2026-09-01T11:00" } });
    expect(screen.queryByText("1/1")).toBeNull();
    expect(screen.queryByRole("button", { name: /Repair/ })).toBeNull();
  }, 15_000);

  it("resets typed confirmation text when invalidation closes the dialog", async () => {
    previewMock
      .mockResolvedValueOnce(previewWith(["Repairable"]))
      .mockResolvedValueOnce(previewWith(["Repairable", "Repairable"]));
    const { container } = render(
      <ToastProvider>
        <StalePendingReconcileCard endpoints={endpoints} initialEndpoint="ErpEndpoint" />
      </ToastProvider>,
    );

    const cutoffInput = container.querySelector('input[type="datetime-local"]') as HTMLInputElement;
    fireEvent.change(cutoffInput, { target: { value: "2026-09-01T10:00" } });
    await userEvent.click(screen.getByRole("button", { name: "Preview" }));
    await userEvent.click(await screen.findByRole("button", { name: "Repair 1 rows" }));

    const dialog = within(screen.getByRole("dialog"));
    await userEvent.type(dialog.getByPlaceholderText("ErpEndpoint"), "ErpEndpoint");
    expect(
      (dialog.getByRole("button", { name: "Repair 1 rows" }) as HTMLButtonElement).disabled,
    ).toBe(false);

    // Widening the cut-off while the dialog is open closes it and invalidates the preview.
    fireEvent.change(cutoffInput, { target: { value: "2026-09-01T11:00" } });
    expect(screen.queryByRole("dialog")).toBeNull();

    // Previewing again and reopening Repair starts with an empty input and disabled confirm button.
    await userEvent.click(screen.getByRole("button", { name: "Preview" }));
    await userEvent.click(await screen.findByRole("button", { name: "Repair 2 rows" }));
    const reopened = within(screen.getByRole("dialog"));
    expect((reopened.getByPlaceholderText("ErpEndpoint") as HTMLInputElement).value).toBe("");
    expect(
      (reopened.getByRole("button", { name: "Repair 2 rows" }) as HTMLButtonElement).disabled,
    ).toBe(true);
  }, 15_000);

  it("does not clear loading or show an error when an older preview rejects after a newer preview starts", async () => {
    const first = deferred<ReturnType<typeof previewWith>>();
    const second = deferred<ReturnType<typeof previewWith>>();
    previewMock
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise);
    const { container } = render(
      <ToastProvider>
        <StalePendingReconcileCard endpoints={endpoints} initialEndpoint="ErpEndpoint" />
      </ToastProvider>,
    );

    const cutoffInput = container.querySelector('input[type="datetime-local"]') as HTMLInputElement;
    fireEvent.change(cutoffInput, { target: { value: "2026-09-01T10:00" } });
    await userEvent.click(screen.getByRole("button", { name: "Preview" }));

    // Edit cut-off and start a second preview before the first rejects.
    fireEvent.change(cutoffInput, { target: { value: "2026-09-01T11:00" } });
    await userEvent.click(screen.getByRole("button", { name: "Preview" }));

    const previewButton = screen.getByRole("button", { name: "Preview" }) as HTMLButtonElement;
    expect(previewButton.disabled).toBe(true);

    await act(async () => {
      first.reject({ status: 500, message: "Old preview failed" });
      await Promise.resolve();
      await Promise.resolve();
    });

    // The second preview is still loading, and the stale error must not appear.
    expect(previewButton.disabled).toBe(true);
    expect(screen.queryByRole("alert")).toBeNull();

    await act(async () => {
      second.resolve(previewWith(["Repairable", "Repairable"]));
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(previewButton.disabled).toBe(false);
    expect(await screen.findByRole("button", { name: "Repair 2 rows" })).toBeTruthy();
  }, 10_000);
});

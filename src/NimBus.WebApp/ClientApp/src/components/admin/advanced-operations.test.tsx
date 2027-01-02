import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { DeleteAllEventsCard, DeleteByStatusCard, SubscriptionPurgeCard } from "./advanced-operations";

const mocks = vi.hoisted(() => ({
  postAdminDeleteByStatusPreview: vi.fn(),
  postAdminDeleteByStatus: vi.fn(),
  postAdminPurgePreview: vi.fn(),
  postAdminPurge: vi.fn(),
  postAdminDeleteAll: vi.fn(),
}));

vi.mock("api-client", async () => {
  const actual: typeof import("api-client") = await vi.importActual("api-client");
  class FakeClient {
    postAdminDeleteByStatusPreview = mocks.postAdminDeleteByStatusPreview;
    postAdminDeleteByStatus = mocks.postAdminDeleteByStatus;
    postAdminPurgePreview = mocks.postAdminPurgePreview;
    postAdminPurge = mocks.postAdminPurge;
    postAdminDeleteAll = mocks.postAdminDeleteAll;
  }
  return { ...actual, Client: FakeClient, CookieAuth: () => ({}) };
});

const endpoints = [{ value: "crm", label: "crm" }];

beforeEach(() => {
  mocks.postAdminDeleteByStatusPreview.mockReset().mockResolvedValue({ count: 1, blockingCount: 0 });
  mocks.postAdminDeleteByStatus.mockReset().mockResolvedValue({ processed: 1, succeeded: 1, failed: 0 });
  mocks.postAdminPurgePreview.mockReset().mockResolvedValue({ totalScanned: 4, totalMatching: 3, sessionCount: 1 });
  mocks.postAdminPurge.mockReset().mockResolvedValue({ processed: 3, succeeded: 3, failed: 0, errors: [], rowsDeleted: 2 });
});

afterEach(() => cleanup());

// Issue #288: the delete keeps an event that blocks its session (a failure, or a pending hand-off),
// because deleting it would leave the session blocked by an event no one can see.
describe("DeleteByStatusCard", () => {
  async function preview(status: string) {
    render(<DeleteByStatusCard endpoints={endpoints} initialEndpoint="crm" />);
    fireEvent.click(screen.getByLabelText(status));
    fireEvent.click(screen.getByRole("button", { name: "Preview" }));
    await waitFor(() => expect(mocks.postAdminDeleteByStatusPreview).toHaveBeenCalled());
  }

  it("says how many events it keeps because they block their session, and how to delete them", async () => {
    mocks.postAdminDeleteByStatusPreview.mockResolvedValue({ count: 1, blockingCount: 2 });
    await preview("Failed");

    const note = await screen.findByText(/block their session/);
    expect(note.textContent).toContain("2");
    expect(note.textContent).toContain("Skip messages");
    expect(note.textContent).toContain("Skipped");
  });

  it("says nothing about kept events when there are none", async () => {
    await preview("Failed");

    await screen.findByText(/Events matching/);
    expect(screen.queryByText(/block their session/)).toBeNull();
  });

  it("can delete skipped events, so skip-then-delete works from here", async () => {
    await preview("Skipped");

    const request = mocks.postAdminDeleteByStatusPreview.mock.calls[0][1];
    expect(request.statuses).toEqual(["Skipped"]);
  });
});

// Issue #289: the purge deletes the stored Pending and Deferred rows of the messages it removes.
describe("SubscriptionPurgeCard", () => {
  async function openConfirm() {
    render(<SubscriptionPurgeCard endpoints={endpoints} initialEndpoint="crm" />);
    fireEvent.click(screen.getByRole("button", { name: "Preview" }));
    fireEvent.click(await screen.findByRole("button", { name: "Purge 3 messages" }));
  }

  async function purge() {
    await openConfirm();
    // The dialog's confirmation input is the last one asking for the endpoint name.
    fireEvent.change(screen.getAllByPlaceholderText("crm").at(-1)!, { target: { value: "crm" } });
    fireEvent.click(screen.getByRole("button", { name: "Purge subscription" }));
    await waitFor(() => expect(mocks.postAdminPurge).toHaveBeenCalled());
  }

  it("says the confirmation also deletes stored Pending and Deferred rows", async () => {
    await openConfirm();

    const description = screen.getByText(/purge 3 messages from endpoint "crm"/);
    expect(description.textContent).toMatch(/stored Pending and Deferred rows/);
  });

  it("shows how many stored rows the purge deleted", async () => {
    await purge();

    expect((await screen.findByText(/Stored rows deleted/)).textContent).toContain("2");
  });

  it("shows zero stored rows deleted", async () => {
    mocks.postAdminPurge.mockResolvedValue({ processed: 1, succeeded: 1, failed: 0, errors: [], rowsDeleted: 0 });
    await purge();

    expect((await screen.findByText(/Stored rows deleted/)).textContent).toContain("0");
  });
});

// Delete all runs its steps one after another and carries on past one that fails, so the card
// says what each step did.
describe("DeleteAllEventsCard", () => {
  async function deleteAll() {
    render(<DeleteAllEventsCard endpoints={endpoints} initialEndpoint="crm" />);
    fireEvent.click(screen.getByRole("button", { name: "Delete All" }));
    const dialog = screen.getByRole("dialog", { name: "Delete All Events" });
    fireEvent.change(within(dialog).getByPlaceholderText("crm"), { target: { value: "crm" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Delete all events" }));
    await waitFor(() => expect(mocks.postAdminDeleteAll).toHaveBeenCalled());
  }

  it("lists each step with its outcome, and a failed step with its error", async () => {
    mocks.postAdminDeleteAll.mockResolvedValue({
      processed: 4,
      succeeded: 3,
      failed: 1,
      errors: ["Stored events: The store is unavailable."],
      steps: [
        { name: "Subscription crm/crm", succeeded: true, detail: "Subscription recreated empty with its expected rules." },
        { name: "Subscription crm/Deferred", succeeded: true, detail: "Subscription recreated empty with its expected rules." },
        { name: "Stored events", succeeded: false, detail: "The store is unavailable." },
        { name: "Message history", succeeded: true, detail: "12 records deleted." },
      ],
    });
    await deleteAll();

    const steps = within(await screen.findByRole("list", { name: "Steps" })).getAllByRole("listitem");
    expect(steps.map((step) => step.textContent)).toEqual([
      "DoneSubscription crm/crmSubscription recreated empty with its expected rules.",
      "DoneSubscription crm/DeferredSubscription recreated empty with its expected rules.",
      "FailedStored eventsThe store is unavailable.",
      "DoneMessage history12 records deleted.",
    ]);
    // Each failed step carries its error, so the separate error list would only repeat it.
    expect(screen.queryByText("Errors:")).toBeNull();
  });

  it("keeps the error list when the result has no steps", async () => {
    mocks.postAdminDeleteAll.mockResolvedValue({ processed: 4, succeeded: 3, failed: 1, errors: ["Stored events: The store is unavailable."] });
    await deleteAll();

    expect(await screen.findByText("Stored events: The store is unavailable.")).toBeDefined();
    expect(screen.queryByRole("list", { name: "Steps" })).toBeNull();
  });
});

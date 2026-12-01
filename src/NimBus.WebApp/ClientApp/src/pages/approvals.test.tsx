import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import moment from "moment";
import * as api from "api-client";
import Approvals from "./approvals";

// The Approvals inbox (Spec 051 §3.5): a person sees the value in the message and the agent's
// evidence, types each corrected value or copies the evidence field by field, and decides.
const mocks = vi.hoisted(() => ({
  getApprovals: vi.fn(),
  getApproval: vi.fn(),
  approve: vi.fn(),
  reject: vi.fn(),
  notifySuccess: vi.fn(),
}));

vi.mock("functions/notifications.functions", () => ({ notifySuccess: mocks.notifySuccess }));

vi.mock("api-client", async () => {
  const actual: typeof import("api-client") = await vi.importActual("api-client");
  class FakeClient {
    getApprovals = mocks.getApprovals;
    getApproval = mocks.getApproval;
    postApprovalApprove = mocks.approve;
    postApprovalReject = mocks.reject;
  }
  return { ...actual, Client: FakeClient, CookieAuth: () => ({}) };
});

afterEach(() => {
  cleanup();
  Object.values(mocks).forEach((mock) => mock.mockReset());
});

// Fixtures are the JSON the API sends, read by the generated client: a date that the client
// leaves as text would break the page here as it would in the browser.
const ago = (hours: number) => moment().subtract(hours, "hours").toISOString();
const ahead = (hours: number) => moment().add(hours, "hours").toISOString();

const summaryJson = (overrides: Record<string, unknown> = {}) => ({
  requestId: "req-1",
  endpointId: "ErpEndpoint",
  eventId: "evt-1",
  eventTypeId: "CrmAccountCreated",
  messageId: "err-1",
  state: "Pending",
  summary: "The country code is not an ISO code.",
  requestedBy: "ops-agent",
  clientId: "client-1",
  isWorkload: true,
  fieldCount: 2,
  createdAtUtc: ago(1),
  expiresAtUtc: ahead(73),
  ...overrides,
});

const summary = (overrides: Record<string, unknown> = {}) => api.ApprovalSummary.fromJS(summaryJson(overrides));

const detail = (overrides: Record<string, unknown> = {}) =>
  api.ApprovalDetail.fromJS({
    ...summaryJson(),
    messageAvailable: true,
    fields: [
      {
        path: "$.CountryCode",
        reason: "Not an ISO 3166 code.",
        currentValue: "XX",
        valueKind: "text",
        evidence: { entity: "customer", field: "country", recordPath: "$.AccountId", value: "DK", readAtUtc: ago(2) },
      },
      { path: "$.Employees", reason: "Negative in the source.", currentValue: "-4", valueKind: "number" },
    ],
    ...overrides,
  });

const list = (items: api.ApprovalSummary[], pending = items.length) => Object.assign(new api.ApprovalList(), { items, pending });

const renderAt = (url: string) =>
  render(
    <MemoryRouter initialEntries={[url]}>
      <Approvals />
    </MemoryRouter>,
  );

describe("Approvals inbox", () => {
  it("reads the times of a request as times, from the list and from one request", () => {
    expect(moment.isMoment(summary().expiresAtUtc)).toBe(true);
    const one = detail({ decidedAtUtc: ago(0) });
    expect(moment.isMoment(one.createdAtUtc)).toBe(true);
    expect(moment.isMoment(one.expiresAtUtc)).toBe(true);
    expect(moment.isMoment(one.decidedAtUtc)).toBe(true);
    expect(moment.isMoment(one.fields?.[0].evidence?.readAtUtc)).toBe(true);
  });

  it("lists the waiting requests with who asked and how long they have", async () => {
    mocks.getApprovals.mockResolvedValue(list([summary()]));

    renderAt("/Approvals");

    expect(await screen.findByText("ErpEndpoint")).toBeTruthy();
    expect(mocks.getApprovals).toHaveBeenCalledWith("pending");
    expect(screen.getByText("CrmAccountCreated")).toBeTruthy();
    expect(screen.getByText("The country code is not an ISO code.")).toBeTruthy();
    expect(screen.getByText("ops-agent (unattended agent)")).toBeTruthy();
    expect(screen.getByText("in 3 days")).toBeTruthy();
    expect(screen.getByRole("tab", { name: "Waiting (1)" }).getAttribute("aria-selected")).toBe("true");
  });

  it("says so when nothing is waiting, and when the deployment stores no requests", async () => {
    mocks.getApprovals.mockResolvedValue(list([]));
    renderAt("/Approvals");
    expect(await screen.findByText("Nothing is waiting for you")).toBeTruthy();
    cleanup();

    mocks.getApprovals.mockRejectedValue(new api.SwaggerException("Not Implemented", 501, "", {}, null));
    renderAt("/Approvals");
    expect(await screen.findByText("Approval requests are not available here")).toBeTruthy();
  });

  it("shows the decided requests with their outcome", async () => {
    mocks.getApprovals.mockResolvedValue(list([summary({ state: "Rejected", decidedBy: "Reviewer Rita", decidedAtUtc: ago(0) })], 0));

    renderAt("/Approvals?state=decided");

    expect(await screen.findByText("Rejected")).toBeTruthy();
    expect(mocks.getApprovals).toHaveBeenCalledWith("decided");
    expect(screen.getByText("Reviewer Rita")).toBeTruthy();
  });

  it("shows the value in the message beside the unverified evidence and an empty input", async () => {
    mocks.getApprovals.mockResolvedValue(list([summary()]));
    mocks.getApproval.mockResolvedValue(detail());

    renderAt("/Approvals?open=req-1");

    const panel = within(await screen.findByRole("dialog", { name: "Approval request" }));
    expect(await panel.findByText("$.CountryCode")).toBeTruthy();
    expect(mocks.getApproval).toHaveBeenCalledWith("req-1");
    expect(panel.getByText("XX")).toBeTruthy();
    expect(panel.getByText("DK")).toBeTruthy();
    expect(panel.getByText(/customer\.country, as the agent read it/)).toBeTruthy();
    // The summary and each piece of evidence are marked as the agent's, not as fact.
    expect(panel.getAllByText("Unverified")).toHaveLength(2);
    expect((panel.getByLabelText("Corrected value for $.CountryCode") as HTMLInputElement).value).toBe("");
    expect((panel.getByLabelText("Corrected value for $.Employees") as HTMLInputElement).value).toBe("");
    // Nothing accepts the evidence as a whole, and nothing can be approved yet.
    expect(panel.queryByRole("button", { name: /accept all|copy all/i })).toBeNull();
    expect((panel.getByRole("button", { name: "Approve and resubmit" }) as HTMLButtonElement).disabled).toBe(true);
    expect(panel.getByText(/at least one field/)).toBeTruthy();
  });

  it("copies the evidence into one field's input and sends only the fields that were filled in", async () => {
    const user = userEvent.setup();
    mocks.getApprovals.mockResolvedValue(list([summary()]));
    mocks.getApproval.mockResolvedValue(detail());
    mocks.approve.mockResolvedValue(detail({ state: "Approved", decidedBy: "Reviewer Rita", decidedAtUtc: ago(0), operationId: "op-1" }));
    renderAt("/Approvals?open=req-1");
    const panel = within(await screen.findByRole("dialog", { name: "Approval request" }));

    await user.click(await panel.findByRole("button", { name: "Copy the evidence for $.CountryCode into its input" }));

    expect((panel.getByLabelText("Corrected value for $.CountryCode") as HTMLInputElement).value).toBe("DK");
    expect((panel.getByLabelText("Corrected value for $.Employees") as HTMLInputElement).value).toBe("");
    expect(panel.getByText(/1 field will change/)).toBeTruthy();

    await user.type(panel.getByLabelText("Note for the agent"), "Checked against the CRM.");
    await user.click(panel.getByRole("button", { name: "Approve and resubmit" }));

    await waitFor(() => expect(mocks.approve).toHaveBeenCalledTimes(1));
    const [id, body] = mocks.approve.mock.calls[0] as [string, api.ApprovalDecision];
    expect(id).toBe("req-1");
    expect(body.values?.map((v) => ({ path: v.path, value: v.value }))).toEqual([{ path: "$.CountryCode", value: "DK" }]);
    expect(body.note).toBe("Checked against the CRM.");
    // The decision replaces the form, and the list is read again.
    expect(await panel.findByText(/The message was resubmitted with the corrected values/)).toBeTruthy();
    expect(panel.queryByRole("button", { name: "Approve and resubmit" })).toBeNull();
    expect(mocks.notifySuccess).toHaveBeenCalled();
    expect(mocks.getApprovals).toHaveBeenCalledTimes(2);
  });

  it("marks a value a number field cannot take and does not approve with it", async () => {
    const user = userEvent.setup();
    mocks.getApprovals.mockResolvedValue(list([summary()]));
    mocks.getApproval.mockResolvedValue(detail());
    renderAt("/Approvals?open=req-1");
    const panel = within(await screen.findByRole("dialog", { name: "Approval request" }));

    await user.type(await panel.findByLabelText("Corrected value for $.Employees"), "many");

    expect(panel.getByText(/Enter a number/)).toBeTruthy();
    expect((panel.getByRole("button", { name: "Approve and resubmit" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("rejects with a note and sends no value", async () => {
    const user = userEvent.setup();
    mocks.getApprovals.mockResolvedValue(list([summary()]));
    mocks.getApproval.mockResolvedValue(detail());
    mocks.reject.mockResolvedValue(detail({ state: "Rejected", note: "The ERP is wrong.", decidedBy: "Reviewer Rita", decidedAtUtc: ago(0) }));
    renderAt("/Approvals?open=req-1");
    const panel = within(await screen.findByRole("dialog", { name: "Approval request" }));

    await user.type(await panel.findByLabelText("Note for the agent"), "The ERP is wrong.");
    await user.click(panel.getByRole("button", { name: "Reject" }));

    await waitFor(() => expect(mocks.reject).toHaveBeenCalledTimes(1));
    expect((mocks.reject.mock.calls[0] as [string, api.ApprovalRejection])[1].note).toBe("The ERP is wrong.");
    expect(mocks.approve).not.toHaveBeenCalled();
    expect(await panel.findByText("Rejected. Nothing was sent.")).toBeTruthy();
  });

  it("shows what the request became when somebody else decided it first", async () => {
    const user = userEvent.setup();
    mocks.getApprovals.mockResolvedValue(list([summary()]));
    mocks.getApproval
      .mockResolvedValueOnce(detail())
      .mockResolvedValue(detail({ state: "Rejected", decidedBy: "Somebody Else", decidedAtUtc: ago(0) }));
    mocks.approve.mockRejectedValue(
      new api.SwaggerException("Conflict", 409, JSON.stringify({ code: "AlreadyDecided", detail: "The request is already Rejected by Somebody Else." }), {}, null),
    );
    renderAt("/Approvals?open=req-1");
    const panel = within(await screen.findByRole("dialog", { name: "Approval request" }));
    await user.type(await panel.findByLabelText("Corrected value for $.CountryCode"), "DK");

    await user.click(panel.getByRole("button", { name: "Approve and resubmit" }));

    expect(await panel.findByText("Rejected. Nothing was sent.")).toBeTruthy();
    expect(panel.getByText(/Somebody Else/)).toBeTruthy();
    expect(panel.queryByRole("button", { name: "Approve and resubmit" })).toBeNull();
  });

  it("lets a request whose message changed only be rejected", async () => {
    mocks.getApprovals.mockResolvedValue(list([summary()]));
    mocks.getApproval.mockResolvedValue(detail({ messageAvailable: false }));

    renderAt("/Approvals?open=req-1");

    const panel = within(await screen.findByRole("dialog", { name: "Approval request" }));
    expect(await panel.findByText(/The message changed since this request was filed: it was resubmitted/)).toBeTruthy();
    expect((panel.getByRole("button", { name: "Approve and resubmit" }) as HTMLButtonElement).disabled).toBe(true);
    expect((panel.getByRole("button", { name: "Reject" }) as HTMLButtonElement).disabled).toBe(false);
  });
});

import { afterEach, describe, expect, it } from "vitest";
import { cleanup, render, screen } from "@testing-library/react";
import moment from "moment";
import * as api from "api-client";
import FlowTimeline from "./flow-timeline";

afterEach(cleanup);

const audit = (init: Partial<api.IMessageAudit>) =>
  new api.MessageAudit({
    auditorName: "operator@example.test",
    auditTimestamp: moment.utc("2026-12-14T14:13:13Z"),
    ...init,
  });

describe("FlowTimeline audits", () => {
  it("labels a report audit readably and shows its ticket", () => {
    render(
      <FlowTimeline
        messages={[]}
        audits={[audit({ auditType: api.MessageAuditAuditType.ReportEvent, reported: true, ticketId: "INC-42" })]}
      />,
    );

    expect(screen.getByText("Marked reported")).toBeTruthy();
    expect(screen.queryByText("reportEvent")).toBeNull();
    expect(screen.getByText("INC-42")).toBeTruthy();
    expect(screen.queryByRole("link")).toBeNull();
  });

  it("links the ticket through the endpoint's ticket template", () => {
    render(
      <FlowTimeline
        messages={[]}
        audits={[audit({ auditType: api.MessageAuditAuditType.ReportEvent, reported: true, ticketId: "INC-42" })]}
        ticketLinkTemplate="https://tickets.example.test/browse/{ticketId}"
      />,
    );

    const link = screen.getByRole("link", { name: "INC-42" });
    expect(link.getAttribute("href")).toBe("https://tickets.example.test/browse/INC-42");
  });

  it("shows a cleared report without a ticket", () => {
    render(
      <FlowTimeline
        messages={[]}
        audits={[audit({ auditType: api.MessageAuditAuditType.ReportEvent, reported: false })]}
      />,
    );

    expect(screen.getByText("Report cleared")).toBeTruthy();
    expect(screen.queryByText("Ticket")).toBeNull();
  });

  it("formats other audit types instead of printing the raw value", () => {
    render(
      <FlowTimeline
        messages={[]}
        audits={[audit({ auditType: api.MessageAuditAuditType.ResubmitWithChanges })]}
      />,
    );

    expect(screen.getByText("Resubmit with changes")).toBeTruthy();
  });
});

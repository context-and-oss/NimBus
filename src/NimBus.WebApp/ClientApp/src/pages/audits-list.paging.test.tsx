import { describe, it, expect, afterEach, vi } from "vitest";
import {
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
} from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import moment from "moment";
import * as api from "api-client";
import AuditsList from "./audits-list";

const { postAuditsSearchMock } = vi.hoisted(() => ({
  postAuditsSearchMock: vi.fn(),
}));

vi.mock("hooks/use-access", () => ({ useAccess: () => ({ access: null }) }));

vi.mock("components/ui/toast", () => ({
  useToast: () => ({ addToast: () => {} }),
}));

vi.mock("api-client", async () => {
  const actual: typeof import("api-client") =
    await vi.importActual("api-client");
  class FakeClient {
    getEndpointsAll = vi.fn().mockResolvedValue([]);
    postAuditsSearch = postAuditsSearchMock;
  }
  return { ...actual, Client: FakeClient, CookieAuth: () => ({}) };
});

afterEach(() => {
  cleanup();
  postAuditsSearchMock.mockReset();
});

function makeAudits(start: number, count: number): api.AuditEntry[] {
  const base = Date.parse("2026-12-27T11:00:00Z");
  return Array.from({ length: count }, (_, i) => {
    const n = start + i;
    return Object.assign(new api.AuditEntry(), {
      auditorName: `operator-${n}`,
      auditType: "resubmit",
      eventId: `evt-${String(n).padStart(3, "0")}`,
      eventTypeId: `OrderPlaced`,
      endpointId: "BillingEndpoint",
      createdAt: moment.utc(base - n * 60_000),
    });
  });
}

describe("AuditsList server paging", () => {
  it("enables Next on a full first page with a continuation token and displays record 51 after clicking Next", async () => {
    postAuditsSearchMock
      .mockResolvedValueOnce({
        audits: makeAudits(1, 50),
        continuationToken: "audit-page-2",
      })
      .mockResolvedValueOnce({
        audits: makeAudits(51, 1),
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Audits"]}>
        <AuditsList />
      </MemoryRouter>,
    );

    await waitFor(() =>
      expect(screen.getByText(/Showing 1 to 50 of 50 results/)).toBeDefined(),
    );
    expect(screen.queryByText("operator-51")).toBeNull();

    const nextButton = screen.getByRole("button", {
      name: "Next",
    }) as HTMLButtonElement;
    expect(nextButton.disabled).toBe(false);

    fireEvent.click(nextButton);

    await waitFor(() => expect(postAuditsSearchMock).toHaveBeenCalledTimes(2));
    const secondRequest = postAuditsSearchMock.mock
      .calls[1][0] as api.AuditSearchRequest;
    expect(secondRequest.continuationToken).toBe("audit-page-2");

    await waitFor(() => expect(screen.getByText("operator-51")).toBeDefined());
    expect(screen.getByText(/Page 2 of 2/)).toBeDefined();
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);
  });

  it("applies the chosen rows-per-page option when paging to the next server page", async () => {
    postAuditsSearchMock
      .mockResolvedValueOnce({
        audits: makeAudits(1, 50),
        continuationToken: "audit-50",
      })
      .mockResolvedValueOnce({
        audits: makeAudits(1, 25),
        continuationToken: "audit-25-2",
      })
      .mockResolvedValueOnce({
        audits: makeAudits(26, 2),
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Audits"]}>
        <AuditsList />
      </MemoryRouter>,
    );

    await waitFor(() =>
      expect(screen.getByText(/Showing 1 to 50 of 50 results/)).toBeDefined(),
    );

    fireEvent.change(screen.getByLabelText("Rows per page:"), {
      target: { value: "25" },
    });

    await waitFor(() =>
      expect(screen.getByText(/Showing 1 to 25 of 25 results/)).toBeDefined(),
    );

    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    await waitFor(() => expect(screen.getByText("operator-26")).toBeDefined());
    expect(screen.getByText(/Showing 26 to 27 of 27 results/)).toBeDefined();
    expect(screen.getByText(/Page 2 of 2/)).toBeDefined();
  });
});

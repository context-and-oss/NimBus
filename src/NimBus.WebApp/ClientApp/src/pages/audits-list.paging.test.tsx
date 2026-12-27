import { describe, it, expect, afterEach, vi } from "vitest";
import {
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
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
      eventTypeId: "OrderPlaced",
      endpointId: "BillingEndpoint",
      createdAt: moment.utc(base - n * 60_000),
    });
  });
}

describe("AuditsList server paging", () => {
  it("shows Page 1 while more rows exist, advances to record 51, and caches Previous", async () => {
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
      expect(screen.getByText("Showing 1 to 50")).toBeDefined(),
    );
    expect(screen.getByText("Page 1")).toBeDefined();
    expect(screen.queryByText("Page 1 of 1")).toBeNull();
    expect(
      screen.getByText("Sorting and search apply to this page"),
    ).toBeDefined();
    expect(screen.queryByText("operator-51")).toBeNull();

    const firstRequest = postAuditsSearchMock.mock
      .calls[0][0] as api.AuditSearchRequest;
    expect(firstRequest.maxItemCount).toBe(50);
    expect(firstRequest.continuationToken).toBeUndefined();

    const nextButton = screen.getByRole("button", {
      name: "Next",
    }) as HTMLButtonElement;
    expect(nextButton.disabled).toBe(false);

    fireEvent.click(nextButton);

    await waitFor(() => expect(postAuditsSearchMock).toHaveBeenCalledTimes(2));
    const secondRequest = postAuditsSearchMock.mock
      .calls[1][0] as api.AuditSearchRequest;
    expect(secondRequest.maxItemCount).toBe(50);
    expect(secondRequest.continuationToken).toBe("audit-page-2");

    await waitFor(() => expect(screen.getByText("operator-51")).toBeDefined());
    expect(screen.getByText("Showing 51 to 51 of 51 results")).toBeDefined();
    expect(screen.getByText("Page 2 of 2")).toBeDefined();
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "Previous" }));
    expect(screen.getByText("operator-1")).toBeDefined();
    expect(screen.getByText("Page 1 of 2")).toBeDefined();
    expect(postAuditsSearchMock).toHaveBeenCalledTimes(2);
  });

  it("shows record 51 without repeating record 1 when sorted oldest first, and keeps sort and table search across Next and Previous", async () => {
    const page2 = [
      ...makeAudits(51, 2),
      Object.assign(new api.AuditEntry(), {
        auditorName: "other-auditor",
        auditType: "resubmit",
        eventId: "evt-other",
        eventTypeId: "OrderPlaced",
        endpointId: "BillingEndpoint",
        createdAt: moment.utc(Date.parse("2026-12-27T09:00:00Z")),
      }),
    ];
    postAuditsSearchMock
      .mockResolvedValueOnce({
        audits: makeAudits(1, 50),
        continuationToken: "audit-page-2",
      })
      .mockResolvedValueOnce({
        audits: page2,
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Audits"]}>
        <AuditsList />
      </MemoryRouter>,
    );

    await waitFor(() => expect(screen.getByText("operator-1")).toBeDefined());

    fireEvent.click(screen.getByRole("columnheader", { name: /Timestamp/ }));
    const searchBox = screen.getByPlaceholderText("Search...") as HTMLInputElement;
    fireEvent.change(searchBox, { target: { value: "operator-5" } });

    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    await waitFor(() => expect(screen.getByText("operator-51")).toBeDefined());
    expect(screen.queryByText("operator-1")).toBeNull();
    expect(screen.queryByText("other-auditor")).toBeNull();
    expect(searchBox.value).toBe("operator-5");
    expect(screen.getByText("Showing 2 matching of 3 on this page")).toBeDefined();
    const bodyRows = screen.getAllByRole("row").slice(1);
    const auditors = bodyRows.map(
      (row) => within(row).getAllByRole("cell")[2].textContent,
    );
    expect(auditors).toEqual(["operator-52", "operator-51"]);

    fireEvent.click(screen.getByRole("button", { name: "Previous" }));
    expect(screen.getByText("operator-50")).toBeDefined();
    expect(screen.queryByText("operator-1")).toBeNull();
  });

  it("sends one request with the new size and no token when resizing 50 to 25 from page 2", async () => {
    postAuditsSearchMock
      .mockResolvedValueOnce({
        audits: makeAudits(1, 50),
        continuationToken: "audit-50-2",
      })
      .mockResolvedValueOnce({
        audits: makeAudits(51, 50),
        continuationToken: "audit-50-3",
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

    await waitFor(() => expect(screen.getByText("operator-1")).toBeDefined());
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() => expect(screen.getByText("operator-51")).toBeDefined());
    expect(postAuditsSearchMock).toHaveBeenCalledTimes(2);

    fireEvent.change(screen.getByLabelText("Rows per page:"), {
      target: { value: "25" },
    });

    await waitFor(() =>
      expect(screen.getByText("Showing 1 to 25")).toBeDefined(),
    );
    expect(postAuditsSearchMock).toHaveBeenCalledTimes(3);
    const resizeRequest = postAuditsSearchMock.mock
      .calls[2][0] as api.AuditSearchRequest;
    expect(resizeRequest.maxItemCount).toBe(25);
    expect(resizeRequest.continuationToken).toBeUndefined();

    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    await waitFor(() => expect(screen.getByText("operator-26")).toBeDefined());
    expect(screen.getByText("Showing 26 to 27 of 27 results")).toBeDefined();
    expect(screen.getByText("Page 2 of 2")).toBeDefined();
    const pagedRequest = postAuditsSearchMock.mock
      .calls[3][0] as api.AuditSearchRequest;
    expect(pagedRequest.maxItemCount).toBe(25);
    expect(pagedRequest.continuationToken).toBe("audit-25-2");
  });

  it("stays on the current page, shows an error, and allows retrying Next after a failed page load", async () => {
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    try {
      postAuditsSearchMock
        .mockResolvedValueOnce({
          audits: makeAudits(1, 50),
          continuationToken: "audit-page-2",
        })
        .mockRejectedValueOnce(new Error("timeout"))
        .mockResolvedValueOnce({
          audits: makeAudits(51, 1),
          continuationToken: undefined,
        });

      render(
        <MemoryRouter initialEntries={["/Audits"]}>
          <AuditsList />
        </MemoryRouter>,
      );

      await waitFor(() => expect(screen.getByText("operator-1")).toBeDefined());

      fireEvent.click(screen.getByRole("button", { name: "Next" }));

      await waitFor(() =>
        expect(screen.getByRole("alert").textContent).toContain(
          "Failed to load audit entries",
        ),
      );
      expect(screen.getByText("operator-1")).toBeDefined();
      const nextButton = screen.getByRole("button", {
        name: "Next",
      }) as HTMLButtonElement;
      expect(nextButton.disabled).toBe(false);

      fireEvent.click(nextButton);

      await waitFor(() =>
        expect(screen.getByText("operator-51")).toBeDefined(),
      );
      expect(screen.queryByRole("alert")).toBeNull();
    } finally {
      errorSpy.mockRestore();
    }
  });

  it("keeps Next enabled across an empty page that still returns a continuation token", async () => {
    postAuditsSearchMock
      .mockResolvedValueOnce({
        audits: makeAudits(1, 50),
        continuationToken: "audit-2",
      })
      .mockResolvedValueOnce({
        audits: [],
        continuationToken: "audit-3",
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

    await waitFor(() => expect(screen.getByText("operator-1")).toBeDefined());

    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    await waitFor(() =>
      expect(screen.getByText("No audit entries found")).toBeDefined(),
    );
    expect(screen.getByText("Page 2")).toBeDefined();
    const nextButton = screen.getByRole("button", {
      name: "Next",
    }) as HTMLButtonElement;
    expect(nextButton.disabled).toBe(false);

    fireEvent.click(nextButton);

    await waitFor(() => expect(screen.getByText("operator-51")).toBeDefined());
    expect(screen.getByText("Page 3 of 3")).toBeDefined();
    expect(screen.getByText("Showing 51 to 51 of 51 results")).toBeDefined();
    const thirdRequest = postAuditsSearchMock.mock
      .calls[2][0] as api.AuditSearchRequest;
    expect(thirdRequest.continuationToken).toBe("audit-3");
  });

  it("drops the token and stays on page 1 with the final total for an exact 50-record multiple", async () => {
    postAuditsSearchMock
      .mockResolvedValueOnce({
        audits: makeAudits(1, 50),
        continuationToken: "audit-after-50",
      })
      .mockResolvedValueOnce({
        audits: [],
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Audits"]}>
        <AuditsList />
      </MemoryRouter>,
    );

    await waitFor(() =>
      expect(screen.getByText("Showing 1 to 50")).toBeDefined(),
    );
    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    await waitFor(() =>
      expect(screen.getByText("Showing 1 to 50 of 50 results")).toBeDefined(),
    );
    expect(screen.getByText("Page 1 of 1")).toBeDefined();
    expect(screen.getByText("operator-1")).toBeDefined();
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);
  });

  it("drops the token and stays on page 2 with the final total for an exact 100-record multiple", async () => {
    postAuditsSearchMock
      .mockResolvedValueOnce({
        audits: makeAudits(1, 50),
        continuationToken: "audit-2",
      })
      .mockResolvedValueOnce({
        audits: makeAudits(51, 50),
        continuationToken: "audit-3",
      })
      .mockResolvedValueOnce({
        audits: [],
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Audits"]}>
        <AuditsList />
      </MemoryRouter>,
    );

    await waitFor(() =>
      expect(screen.getByText("Showing 1 to 50")).toBeDefined(),
    );
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() =>
      expect(screen.getByText("Showing 51 to 100")).toBeDefined(),
    );

    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() =>
      expect(
        screen.getByText("Showing 51 to 100 of 100 results"),
      ).toBeDefined(),
    );
    expect(screen.getByText("Page 2 of 2")).toBeDefined();
    expect(screen.getByText("operator-51")).toBeDefined();
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);
  });

  it("restarts from page 1 when Search is clicked with unchanged filters", async () => {
    postAuditsSearchMock
      .mockResolvedValueOnce({
        audits: makeAudits(1, 50),
        continuationToken: "audit-2",
      })
      .mockResolvedValueOnce({
        audits: makeAudits(51, 2),
        continuationToken: undefined,
      })
      .mockResolvedValueOnce({
        audits: makeAudits(1, 50),
        continuationToken: "audit-2-fresh",
      });

    render(
      <MemoryRouter initialEntries={["/Audits"]}>
        <AuditsList />
      </MemoryRouter>,
    );

    await waitFor(() => expect(screen.getByText("operator-1")).toBeDefined());
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() => expect(screen.getByText("operator-51")).toBeDefined());

    fireEvent.click(screen.getByRole("button", { name: "Search" }));

    await waitFor(() => expect(postAuditsSearchMock).toHaveBeenCalledTimes(3));
    const restartRequest = postAuditsSearchMock.mock
      .calls[2][0] as api.AuditSearchRequest;
    expect(restartRequest.continuationToken).toBeUndefined();
    expect(restartRequest.maxItemCount).toBe(50);
    await waitFor(() => expect(screen.getByText("Page 1")).toBeDefined());
    expect(screen.getByText("operator-1")).toBeDefined();
  });

  it("removes trailing empty pages and returns to the last populated page when the token runs out", async () => {
    postAuditsSearchMock
      .mockResolvedValueOnce({
        audits: makeAudits(1, 50),
        continuationToken: "audit-2",
      })
      .mockResolvedValueOnce({
        audits: makeAudits(51, 50),
        continuationToken: "audit-3",
      })
      .mockResolvedValueOnce({
        audits: [],
        continuationToken: "audit-4",
      })
      .mockResolvedValueOnce({
        audits: [],
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Audits"]}>
        <AuditsList />
      </MemoryRouter>,
    );

    await waitFor(() =>
      expect(screen.getByText("Showing 1 to 50")).toBeDefined(),
    );
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() =>
      expect(screen.getByText("Showing 51 to 100")).toBeDefined(),
    );
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() => expect(screen.getByText("Page 3")).toBeDefined());

    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() =>
      expect(
        screen.getByText("Showing 51 to 100 of 100 results"),
      ).toBeDefined(),
    );
    expect(screen.getByText("Page 2 of 2")).toBeDefined();
    expect(screen.getByText("operator-51")).toBeDefined();
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "Previous" }));
    expect(screen.getByText("Showing 1 to 50 of 100 results")).toBeDefined();
    expect(screen.getByText("Page 1 of 2")).toBeDefined();
  });
});

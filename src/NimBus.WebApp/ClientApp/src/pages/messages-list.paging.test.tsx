import { describe, it, expect, afterEach, vi } from "vitest";
import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import { MemoryRouter, useNavigate } from "react-router-dom";
import moment from "moment";
import * as api from "api-client";
import MessagesList from "./messages-list";

const { postMessagesSearchMock } = vi.hoisted(() => ({
  postMessagesSearchMock: vi.fn(),
}));

vi.mock("components/ui/toast", () => ({
  useToast: () => ({ addToast: () => {} }),
}));

vi.mock("components/messages/message-filter-pills", async () => {
  const actual = await vi.importActual<
    typeof import("components/messages/message-filter-pills")
  >("components/messages/message-filter-pills");
  return {
    ...actual,
    default: () => <div data-testid="filter-bar-stub" />,
    MessageSearchBox: () => <div data-testid="search-box-stub" />,
  };
});

vi.mock("api-client", async () => {
  const actual =
    await vi.importActual<typeof import("api-client")>("api-client");
  class FakeClient {
    postMessagesSearch = postMessagesSearchMock;
  }
  return {
    ...actual,
    Client: FakeClient,
    CookieAuth: () => ({}),
  };
});

let navigateRef: ReturnType<typeof useNavigate> | undefined;
function NavigationProbe() {
  navigateRef = useNavigate();
  return null;
}

afterEach(() => {
  cleanup();
  navigateRef = undefined;
  postMessagesSearchMock.mockReset();
});

function makeMessages(start: number, count: number): api.Message[] {
  const base = Date.parse("2026-12-27T11:00:00Z");
  return Array.from({ length: count }, (_, i) => {
    const n = start + i;
    return Object.assign(new api.Message(), {
      messageId: `msg-${String(n).padStart(3, "0")}`,
      eventId: `evt-${String(n).padStart(3, "0")}`,
      sessionId: `sess-${String(n).padStart(3, "0")}`,
      eventTypeId: `EventType${n}`,
      messageType: "eventRequest",
      enqueuedTimeUtc: moment.utc(base - n * 60_000),
      from: "StorefrontEndpoint",
      to: "BillingEndpoint",
      endpointId: "BillingEndpoint",
    });
  });
}

describe("MessagesList server paging", () => {
  it("shows Page 1 (not Page 1 of 1) while more rows exist, advances to record 51, and caches Previous", async () => {
    postMessagesSearchMock
      .mockResolvedValueOnce({
        messages: makeMessages(1, 50),
        continuationToken: "tok-page-2",
      })
      .mockResolvedValueOnce({
        messages: makeMessages(51, 1),
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Messages"]}>
        <MessagesList />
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
    expect(screen.queryByText("EventType51")).toBeNull();

    const firstRequest = postMessagesSearchMock.mock
      .calls[0][0] as api.MessageSearchRequest;
    expect(firstRequest.maxItemCount).toBe(50);
    expect(firstRequest.continuationToken).toBeUndefined();

    const nextButton = screen.getByRole("button", {
      name: "Next",
    }) as HTMLButtonElement;
    expect(nextButton.disabled).toBe(false);

    fireEvent.click(nextButton);

    await waitFor(() => expect(postMessagesSearchMock).toHaveBeenCalledTimes(2));
    const secondRequest = postMessagesSearchMock.mock
      .calls[1][0] as api.MessageSearchRequest;
    expect(secondRequest.maxItemCount).toBe(50);
    expect(secondRequest.continuationToken).toBe("tok-page-2");

    await waitFor(() => expect(screen.getByText("EventType51")).toBeDefined());
    expect(screen.getByText("Showing 51 to 51 of 51 results")).toBeDefined();
    expect(screen.getByText("Page 2 of 2")).toBeDefined();
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);

    // Stepping back to Page 1 and forward again uses cached pages without refetching.
    fireEvent.click(screen.getByRole("button", { name: "Previous" }));
    expect(screen.getByText("EventType1")).toBeDefined();
    expect(screen.getByText("Showing 1 to 50 of 51 results")).toBeDefined();
    expect(screen.getByText("Page 1 of 2")).toBeDefined();
    expect(postMessagesSearchMock).toHaveBeenCalledTimes(2);

    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    expect(screen.getByText("EventType51")).toBeDefined();
    expect(postMessagesSearchMock).toHaveBeenCalledTimes(2);
  });

  it("hides the page-scope note when all results fit on one page", async () => {
    postMessagesSearchMock.mockResolvedValueOnce({
      messages: makeMessages(1, 3),
      continuationToken: undefined,
    });

    render(
      <MemoryRouter initialEntries={["/Messages"]}>
        <MessagesList />
      </MemoryRouter>,
    );

    await waitFor(() =>
      expect(screen.getByText("Showing 1 to 3 of 3 results")).toBeDefined(),
    );
    expect(screen.getByText("Page 1 of 1")).toBeDefined();
    expect(
      screen.queryByText("Sorting and search apply to this page"),
    ).toBeNull();
  });

  it("advances across three server pages without eagerly fetching page 3 when page 2 opens", async () => {
    postMessagesSearchMock
      .mockResolvedValueOnce({
        messages: makeMessages(1, 50),
        continuationToken: "tok-2",
      })
      .mockResolvedValueOnce({
        messages: makeMessages(51, 50),
        continuationToken: "tok-3",
      })
      .mockResolvedValueOnce({
        messages: makeMessages(101, 2),
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Messages"]}>
        <MessagesList />
      </MemoryRouter>,
    );

    await waitFor(() =>
      expect(screen.getByText("Showing 1 to 50")).toBeDefined(),
    );

    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    await waitFor(() => expect(screen.getByText("EventType51")).toBeDefined());
    expect(screen.getByText("Page 2")).toBeDefined();
    expect(screen.getByText("Showing 51 to 100")).toBeDefined();
    expect(postMessagesSearchMock).toHaveBeenCalledTimes(2);
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(false);

    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    await waitFor(() => expect(screen.getByText("EventType101")).toBeDefined());
    expect(screen.getByText("Page 3 of 3")).toBeDefined();
    expect(screen.getByText("Showing 101 to 102 of 102 results")).toBeDefined();
    const thirdRequest = postMessagesSearchMock.mock
      .calls[2][0] as api.MessageSearchRequest;
    expect(thirdRequest.maxItemCount).toBe(50);
    expect(thirdRequest.continuationToken).toBe("tok-3");
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);
  });

  it("shows record 51 without repeating record 1 when sorted oldest first, and keeps sort and table search across Next and Previous", async () => {
    const page2 = [
      ...makeMessages(51, 2),
      Object.assign(new api.Message(), {
        messageId: "msg-other",
        eventId: "evt-other",
        sessionId: "sess-other",
        eventTypeId: "OtherKind",
        messageType: "eventRequest",
        enqueuedTimeUtc: moment.utc(Date.parse("2026-12-27T09:00:00Z")),
        from: "StorefrontEndpoint",
        to: "BillingEndpoint",
        endpointId: "BillingEndpoint",
      }),
    ];
    postMessagesSearchMock
      .mockResolvedValueOnce({
        messages: makeMessages(1, 50),
        continuationToken: "tok-page-2",
      })
      .mockResolvedValueOnce({
        messages: page2,
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Messages"]}>
        <MessagesList />
      </MemoryRouter>,
    );

    await waitFor(() => expect(screen.getByText("EventType1")).toBeDefined());

    // Sort ascending (oldest first) on Enqueued and type a toolbar Search filter.
    fireEvent.click(screen.getByRole("columnheader", { name: /Enqueued/ }));
    const searchBox = screen.getByPlaceholderText("Search...") as HTMLInputElement;
    fireEvent.change(searchBox, { target: { value: "EventType5" } });

    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    await waitFor(() => expect(screen.getByText("EventType51")).toBeDefined());
    expect(screen.queryByText("EventType1")).toBeNull();
    // Non-matching row on Page 2 must stay filtered out.
    expect(screen.queryByText("OtherKind")).toBeNull();
    // Both search input and ascending sort order (52 older than 51) are kept on Page 2.
    expect(searchBox.value).toBe("EventType5");
    expect(screen.getByText("Showing 2 matching of 3 on this page")).toBeDefined();
    const bodyRows = screen.getAllByRole("row").slice(1);
    const eventTypes = bodyRows.map(
      (row) => within(row).getAllByRole("cell")[3].textContent,
    );
    expect(eventTypes).toEqual(["EventType52", "EventType51"]);

    // Stepping back to Page 1 keeps the search filter active there too.
    fireEvent.click(screen.getByRole("button", { name: "Previous" }));
    expect(screen.getByText("EventType50")).toBeDefined();
    expect(screen.queryByText("EventType1")).toBeNull();
  });

  it("sends one request with the new size and no token when resizing 50 to 25 from page 2", async () => {
    postMessagesSearchMock
      .mockResolvedValueOnce({
        messages: makeMessages(1, 50),
        continuationToken: "tok-2",
      })
      .mockResolvedValueOnce({
        messages: makeMessages(51, 50),
        continuationToken: "tok-3",
      })
      .mockResolvedValueOnce({
        messages: makeMessages(1, 25),
        continuationToken: "tok-25-2",
      })
      .mockResolvedValueOnce({
        messages: makeMessages(26, 2),
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Messages"]}>
        <MessagesList />
      </MemoryRouter>,
    );

    await waitFor(() => expect(screen.getByText("EventType1")).toBeDefined());
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() => expect(screen.getByText("EventType51")).toBeDefined());
    expect(postMessagesSearchMock).toHaveBeenCalledTimes(2);

    fireEvent.change(screen.getByLabelText("Rows per page:"), {
      target: { value: "25" },
    });

    await waitFor(() =>
      expect(screen.getByText("Showing 1 to 25")).toBeDefined(),
    );
    expect(postMessagesSearchMock).toHaveBeenCalledTimes(3);
    const resizeRequest = postMessagesSearchMock.mock
      .calls[2][0] as api.MessageSearchRequest;
    expect(resizeRequest.maxItemCount).toBe(25);
    expect(resizeRequest.continuationToken).toBeUndefined();

    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    await waitFor(() => expect(screen.getByText("EventType26")).toBeDefined());
    expect(screen.getByText("Showing 26 to 27 of 27 results")).toBeDefined();
    expect(screen.getByText("Page 2 of 2")).toBeDefined();
    const pagedRequest = postMessagesSearchMock.mock
      .calls[3][0] as api.MessageSearchRequest;
    expect(pagedRequest.maxItemCount).toBe(25);
    expect(pagedRequest.continuationToken).toBe("tok-25-2");
  });

  it("sends one request with no token when starting a new search from page 2", async () => {
    postMessagesSearchMock
      .mockResolvedValueOnce({
        messages: makeMessages(1, 50),
        continuationToken: "tok-2",
      })
      .mockResolvedValueOnce({
        messages: makeMessages(51, 50),
        continuationToken: "tok-3",
      })
      .mockResolvedValueOnce({
        messages: makeMessages(99, 1),
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Messages"]}>
        <MessagesList />
        <NavigationProbe />
      </MemoryRouter>,
    );

    await waitFor(() => expect(screen.getByText("EventType1")).toBeDefined());
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() => expect(screen.getByText("EventType51")).toBeDefined());
    expect(postMessagesSearchMock).toHaveBeenCalledTimes(2);

    await act(async () => {
      navigateRef!("/Messages?eventId=evt-099");
    });

    await waitFor(() => expect(screen.getByText("EventType99")).toBeDefined());
    expect(postMessagesSearchMock).toHaveBeenCalledTimes(3);
    const searchRequest = postMessagesSearchMock.mock
      .calls[2][0] as api.MessageSearchRequest;
    expect(searchRequest.maxItemCount).toBe(50);
    expect(searchRequest.continuationToken).toBeUndefined();
    expect(searchRequest.filter?.eventId).toBe("evt-099");
    expect(screen.getByText("Page 1 of 1")).toBeDefined();
  });

  it("stays on the current page, shows an error, and allows retrying Next after a failed page load", async () => {
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    try {
      postMessagesSearchMock
        .mockResolvedValueOnce({
          messages: makeMessages(1, 50),
          continuationToken: "tok-page-2",
        })
        .mockRejectedValueOnce(new Error("timeout"))
        .mockResolvedValueOnce({
          messages: makeMessages(51, 1),
          continuationToken: undefined,
        });

      render(
        <MemoryRouter initialEntries={["/Messages"]}>
          <MessagesList />
        </MemoryRouter>,
      );

      await waitFor(() => expect(screen.getByText("EventType1")).toBeDefined());

      fireEvent.click(screen.getByRole("button", { name: "Next" }));

      await waitFor(() =>
        expect(screen.getByRole("alert").textContent).toContain(
          "Failed to load messages",
        ),
      );
      // Still on Page 1 with rows intact and Next enabled to retry.
      expect(screen.getByText("EventType1")).toBeDefined();
      expect(screen.getByText("Page 1")).toBeDefined();
      const nextButton = screen.getByRole("button", {
        name: "Next",
      }) as HTMLButtonElement;
      expect(nextButton.disabled).toBe(false);

      fireEvent.click(nextButton);

      await waitFor(() =>
        expect(screen.getByText("EventType51")).toBeDefined(),
      );
      expect(screen.queryByRole("alert")).toBeNull();
      const retryRequest = postMessagesSearchMock.mock
        .calls[2][0] as api.MessageSearchRequest;
      expect(retryRequest.continuationToken).toBe("tok-page-2");
    } finally {
      errorSpy.mockRestore();
    }
  });

  it("keeps Next enabled across an empty page that still returns a continuation token", async () => {
    postMessagesSearchMock
      .mockResolvedValueOnce({
        messages: makeMessages(1, 50),
        continuationToken: "tok-2",
      })
      .mockResolvedValueOnce({
        messages: [],
        continuationToken: "tok-3",
      })
      .mockResolvedValueOnce({
        messages: makeMessages(51, 1),
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Messages"]}>
        <MessagesList />
      </MemoryRouter>,
    );

    await waitFor(() => expect(screen.getByText("EventType1")).toBeDefined());

    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    await waitFor(() =>
      expect(screen.getByText("No messages found")).toBeDefined(),
    );
    expect(screen.getByText("Page 2")).toBeDefined();
    const nextButton = screen.getByRole("button", {
      name: "Next",
    }) as HTMLButtonElement;
    expect(nextButton.disabled).toBe(false);

    fireEvent.click(nextButton);

    await waitFor(() => expect(screen.getByText("EventType51")).toBeDefined());
    expect(screen.getByText("Page 3 of 3")).toBeDefined();
    expect(screen.getByText("Showing 51 to 51 of 51 results")).toBeDefined();
    const thirdRequest = postMessagesSearchMock.mock
      .calls[2][0] as api.MessageSearchRequest;
    expect(thirdRequest.continuationToken).toBe("tok-3");
  });

  it("drops the token and stays on page 1 with the final total for an exact 50-record multiple", async () => {
    postMessagesSearchMock
      .mockResolvedValueOnce({
        messages: makeMessages(1, 50),
        continuationToken: "tok-after-50",
      })
      .mockResolvedValueOnce({
        messages: [],
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Messages"]}>
        <MessagesList />
      </MemoryRouter>,
    );

    await waitFor(() =>
      expect(screen.getByText("Showing 1 to 50")).toBeDefined(),
    );
    expect(screen.getByText("Page 1")).toBeDefined();

    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    await waitFor(() =>
      expect(screen.getByText("Showing 1 to 50 of 50 results")).toBeDefined(),
    );
    expect(screen.getByText("Page 1 of 1")).toBeDefined();
    expect(screen.getByText("EventType1")).toBeDefined();
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);
  });

  it("drops the token and stays on page 2 with the final total for an exact 100-record multiple", async () => {
    postMessagesSearchMock
      .mockResolvedValueOnce({
        messages: makeMessages(1, 50),
        continuationToken: "tok-2",
      })
      .mockResolvedValueOnce({
        messages: makeMessages(51, 50),
        continuationToken: "tok-3",
      })
      .mockResolvedValueOnce({
        messages: [],
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Messages"]}>
        <MessagesList />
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
    expect(screen.getByText("EventType51")).toBeDefined();
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "Previous" }));
    expect(screen.getByText("Showing 1 to 50 of 100 results")).toBeDefined();
    expect(screen.getByText("Page 1 of 2")).toBeDefined();
  });

  it("never shows Page 1 of 1 while loading or after an initial fetch error, and cancels late errors on unmount", async () => {
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    try {
      let rejectInitial!: (err: Error) => void;
      postMessagesSearchMock.mockImplementationOnce(
        () =>
          new Promise((_, reject) => {
            rejectInitial = reject;
          }),
      );

      const { unmount } = render(
        <MemoryRouter initialEntries={["/Messages"]}>
          <MessagesList />
        </MemoryRouter>,
      );

      await waitFor(() => expect(rejectInitial).toBeDefined());
      expect(screen.getByText("Loading…")).toBeDefined();
      expect(screen.queryByText(/Page 1 of 1/)).toBeNull();

      // Rejecting after unmount must not log an error.
      unmount();
      await act(async () => {
        rejectInitial(new Error("aborted after unmount"));
        await Promise.resolve();
      });
      expect(errorSpy).not.toHaveBeenCalled();

      // A failed initial fetch while mounted must not claim Page 1 of 1.
      postMessagesSearchMock.mockRejectedValueOnce(new Error("boom"));
      render(
        <MemoryRouter initialEntries={["/Messages"]}>
          <MessagesList />
        </MemoryRouter>,
      );

      await waitFor(() => expect(screen.getByRole("alert")).toBeDefined());
      expect(screen.queryByText(/Page 1 of 1/)).toBeNull();
      expect(screen.queryByText(/Showing /)).toBeNull();
      expect(screen.queryByText("No messages found")).toBeNull();
    } finally {
      errorSpy.mockRestore();
    }
  });

  it("removes trailing empty pages and returns to the last populated page when the token runs out", async () => {
    postMessagesSearchMock
      .mockResolvedValueOnce({
        messages: makeMessages(1, 50),
        continuationToken: "tok-2",
      })
      .mockResolvedValueOnce({
        messages: makeMessages(51, 50),
        continuationToken: "tok-3",
      })
      .mockResolvedValueOnce({
        messages: [],
        continuationToken: "tok-4",
      })
      .mockResolvedValueOnce({
        messages: [],
        continuationToken: undefined,
      });

    render(
      <MemoryRouter initialEntries={["/Messages"]}>
        <MessagesList />
      </MemoryRouter>,
    );

    await waitFor(() =>
      expect(screen.getByText("Showing 1 to 50")).toBeDefined(),
    );
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() =>
      expect(screen.getByText("Showing 51 to 100")).toBeDefined(),
    );
    // Intermediate empty page with a token still advances and keeps Next enabled.
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() => expect(screen.getByText("Page 3")).toBeDefined());

    // Final empty page without a token trims the trailing empty page and returns to Page 2 of 2.
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() =>
      expect(
        screen.getByText("Showing 51 to 100 of 100 results"),
      ).toBeDefined(),
    );
    expect(screen.getByText("Page 2 of 2")).toBeDefined();
    expect(screen.getByText("EventType51")).toBeDefined();
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "Previous" }));
    expect(screen.getByText("Showing 1 to 50 of 100 results")).toBeDefined();
    expect(screen.getByText("Page 1 of 2")).toBeDefined();
  });
});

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

afterEach(() => {
  cleanup();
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
  it("enables Next on a full first page with a continuation token and displays record 51 after clicking Next", async () => {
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
      expect(screen.getByText(/Showing 1 to 50 of 50 results/)).toBeDefined(),
    );
    expect(screen.queryByText("EventType51")).toBeNull();

    const nextButton = screen.getByRole("button", {
      name: "Next",
    }) as HTMLButtonElement;
    expect(nextButton.disabled).toBe(false);

    fireEvent.click(nextButton);

    await waitFor(() => expect(postMessagesSearchMock).toHaveBeenCalledTimes(2));
    const secondRequest = postMessagesSearchMock.mock
      .calls[1][0] as api.MessageSearchRequest;
    expect(secondRequest.continuationToken).toBe("tok-page-2");

    await waitFor(() => expect(screen.getByText("EventType51")).toBeDefined());
    expect(screen.getByText(/Page 2 of 2/)).toBeDefined();
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);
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
      expect(screen.getByText(/Showing 1 to 50 of 50 results/)).toBeDefined(),
    );

    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    await waitFor(() => expect(screen.getByText("EventType51")).toBeDefined());
    expect(screen.getByText(/Page 2 of 2/)).toBeDefined();
    expect(postMessagesSearchMock).toHaveBeenCalledTimes(2);
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(false);

    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    await waitFor(() => expect(screen.getByText("EventType101")).toBeDefined());
    expect(screen.getByText(/Page 3 of 3/)).toBeDefined();
    const thirdRequest = postMessagesSearchMock.mock
      .calls[2][0] as api.MessageSearchRequest;
    expect(thirdRequest.continuationToken).toBe("tok-3");
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);
  });

  it("applies the chosen rows-per-page option when paging to the next server page", async () => {
    postMessagesSearchMock
      .mockResolvedValueOnce({
        messages: makeMessages(1, 50),
        continuationToken: "tok-50",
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

    await waitFor(() => expect(screen.getByText("EventType26")).toBeDefined());
    expect(screen.getByText(/Showing 26 to 27 of 27 results/)).toBeDefined();
    expect(screen.getByText(/Page 2 of 2/)).toBeDefined();
  });
});

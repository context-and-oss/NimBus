import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import * as React from "react";
import * as api from "api-client";
import {
  IdSearchBox,
  MultiSelectContent,
  PillPopover,
  SingleSelectContent,
  TimePill,
} from "./filter-pills";

afterEach(cleanup);

const EMPTY = { period: "", from: "", to: "" };

describe("TimePill", () => {
  it("shows any time and applies a preset, clearing a custom range", () => {
    const onApply = vi.fn();
    render(
      <TimePill
        label="Enqueued"
        value={{ period: "", from: "2026-11-10T08:00", to: "" }}
        onApply={onApply}
      />,
    );

    fireEvent.click(
      screen.getByRole("button", { name: "Enqueued time range" }),
    );
    fireEvent.click(screen.getByRole("button", { name: "Last 7 days" }));

    expect(onApply).toHaveBeenCalledWith({
      period: api.Period._7d,
      from: "",
      to: "",
    });
  });

  it("returns to any time", () => {
    const onApply = vi.fn();
    render(
      <TimePill
        label="Updated"
        value={{ period: api.Period._1d, from: "", to: "" }}
        onApply={onApply}
      />,
    );
    expect(
      screen.getByRole("button", { name: "Updated time range" }).textContent,
    ).toContain("Last 24 hours");

    fireEvent.click(screen.getByRole("button", { name: "Updated time range" }));
    fireEvent.click(screen.getByRole("button", { name: "Any time" }));

    expect(onApply).toHaveBeenCalledWith(EMPTY);
  });

  it("applies a custom range as local input values, longer than 90 days", () => {
    const onApply = vi.fn();
    render(<TimePill label="Enqueued" value={EMPTY} onApply={onApply} />);

    fireEvent.click(
      screen.getByRole("button", { name: "Enqueued time range" }),
    );
    fireEvent.click(screen.getByRole("button", { name: "Custom…" }));
    fireEvent.change(screen.getByLabelText("Start time (local)"), {
      target: { value: "2026-01-01T08:00" },
    });
    fireEvent.change(screen.getByLabelText("End time (local)"), {
      target: { value: "2026-09-21T17:30" },
    });
    fireEvent.click(screen.getByRole("button", { name: "Apply" }));

    expect(onApply).toHaveBeenCalledWith({
      period: "",
      from: "2026-01-01T08:00",
      to: "2026-09-21T17:30",
    });
  });
});

describe("SingleSelectContent", () => {
  it("applies the picked option and closes", () => {
    const onApply = vi.fn();
    render(
      <PillPopover
        label="Message type"
        content={(close) => (
          <SingleSelectContent
            options={[
              { value: "", label: "Any type" },
              { value: "errorResponse", label: "ErrorResponse" },
            ]}
            value=""
            onApply={onApply}
            close={close}
          />
        )}
      >
        Message type
      </PillPopover>,
    );

    fireEvent.click(screen.getByRole("button", { name: "Message type" }));
    expect(
      screen
        .getByRole("button", { name: "Any type" })
        .getAttribute("aria-pressed"),
    ).toBe("true");
    fireEvent.click(screen.getByRole("button", { name: "ErrorResponse" }));

    expect(onApply).toHaveBeenCalledWith("errorResponse");
    expect(screen.queryByRole("dialog")).toBeNull();
  });
});

describe("MultiSelectContent", () => {
  const OPTIONS = [
    { value: "OrderPlaced", label: "OrderPlaced (30)" },
    { value: "OrderShipped", label: "OrderShipped (28)" },
  ];

  function EventTypePill({ onApply }: { onApply: (v: string[]) => void }) {
    const [value, setValue] = React.useState<string[]>([]);
    return (
      <PillPopover
        label="Event type"
        content={(close) => (
          <MultiSelectContent
            options={OPTIONS}
            value={value}
            placeholder="All event types"
            onApply={(next) => {
              setValue(next);
              onApply(next);
            }}
            close={close}
          />
        )}
      >
        Event type
      </PillPopover>
    );
  }

  // The options list is rendered in a portal on the body, outside the pill's own element.
  const pick = (name: string) => {
    const option = screen.getByRole("checkbox", { name });
    fireEvent.mouseDown(option);
    fireEvent.click(option);
  };

  it("picks several options from the list without closing the popover", () => {
    const onApply = vi.fn();
    render(<EventTypePill onApply={onApply} />);

    fireEvent.click(screen.getByRole("button", { name: "Event type" }));
    fireEvent.click(screen.getByPlaceholderText("All event types"));
    pick("OrderPlaced (30)");
    pick("OrderShipped (28)");

    expect(onApply).toHaveBeenLastCalledWith(["OrderPlaced", "OrderShipped"]);
    expect(screen.getByRole("dialog", { name: "Event type" })).toBeTruthy();
  });

  it("still closes the popover on a press outside it", () => {
    render(<EventTypePill onApply={vi.fn()} />);

    fireEvent.click(screen.getByRole("button", { name: "Event type" }));
    fireEvent.click(screen.getByPlaceholderText("All event types"));
    pick("OrderPlaced (30)");
    fireEvent.mouseDown(document.body);

    expect(screen.queryByRole("dialog", { name: "Event type" })).toBeNull();
  });
});

describe("IdSearchBox", () => {
  const prefixes = { event: "eventId", session: "sessionId" } as const;

  it("shows the applied IDs and submits the parsed query on Enter", () => {
    const onSubmit = vi.fn();
    render(
      <IdSearchBox
        label="Search events"
        placeholder="Search"
        prefixes={prefixes}
        bare="eventId"
        value={{ eventId: "e1", sessionId: "" }}
        onSubmit={onSubmit}
      />,
    );
    const box = screen.getByRole("searchbox", { name: "Search events" });
    expect((box as HTMLInputElement).value).toBe("event:e1");

    fireEvent.change(box, { target: { value: "session:s9" } });
    fireEvent.keyDown(box, { key: "Enter" });

    expect(onSubmit).toHaveBeenCalledWith({ eventId: "", sessionId: "s9" });
  });

  it("clears the applied IDs", () => {
    const onSubmit = vi.fn();
    render(
      <IdSearchBox
        label="Search events"
        placeholder="Search"
        prefixes={prefixes}
        bare="eventId"
        value={{ eventId: "", sessionId: "s1" }}
        onSubmit={onSubmit}
      />,
    );
    fireEvent.click(screen.getByRole("button", { name: "Clear search" }));
    expect(onSubmit).toHaveBeenCalledWith({ eventId: "", sessionId: "" });
  });
});

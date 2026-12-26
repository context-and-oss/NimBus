import { afterEach, describe, expect, it, vi } from "vitest";
import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  within,
} from "@testing-library/react";
import { Modal } from "./modal";
import { ToastProvider, emitToast } from "./toast";

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

describe("ToastProvider", () => {
  it("stacks toasts above an open Modal's overlay, so their actions stay clickable", () => {
    render(
      <ToastProvider>
        <Modal isOpen onClose={() => {}} label="Compose">
          dialog
        </Modal>
      </ToastProvider>,
    );

    act(() => emitToast({ title: "Publishing", duration: 0 }));

    const zIndex = (element: HTMLElement | null) => {
      const match = /\bz-(?:\[(\d+)\]|(\d+))/.exec(element?.className ?? "");
      return Number(match?.[1] ?? match?.[2] ?? 0);
    };
    const toastLayer = screen.getByRole("alert").parentElement;
    const overlay = screen.getByRole("dialog").parentElement;

    expect(zIndex(overlay)).toBe(50);
    expect(zIndex(toastLayer)).toBeGreaterThan(zIndex(overlay));
  });

  it("clears pending auto-dismiss timers when the provider unmounts", () => {
    vi.useFakeTimers();

    const { unmount } = render(
      <ToastProvider>
        <div>page</div>
      </ToastProvider>,
    );

    act(() => emitToast({ title: "Saved", duration: 5000 }));
    expect(screen.getByRole("alert")).toBeDefined();
    expect(vi.getTimerCount()).toBe(1);

    unmount();

    expect(vi.getTimerCount()).toBe(0);
  });

  it("clears a toast's own timer when closed by hand while keeping other toasts active", () => {
    vi.useFakeTimers();

    render(
      <ToastProvider>
        <div>page</div>
      </ToastProvider>,
    );

    act(() => {
      emitToast({ title: "First", duration: 5000 });
      emitToast({ title: "Second", duration: 5000 });
    });
    expect(vi.getTimerCount()).toBe(2);

    const [firstAlert] = screen.getAllByRole("alert");
    expect(within(firstAlert).getByText("First")).toBeDefined();
    fireEvent.click(within(firstAlert).getByRole("button"));

    expect(screen.queryByText("First")).toBeNull();
    expect(screen.getByText("Second")).toBeDefined();
    expect(vi.getTimerCount()).toBe(1);

    act(() => {
      vi.advanceTimersByTime(5000);
    });

    expect(screen.queryByRole("alert")).toBeNull();
    expect(vi.getTimerCount()).toBe(0);
  });
});

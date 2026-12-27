import { StrictMode, useEffect, useRef } from "react";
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
import { ToastProvider, emitToast, useToast } from "./toast";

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

  it("still auto-dismisses a toast added during initial mount under StrictMode", () => {
    vi.useFakeTimers();

    const Emitter = () => {
      const { addToast } = useToast();
      const sent = useRef(false);
      useEffect(() => {
        if (sent.current) return;
        sent.current = true;
        addToast({ title: "Mounted" });
      }, [addToast]);
      return null;
    };

    render(
      <StrictMode>
        <ToastProvider>
          <Emitter />
        </ToastProvider>
      </StrictMode>,
    );

    expect(screen.getByText("Mounted")).toBeDefined();

    act(() => {
      vi.advanceTimersByTime(5000);
    });

    expect(screen.queryByRole("alert")).toBeNull();
    expect(vi.getTimerCount()).toBe(0);
  });

  it("does not schedule a timer when a captured addToast is called after unmount", () => {
    vi.useFakeTimers();

    let capturedAddToast: ReturnType<typeof useToast>["addToast"] | undefined;
    const Capture = () => {
      capturedAddToast = useToast().addToast;
      return null;
    };

    const { unmount } = render(
      <ToastProvider>
        <Capture />
      </ToastProvider>,
    );

    unmount();

    act(() => {
      capturedAddToast!({ title: "Late toast", duration: 5000 });
    });

    expect(vi.getTimerCount()).toBe(0);
  });

  it("does not restart a running timer on provider re-render or when another toast is added", () => {
    vi.useFakeTimers();

    const { rerender } = render(
      <ToastProvider>
        <div>v1</div>
      </ToastProvider>,
    );

    act(() => emitToast({ title: "First" }));
    expect(screen.getByText("First")).toBeDefined();
    expect(vi.getTimerCount()).toBe(1);

    act(() => {
      vi.advanceTimersByTime(3000);
    });

    rerender(
      <ToastProvider>
        <div>v2</div>
      </ToastProvider>,
    );
    act(() => emitToast({ title: "Second", duration: 5000 }));
    expect(vi.getTimerCount()).toBe(2);

    act(() => {
      vi.advanceTimersByTime(2000);
    });
    expect(screen.queryByText("First")).toBeNull();
    expect(screen.getByText("Second")).toBeDefined();
    expect(vi.getTimerCount()).toBe(1);

    act(() => {
      vi.advanceTimersByTime(3000);
    });
    expect(screen.queryByText("Second")).toBeNull();
    expect(vi.getTimerCount()).toBe(0);
  });

  it("does not schedule a timer when duration is zero or negative", () => {
    vi.useFakeTimers();

    render(
      <ToastProvider>
        <div>page</div>
      </ToastProvider>,
    );

    act(() => {
      emitToast({ title: "Sticky zero", duration: 0 });
      emitToast({ title: "Sticky negative", duration: -100 });
    });

    expect(screen.getAllByRole("alert")).toHaveLength(2);
    expect(vi.getTimerCount()).toBe(0);
  });
});

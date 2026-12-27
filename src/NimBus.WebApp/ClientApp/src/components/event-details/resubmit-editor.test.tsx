import { afterEach, describe, expect, it, vi } from "vitest";
import {
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
} from "@testing-library/react";
import ResubmitEditor from "./resubmit-editor";

afterEach(cleanup);

describe("ResubmitEditor", () => {
  it("uses history that arrives after the editor opens without overwriting a draft", () => {
    const props = {
      eventTypeId: "Order",
      eventTypes: [],
      onClose: vi.fn(),
      onSubmit: vi.fn(),
    };
    const { rerender } = render(<ResubmitEditor {...props} payload="{}" />);
    rerender(<ResubmitEditor {...props} payload={'{"request":true}'} />);
    const input = screen.getByRole("textbox", {
      name: "Modified event:",
    }) as HTMLTextAreaElement;
    expect(input.value).toBe('{\n  "request": true\n}');
    fireEvent.change(input, { target: { value: '{\n  "draft": true\n}' } });
    rerender(<ResubmitEditor {...props} payload={'{"newer":true}'} />);
    expect(input.value).toBe('{\n  "draft": true\n}');
  });

  it("resubmits whole numbers beyond 2^53 digit for digit", async () => {
    const onSubmit = vi.fn().mockResolvedValue(undefined);
    render(
      <ResubmitEditor
        eventTypeId="Order"
        eventTypes={[]}
        payload={'{"orderNumber":9007199254740993}'}
        onClose={vi.fn()}
        onSubmit={onSubmit}
      />,
    );
    fireEvent.click(screen.getByRole("button", { name: "Resubmit" }));
    await waitFor(() => expect(onSubmit).toHaveBeenCalledTimes(1));
    expect(onSubmit.mock.calls[0][0].eventContent).toBe(
      '{\n  "orderNumber": 9007199254740993\n}',
    );
  });

  it("retains a draft after a rejected command and allows retry", async () => {
    const onSubmit = vi.fn().mockRejectedValue({ status: 503 });
    render(
      <ResubmitEditor
        eventTypeId="Order"
        eventTypes={[]}
        payload="{}"
        onClose={vi.fn()}
        onSubmit={onSubmit}
      />,
    );
    const input = screen.getByRole("textbox", {
      name: "Modified event:",
    }) as HTMLTextAreaElement;
    fireEvent.change(input, { target: { value: '{"draft":true}' } });
    fireEvent.click(screen.getByRole("button", { name: "Resubmit" }));
    expect(await screen.findByRole("alert")).toBeTruthy();
    expect(input.value).toBe('{"draft":true}');
    await waitFor(() =>
      expect(
        (screen.getByRole("button", { name: "Resubmit" }) as HTMLButtonElement)
          .disabled,
      ).toBe(false),
    );
  });

  it("prevents another submission after a stale attempt is refused", async () => {
    render(
      <ResubmitEditor
        eventTypeId="Order"
        eventTypes={[]}
        payload="{}"
        onClose={vi.fn()}
        onSubmit={vi.fn().mockRejectedValue({ status: 409 })}
      />,
    );
    fireEvent.click(screen.getByRole("button", { name: "Resubmit" }));
    await screen.findByRole("alert");
    expect(
      (screen.getByRole("button", { name: "Resubmit" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);
  });

  it("refuses to submit an empty payload when no stored payload is available", () => {
    const onSubmit = vi.fn();
    render(
      <ResubmitEditor
        eventTypeId="Order"
        eventTypes={[]}
        payload={undefined}
        onClose={vi.fn()}
        onSubmit={onSubmit}
      />,
    );
    expect(screen.getByText("The stored payload is not available.")).toBeDefined();
    const submit = screen.getByRole("button", {
      name: "Resubmit",
    }) as HTMLButtonElement;
    expect(submit.disabled).toBe(true);
    fireEvent.click(submit);
    expect(onSubmit).not.toHaveBeenCalled();
  });
});

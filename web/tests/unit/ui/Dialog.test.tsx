import { useState } from "react";
import userEvent from "@testing-library/user-event";
import { expect, it, vi } from "vitest";
import { render, screen, waitFor, within } from "@testing-library/react";
import { WorkDialog } from "../../../src/ui/WorkDialog";
import { Dialog } from "../../../src/ui/Dialog";
import { Button } from "../../../src/ui/Button";

const Example = ({ dismissable }: { dismissable: boolean }) => {
  const [open, setOpen] = useState(false);
  return (
    <>
      <Button
        onPress={() => {
          setOpen(true);
        }}
      >
        Review
      </Button>
      <Dialog
        title="Review change"
        closeLabel="Close"
        description="Check this change."
        isOpen={open}
        isDismissable={dismissable}
        onOpenChange={setOpen}
      >
        <label>
          Draft <input defaultValue="Preserved" />
        </label>
      </Dialog>
    </>
  );
};
it("contains keyboard focus and returns it after allowed dismissal", async () => {
  const user = userEvent.setup();
  render(<Example dismissable />);
  const trigger = screen.getByRole("button", { name: "Review" });
  await user.click(trigger);
  const dialog = screen.getByRole("dialog", { name: "Review change" });
  const input = within(dialog).getByRole("textbox", { name: "Draft" });
  await waitFor(() => {
    expect(within(dialog).getByRole("heading", { name: "Review change" })).toHaveFocus();
  });
  await user.tab();
  expect(input).toHaveFocus();
  await user.tab({ shift: true });
  expect(within(dialog).getByRole("button", { name: "Close" })).toHaveFocus();
  await user.tab();
  expect(input).toHaveFocus();
  await user.keyboard("{Escape}");
  expect(screen.queryByRole("dialog")).toBeNull();
  await waitFor(() => {
    expect(trigger).toHaveFocus();
  });
});
it("does not expose dismissal or accept Escape while a protected operation is pending", async () => {
  const user = userEvent.setup();
  render(<Example dismissable={false} />);
  await user.click(screen.getByRole("button", { name: "Review" }));
  const dialog = screen.getByRole("dialog", { name: "Review change" });
  expect(within(dialog).queryByRole("button", { name: "Close" })).toBeNull();
  await user.keyboard("{Escape}");
  expect(dialog).toBeVisible();
  expect(within(dialog).getByRole("textbox", { name: "Draft" })).toHaveValue("Preserved");
});

it("lets keyboard users enter a read-only work dialog body before its fixed footer", async () => {
  const user = userEvent.setup();
  render(
    <WorkDialog
      title="Read-only review"
      closeLabel="Close"
      isOpen
      isDismissable
      onOpenChange={vi.fn()}
    >
      <p>Complete proposed effects</p>
    </WorkDialog>,
  );
  const dialog = screen.getByRole("dialog", { name: "Read-only review" });
  const body = screen.getByText("Complete proposed effects").closest(".ui-dialog-body")!;
  await waitFor(() => {
    expect(within(dialog).getByRole("heading", { name: "Read-only review" })).toHaveFocus();
  });
  await user.tab();
  expect(body).toHaveFocus();
  expect(body).toHaveAccessibleName("Read-only review");
});

it("does not focus itself after it opened, also when focus is nowhere for a moment", async () => {
  render(
    <Dialog title="Outer" closeLabel="Close" isOpen isDismissable onOpenChange={vi.fn()}>
      <p>Content</p>
    </Dialog>,
  );
  const dialog = screen.getByRole("dialog", { name: "Outer" });
  const title = within(dialog).getByRole("heading", { name: "Outer" });
  expect(title).toHaveFocus();
  let taken = 0;
  dialog.addEventListener("focus", () => {
    taken += 1;
  });
  // As while an inner dialog closes. Without a focused title, react-aria focuses the dialog now and
  // again 500 ms after it opened.
  title.blur();
  await new Promise((resolve) => {
    setTimeout(resolve, 700);
  });
  expect(taken).toBe(0);
});

it("leaves initial focus to a control that takes it", () => {
  const focusOnMount = (node: HTMLInputElement | null) => {
    node?.focus();
  };
  render(
    <Dialog title="Rename" closeLabel="Close" isOpen isDismissable onOpenChange={vi.fn()}>
      <label>
        Name <input ref={focusOnMount} />
      </label>
    </Dialog>,
  );
  expect(screen.getByRole("textbox", { name: "Name" })).toHaveFocus();
});

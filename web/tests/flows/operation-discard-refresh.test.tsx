import { recoveryOptions } from "../support/recovery.fixtures";
import userEvent from "@testing-library/user-event";
import { expect, it, vi } from "vitest";
import { render, screen } from "../support/presentation-test-support";
import { within } from "@testing-library/react";
import { useOperation } from "../../src/operation/useOperation";
import { OperationPanel, OperationDiscard } from "../../src/features/operation/OperationPanel";
const locked = vi.fn();
const Workspace = ({ epoch }: { epoch: number }) => {
  const model = useOperation({
    ...recoveryOptions,
    subject: "PEOPLE",
    kind: "people.register",
    current: null,
    observedCase: null,
    credential: "synthetic",
    onLockChange: locked,
  });
  return (
    <>
      <OperationDiscard model={model} />
      <OperationPanel key={epoch} model={model} current={null} offered={["people.register"]} />
    </>
  );
};
it("preserves an open discard warning when a readonly workspace epoch is replaced", async () => {
  const user = userEvent.setup();
  const view = render(<Workspace epoch={0} />);
  await user.type(
    screen.getByRole("textbox", {
      name: "Sign-in ID",
    }),
    "synthetic-authored",
  );
  await user.click(screen.getAllByRole("button", { name: "Close" })[0]!);
  expect(screen.getByRole("dialog")).toBeVisible();
  view.rerender(<Workspace epoch={1} />);
  const dialog = screen.getByRole("dialog");
  expect(dialog).toBeVisible();
  await user.click(
    within(dialog).getByRole("button", {
      name: "Keep editing",
    }),
  );
  expect(
    screen.getByRole("textbox", {
      name: "Sign-in ID",
    }),
  ).toHaveValue("synthetic-authored");
  await user.click(screen.getAllByRole("button", { name: "Close" })[0]!);
  await user.click(
    within(screen.getByRole("dialog")).getByRole("button", {
      name: "Discard and leave",
    }),
  );
  expect(
    screen.getByRole("textbox", {
      name: "Sign-in ID",
    }),
  ).toHaveValue("");
  expect(locked).toHaveBeenLastCalledWith(false, expect.any(Object));
});

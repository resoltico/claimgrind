import userEvent from "@testing-library/user-event";
import { expect, it, vi } from "vitest";
import type { SessionLimit } from "@contracts/client";
import type { SessionPhase } from "../../../src/session/useSessionEnd";
import { SessionEndNotice } from "../../../src/shell/SessionEndNotice";
import { render, screen } from "../../support/presentation-test-support";

const noticeOf = (limit: SessionLimit, lastCall: boolean): SessionPhase => ({
  kind: "NOTICE",
  notice: { limit, lastCall, endsAt: Date.UTC(2026, 11, 27, 12, 34) },
});

it("keeps its place for announcements and says nothing while the session is open", () => {
  render(<SessionEndNotice phase={{ kind: "OPEN" }} stay={vi.fn()} />);
  expect(screen.getByRole("status")).toHaveTextContent(/^$/u);
  expect(screen.queryByRole("button")).toBeNull();
});

it("offers to stay before an idle end", async () => {
  const stay = vi.fn(() => Promise.resolve());
  const view = render(<SessionEndNotice phase={noticeOf("IDLE", false)} stay={stay} />);
  const status = screen.getByRole("status");
  expect(status).toHaveTextContent(/You will be signed out at \S*34/u);
  await userEvent.click(screen.getByRole("button", { name: "Stay signed in" }));
  expect(stay).toHaveBeenCalledOnce();
  view.rerender(<SessionEndNotice phase={noticeOf("IDLE", true)} stay={stay} />);
  // The same element, or a screen reader would not say the second text.
  expect(screen.getByRole("status")).toBe(status);
  expect(status).toHaveTextContent("You will be signed out in less than 30 seconds.");
});

it.each([false, true])("offers nothing before the end of the sign-in (%s)", (lastCall) => {
  render(<SessionEndNotice phase={noticeOf("SIGN_IN", lastCall)} stay={vi.fn()} />);
  expect(screen.getByRole("status")).toHaveTextContent("You must then sign in again.");
  expect(screen.queryByRole("button")).toBeNull();
});

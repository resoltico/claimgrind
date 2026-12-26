import { act, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { StatusBanner } from "../../../src/ui/StatusBanner";

beforeEach(() => {
  vi.useFakeTimers({ toFake: ["requestAnimationFrame", "cancelAnimationFrame"] });
});
afterEach(() => {
  vi.useRealTimers();
});

const nextFrame = () => {
  act(() => {
    vi.advanceTimersToNextFrame();
  });
};

const page = (shouldFocus: () => boolean) => (
  <>
    <button type="button">Add account</button>
    <StatusBanner tone="success" shouldFocus={shouldFocus}>
      Recorded change
    </StatusBanner>
  </>
);

it("takes the focus in the frame after it appears", () => {
  render(page(() => true));
  nextFrame();
  expect(screen.getByRole("status")).toHaveFocus();
});

it.each(["pointerDown", "keyDown", "click"] as const)(
  "leaves the focus to a person whose %s comes first, for good",
  (action) => {
    let turns = 1;
    const once = () => turns-- > 0;
    const { rerender } = render(page(once));
    const button = screen.getByRole("button", { name: "Add account" });
    button.focus();
    fireEvent[action](button);
    nextFrame();
    expect(button).toHaveFocus();
    // A later confirmation of access hands the banner a new question; its turn is over.
    rerender(page(() => once()));
    nextFrame();
    expect(button).toHaveFocus();
  },
);

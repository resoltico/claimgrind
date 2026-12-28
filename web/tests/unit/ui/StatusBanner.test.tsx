import { act, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { StatusBanner } from "../../../src/ui/StatusBanner";

beforeEach(() => {
  vi.useFakeTimers({ toFake: ["requestAnimationFrame", "cancelAnimationFrame"] });
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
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

it("comes back into view when the window changes its width, not its height alone", () => {
  render(page(() => true));
  const banner = screen.getByRole("status");
  const reveal = vi.fn();
  banner.scrollIntoView = reveal;
  nextFrame();
  expect(banner).toHaveFocus();
  reveal.mockClear();
  const resize = (width: number, height: number) => {
    vi.stubGlobal("innerWidth", width);
    vi.stubGlobal("innerHeight", height);
    fireEvent(window, new Event("resize"));
  };
  const { innerWidth, innerHeight } = window;
  // A phone's browser hides its toolbar while its reader scrolls away from the notice.
  resize(innerWidth, innerHeight + 60);
  expect(reveal).not.toHaveBeenCalled();
  resize(innerWidth / 2, innerHeight + 60);
  expect(reveal).toHaveBeenCalledOnce();
  resize(innerWidth / 2, innerHeight);
  expect(reveal).toHaveBeenCalledOnce();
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

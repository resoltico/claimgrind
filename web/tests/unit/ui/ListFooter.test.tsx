import userEvent from "@testing-library/user-event";
import { expect, it, vi } from "vitest";
import type { PageMoves } from "../../../src/hooks/useEndpointPage";
import { ListFooter } from "../../../src/ui/ListFooter";
import { render, screen } from "../../support/presentation-test-support";
import { workBasis } from "../../support/inputs";

const moves = (change: Partial<PageMoves> = {}): PageMoves => ({
  number: 1,
  loading: false,
  listChanged: false,
  restarted: false,
  previous: null,
  next: null,
  first: vi.fn(),
  ...change,
});
const footer = (change?: Partial<PageMoves>, count = 2) => (
  <>
    <h1 id="list-title" tabIndex={-1}>
      Synthetic list
    </h1>
    <ListFooter
      subject="cases"
      count={count}
      basis={workBasis}
      moves={moves(change)}
      top="list-title"
      refresh={vi.fn()}
    />
  </>
);
/** The live regions of the page number and of the notices. Both are always there. */
const announced = () => screen.getAllByRole("status").map(({ textContent }) => textContent);
const button = (name: string) => screen.getByRole("button", { name });

it("uses plural-safe shown counts and offers pages only when there are several", () => {
  const { rerender } = render(footer({}, 1));
  expect(screen.getByText("1 case shown")).toBeVisible();
  expect(screen.queryByRole("button", { name: /page/iu })).toBeNull();
  expect(screen.queryByText("Page 1")).toBeNull();
  rerender(footer({ next: vi.fn() }));
  expect(screen.getByText("2 cases shown")).toBeVisible();
  expect(button("Next page")).toBeEnabled();
  expect(button("Refresh")).toBeVisible();
});

it("keeps both buttons in place, disabled where there is no page or while one loads", () => {
  const { rerender } = render(footer({ next: vi.fn() }));
  const group = screen.getByRole("group", { name: "Pages" });
  const order = () => [...group.children].map((child) => child.textContent);
  expect(order()).toEqual(["Previous page", "Page 1", "Next page", ""]);
  expect(button("Previous page")).toBeDisabled();
  rerender(footer({ number: 3, previous: vi.fn() }));
  expect(order()).toEqual(["Previous page", "Page 3", "Next page", ""]);
  expect(button("Next page")).toBeDisabled();
  // The number is in a live region that was there before, so the new page is announced.
  expect(announced()).toEqual(["Page 3", ""]);
  rerender(footer({ number: 2, previous: vi.fn(), next: vi.fn(), loading: true }));
  expect(button("Previous page")).toBeDisabled();
  expect(button("Next page")).toBeDisabled();
});

it("turns the page from the keyboard and puts focus and view at the start of the list", async () => {
  const next = vi.fn();
  render(footer({ next }));
  const title = screen.getByRole("heading", { name: "Synthetic list" });
  const scroll = vi.fn();
  title.scrollIntoView = scroll;
  button("Next page").focus();
  await userEvent.keyboard("{Enter}");
  expect(next).toHaveBeenCalledOnce();
  expect(title).toHaveFocus();
  expect(scroll).toHaveBeenCalledExactlyOnceWith({ block: "start" });
});

it("announces once that the list changed and offers the first page", async () => {
  const first = vi.fn();
  const second = { number: 2, previous: vi.fn(), first };
  const { rerender } = render(footer(second));
  const [, notice] = screen.getAllByRole("status");
  const changes: MutationRecord[] = [];
  const observer = new MutationObserver((records) => changes.push(...records));
  observer.observe(notice!, { childList: true, characterData: true, subtree: true });
  rerender(footer({ ...second, listChanged: true }));
  // The region was there before its text came, so a screen reader says it.
  expect(notice).toBeInTheDocument();
  expect(notice).toHaveTextContent("This list has changed.");
  await Promise.resolve();
  expect(changes.splice(0)).not.toHaveLength(0);
  // A refresh that finds the same leaves it alone.
  rerender(footer({ ...second, listChanged: true }));
  await Promise.resolve();
  expect(changes).toHaveLength(0);
  observer.disconnect();
  await userEvent.click(button("First page"));
  expect(first).toHaveBeenCalledOnce();
});

it("says that the first page is shown because the place in the list was refused", () => {
  render(footer({ restarted: true }));
  expect(announced()).toEqual([
    "Page 1",
    "Your place in this list is no longer valid. This is the first page.",
  ]);
});

import { act, fireEvent } from "@testing-library/react";
import { useLayoutEffect } from "react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import type { EndpointCache } from "../../../src/hooks/endpointCache";
import { useEndpointCache } from "../../../src/hooks/EndpointProvider";
import type { PrivateView } from "../../../src/hooks/displayLease";
import { navigate } from "../../../src/routing/navigation";
import { useKeptScroll } from "../../../src/shell/useKeptScroll";
import { render } from "../../support/presentation-test-support";

const windowHeight = 500;
let scrollHeight = 0;
let scrollY = 0;
let cache: EndpointCache;
let answer: ReturnType<PrivateView["answer"]> = null;

/** As a browser does it: a page that gets shorter moves up only as far as it must. */
const resize = (height: number) => {
  scrollHeight = height;
  const top = Math.min(scrollY, height - windowHeight);
  if (top !== scrollY) {
    scrollY = top;
    fireEvent.scroll(document);
  }
};
const scrollBy = (move: number) => {
  scrollY += move;
  fireEvent.scroll(document);
};
const Page = ({ owner = "ada" }: { owner?: string }) => {
  const endpoints = useEndpointCache()!;
  useKeptScroll(owner);
  useLayoutEffect(() => {
    cache = endpoints;
    return endpoints.views.register({
      key: "view",
      leads: false,
      answer: () => answer,
      refresh: () => Promise.resolve({ kind: "RENEWED" }),
    });
  }, [endpoints]);
  return <button type="button">Elsewhere</button>;
};
const mask = () => {
  act(() => {
    cache.changeDisplay(false);
    // The page is shorter for a moment while it changes, so it moves up more than it must.
    scrollHeight = 600;
    if (scrollY > 99.5) {
      scrollBy(99.5 - scrollY);
    }
    cache.changeDisplay(true);
  });
};
const answered = async (height = 3000) => {
  await act(async () => {
    resize(height);
    answer = { sent: { monotonic: performance.now(), wall: Date.now() }, facts: true };
    cache.views.changed();
    await Promise.resolve();
  });
};

beforeEach(() => {
  vi.stubGlobal("innerHeight", windowHeight);
  vi.spyOn(window, "scrollY", "get").mockImplementation(() => scrollY);
  vi.spyOn(document.documentElement, "scrollHeight", "get").mockImplementation(() => scrollHeight);
  vi.spyOn(window, "scrollTo").mockImplementation((options) => {
    scrollY = (options as unknown as ScrollToOptions).top!;
  });
  scrollHeight = 3000;
  scrollY = 1200;
  answer = { sent: { monotonic: performance.now(), wall: Date.now() }, facts: true };
});
afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

it("returns to the place of the reader once every view has its answer", async () => {
  render(<Page />);
  const waits = () => document.documentElement.hasAttribute("data-cc-keeps-place");
  expect(waits()).toBe(false);
  mask();
  expect(waits()).toBe(true);
  expect(scrollY).toBe(99.5);
  await act(async () => {
    resize(3000);
    cache.views.changed();
    await Promise.resolve();
  });
  expect(scrollY).toBe(99.5);
  await answered();
  expect(scrollY).toBe(1200);
  expect(waits()).toBe(false);
});

it("keeps the first place through a second mask before the answers", async () => {
  render(<Page />);
  mask();
  mask();
  fireEvent.keyDown(document.body, { key: "Control" });
  await answered();
  expect(scrollY).toBe(1200);
});

it.each<[string, () => void]>([
  ["turned the wheel", () => fireEvent.wheel(document.body)],
  ["moved the page by touch", () => fireEvent.touchMove(document.body)],
  ["pressed a key", () => fireEvent.keyDown(document.body, { key: "PageUp" })],
  [
    "dragged the scrollbar up",
    () => {
      scrollBy(-60);
    },
  ],
  [
    "dragged the scrollbar down",
    () => {
      // Part of the page is back already, so there is somewhere to go.
      resize(800);
      scrollBy(30);
      scrollBy(30);
    },
  ],
  [
    "moved the focus",
    () => {
      document.querySelector("button")!.focus();
    },
  ],
  [
    "opened another page",
    () => {
      navigate("/settings");
    },
  ],
])("leaves a reader alone who %s meanwhile", async (_what, move) => {
  render(<Page />);
  mask();
  act(move);
  const before = scrollY;
  await answered();
  expect(scrollY).toBe(before);
});

it("does nothing for another person", async () => {
  const view = render(<Page />);
  mask();
  view.rerender(<Page owner="ben" />);
  await answered();
  expect(scrollY).toBe(99.5);
});

it("does nothing after a refusal", async () => {
  render(<Page />);
  mask();
  act(() => {
    cache.observeOperationRefusal();
  });
  await answered();
  expect(scrollY).toBe(99.5);
});

it("does nothing on a page that became too short, also when it grows later", async () => {
  render(<Page />);
  mask();
  await answered(900);
  expect(scrollY).toBe(99.5);
  await answered();
  expect(scrollY).toBe(99.5);
});

it.each<[string, () => void]>([
  [
    "a refusal",
    () => {
      cache.observeOperationRefusal();
    },
  ],
  [
    "another page",
    () => {
      navigate("/cases");
    },
  ],
  [
    "a scroll by the reader",
    () => {
      fireEvent.wheel(document.body);
    },
  ],
])("lets the browser hold on to what is in view again after %s", async (_what, move) => {
  render(<Page />);
  mask();
  const waits = () => document.documentElement.hasAttribute("data-cc-keeps-place");
  expect(waits()).toBe(true);
  act(move);
  await answered();
  expect(waits()).toBe(false);
});

it("lets the browser hold on to what is in view again when the workspace leaves", () => {
  const view = render(<Page />);
  mask();
  view.unmount();
  expect(document.documentElement).not.toHaveAttribute("data-cc-keeps-place");
});

it("knows the place that the browser has not reported yet", async () => {
  render(<Page />);
  scrollY = 700;
  mask();
  await answered();
  expect(scrollY).toBe(700);
});

it("remembers no place that the reader left", async () => {
  render(<Page />);
  mask();
  fireEvent.wheel(document.body);
  await answered(2000);
  mask();
  await answered(2000);
  expect(scrollY).toBe(99.5);
});

it("knows the place although the page was short before the mask", async () => {
  render(<Page />);
  await act(async () => {
    scrollHeight = 600;
    scrollY = 0;
    cache.changeDisplay(false);
    fireEvent.scroll(document);
    cache.changeDisplay(true);
    await Promise.resolve();
  });
  await answered();
  expect(scrollY).toBe(1200);
});

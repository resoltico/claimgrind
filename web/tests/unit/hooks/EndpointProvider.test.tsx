import { act, fireEvent, render, screen } from "@testing-library/react";
import { useCallback, useEffect, useSyncExternalStore } from "react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import {
  EndpointProvider,
  useDisplayGeneration,
  useEndpointCache,
} from "../../../src/hooks/EndpointProvider";
import { humanReadReply } from "../../support/human-read-reply.fixtures";
import { activeRequester } from "../../support/human-requester.fixtures";

const read = vi.fn(() =>
  Promise.resolve({
    kind: "outcome" as const,
    status: 200,
    value: humanReadReply("context", activeRequester),
  }),
);

const Fixture = () => {
  const cache = useEndpointCache()!;
  const key = `probe-${useDisplayGeneration()}`;
  const snapshot = useSyncExternalStore(
    useCallback((listener: () => void) => cache.subscribe(key, listener), [cache, key]),
    () => cache.snapshot(key),
  );
  useEffect(() => {
    void cache.fetch(key, read);
  }, [cache, key]);
  return (
    <div data-version={snapshot.version}>
      {snapshot.result?.kind === "outcome" ? "PRIVATE_RESULT" : "masked"}
    </div>
  );
};

/** Every event after which the provider may ask again, in the order of a test. */
const heard: string[] = [];
const events = ["pageshow", "pagehide", "focus", "online", "offline", "visibilitychange"];
const hear = ({ type, isTrusted }: Event) => {
  heard.push(`${type} at ${performance.now().toFixed(1)}${isTrusted ? "" : " (by a script)"}`);
};
const listening = { capture: true };
beforeEach(() => {
  heard.length = 0;
  events.forEach((type) => {
    window.addEventListener(type, hear, listening);
  });
});
afterEach(() => {
  events.forEach((type) => {
    window.removeEventListener(type, hear, listening);
  });
  vi.restoreAllMocks();
  read.mockClear();
});
/** A second read was once seen on a CI runner only. The message then names what asked for it. */
const expectOneRead = () => {
  const state = `${document.readyState}, ${document.visibilityState}`;
  expect(
    read,
    `Events: ${heard.join(", ") || "none"}; the page is ${state}`,
  ).toHaveBeenCalledOnce();
};

it("admits the visible online control", async () => {
  vi.spyOn(document, "visibilityState", "get").mockReturnValue("visible");
  vi.spyOn(navigator, "onLine", "get").mockReturnValue(true);
  render(
    <EndpointProvider>
      <Fixture />
    </EndpointProvider>,
  );
  expect(await screen.findByText("PRIVATE_RESULT")).toBeInTheDocument();
  expectOneRead();
});

it("reads once although the page load ends after the first answer", async () => {
  render(
    <EndpointProvider>
      <Fixture />
    </EndpointProvider>,
  );
  expect(await screen.findByText("PRIVATE_RESULT")).toBeInTheDocument();
  fireEvent(window, new PageTransitionEvent("pageshow", { persisted: false }));
  expect(screen.getByText("PRIVATE_RESULT")).toBeInTheDocument();
  expectOneRead();
});

it("masks a page that was left and reads again when it returns", async () => {
  render(
    <EndpointProvider>
      <Fixture />
    </EndpointProvider>,
  );
  expect(await screen.findByText("PRIVATE_RESULT")).toBeInTheDocument();
  fireEvent(window, new PageTransitionEvent("pagehide", { persisted: true }));
  expect(screen.getByText("masked")).toBeInTheDocument();
  expectOneRead();
  fireEvent(window, new PageTransitionEvent("pageshow", { persisted: true }));
  expect(await screen.findByText("PRIVATE_RESULT")).toBeInTheDocument();
  expect(read).toHaveBeenCalledTimes(2);
});

it.each([
  ["hidden", true],
  ["visible", false],
] as const)(
  "waits for availability and a new request when initially %s and online=%s",
  async (visibility, online) => {
    const visible = vi.spyOn(document, "visibilityState", "get").mockReturnValue(visibility);
    const connected = vi.spyOn(navigator, "onLine", "get").mockReturnValue(online);
    render(
      <EndpointProvider>
        <Fixture />
      </EndpointProvider>,
    );
    expect(screen.getByText("masked")).toBeInTheDocument();
    expect(read).not.toHaveBeenCalled();

    visible.mockReturnValue("visible");
    connected.mockReturnValue(true);
    act(() => {
      window.dispatchEvent(new Event("online"));
    });
    expect(await screen.findByText("PRIVATE_RESULT")).toBeInTheDocument();
    expectOneRead();
  },
);

/** Frames run by hand, so a test can say what happened before the next paint. */
const paused = () => {
  const frames = new Map<number, FrameRequestCallback>();
  let last = 0;
  vi.spyOn(globalThis, "requestAnimationFrame").mockImplementation((callback) => {
    frames.set(++last, callback);
    return last;
  });
  vi.spyOn(globalThis, "cancelAnimationFrame").mockImplementation((id) => {
    frames.delete(id);
  });
  let monotonic = 1_000;
  let wall = 1_800_000_000_000;
  vi.spyOn(performance, "now").mockImplementation(() => monotonic);
  vi.spyOn(Date, "now").mockImplementation(() => wall);
  return {
    pass: (elapsed: { monotonic: number; wall: number }) => {
      monotonic += elapsed.monotonic;
      wall += elapsed.wall;
    },
    beforeNextPaint: () => {
      const due = [...frames.values()];
      frames.clear();
      due.forEach((frame) => {
        frame(monotonic);
      });
    },
  };
};
const Leased = () => {
  const cache = useEndpointCache()!;
  useEffect(
    () =>
      cache.views.register({
        key: "leased",
        leads: false,
        answer: () => cache.answer(`probe-${cache.display()}`),
        refresh: () => cache.refresh(`probe-${cache.display()}`, read),
      }),
    [cache],
  );
  return <Fixture />;
};
const showLeased = async () => {
  vi.spyOn(document, "visibilityState", "get").mockReturnValue("visible");
  vi.spyOn(navigator, "onLine", "get").mockReturnValue(true);
  const clock = paused();
  render(
    <EndpointProvider>
      <Leased />
    </EndpointProvider>,
  );
  expect(await screen.findByText("PRIVATE_RESULT")).toBeInTheDocument();
  return clock;
};

it("masks before the first paint after a sleep that the monotonic clock did not count", async () => {
  const clock = await showLeased();
  clock.pass({ monotonic: 16, wall: 60 * 60 * 1000 });
  clock.beforeNextPaint();
  expect(screen.getByText("masked")).toBeInTheDocument();
  expect(await screen.findByText("PRIVATE_RESULT")).toBeInTheDocument();
  expect(read).toHaveBeenCalledTimes(2);
});

it("keeps facts on screen when a window that stayed visible gets focus, and asks again", async () => {
  const clock = await showLeased();
  clock.pass({ monotonic: 5_000, wall: 5_000 });
  act(() => {
    window.dispatchEvent(new Event("focus"));
  });
  expect(screen.getByText("PRIVATE_RESULT")).toBeInTheDocument();
  await vi.waitFor(() => {
    expect(read).toHaveBeenCalledTimes(2);
  });
  await act(() => Promise.resolve());
  expect(screen.getByText("PRIVATE_RESULT")).toBeInTheDocument();
});

it("masks when focus returns after the lease ended", async () => {
  const clock = await showLeased();
  clock.pass({ monotonic: 0, wall: 15_000 });
  act(() => {
    window.dispatchEvent(new Event("focus"));
  });
  expect(screen.getByText("masked")).toBeInTheDocument();
  expect(await screen.findByText("PRIVATE_RESULT")).toBeInTheDocument();
});

it.each(["pointerup", "pointercancel", "blur"])(
  "shows a renewed answer only after the press that it met ended with %s",
  async (ending) => {
    await showLeased();
    const shown = () => screen.getByText("PRIVATE_RESULT").dataset["version"];
    const before = shown();
    // A click into a window without the focus first gives it the focus.
    act(() => {
      window.dispatchEvent(new Event("focus"));
      window.dispatchEvent(new PointerEvent("pointerdown", { pointerId: 1 }));
    });
    await vi.waitFor(() => {
      expect(read).toHaveBeenCalledTimes(2);
    });
    await act(async () => {
      await new Promise((resolve) => {
        setTimeout(resolve, 80);
      });
    });
    expect(shown()).toBe(before);
    act(() => {
      window.dispatchEvent(
        ending === "blur" ? new Event(ending) : new PointerEvent(ending, { pointerId: 1 }),
      );
    });
    await vi.waitFor(() => {
      expect(shown()).not.toBe(before);
    });
  },
);

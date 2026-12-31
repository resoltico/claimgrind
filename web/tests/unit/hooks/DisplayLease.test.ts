import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { ApiResult, EndpointOutcome } from "../../../src/protocol/types";
import { localNotice } from "../../../src/protocol/notices";
import { EndpointCache, refreshResult } from "../../../src/hooks/endpointCache";
import {
  displayRefreshMs,
  privateDisplayLifetimeMs,
  type RefreshResult,
} from "../../../src/hooks/displayLease";
import { longestClickMs } from "../../../src/hooks/pointerPress";
import { humanReadReply } from "../../support/human-read-reply.fixtures";
import { activeRequester } from "../../support/human-requester.fixtures";

type Reply = ApiResult<EndpointOutcome>;
const answered = (requester = activeRequester): Reply => ({
  kind: "outcome",
  status: 200,
  value: humanReadReply("context", requester),
});
const busy = (retryAfterMs?: number): Reply => ({
  kind: "hostFailure",
  status: 429,
  failure: { code: "RATE_LIMITED", phase: "NOT_STARTED" },
  ...(retryAfterMs === undefined ? {} : { retryAfterMs }),
});
const refused: Reply = {
  kind: "hostFailure",
  status: 401,
  failure: { code: "SESSION_REJECTED", phase: "NOT_STARTED" },
};
const unreachable: Reply = { kind: "deliveryFailure", notice: localNotice("unreachable") };

let monotonic = 0;
let wall = 0;
const pass = (milliseconds: number) => {
  monotonic += milliseconds;
  wall += milliseconds;
};
/** Lets every answered promise run on; the mocked clocks do not move. */
const settle = () =>
  new Promise<void>((resolve) => {
    setTimeout(resolve, 0);
  });

beforeEach(() => {
  monotonic = 1_000;
  wall = 1_800_000_000_000;
  vi.spyOn(performance, "now").mockImplementation(() => monotonic);
  vi.spyOn(Date, "now").mockImplementation(() => wall);
});
afterEach(() => {
  vi.restoreAllMocks();
});

/** One mounted view whose every request is counted and answered in turn. */
const show = async (
  cache: EndpointCache,
  key: string,
  replies: (Reply | Promise<Reply>)[] = [],
  leads = false,
) => {
  const request = vi.fn(() => Promise.resolve(replies.shift() ?? answered()));
  cache.subscribe(key, () => undefined);
  const leave = cache.views.register({
    key,
    leads,
    answer: () => cache.answer(key),
    refresh: () => cache.refresh(key, request),
  });
  await cache.fetch(key, request);
  return { request, leave, shown: () => cache.snapshot(key).previous !== null };
};

describe("the clocks", () => {
  it("counts from the sending of the request, not from its reply", async () => {
    const cache = new EndpointCache();
    const held = Promise.withResolvers<Reply>();
    const view = show(cache, "slow", [held.promise]);
    pass(6_000);
    held.resolve(answered());
    const { shown } = await view;
    expect(shown()).toBe(true);
    pass(privateDisplayLifetimeMs - 6_000 - 1);
    expect(shown()).toBe(true);
    pass(1);
    expect(shown()).toBe(false);
  });

  it("ends when the wall clock passed the deadline while the monotonic clock slept", async () => {
    const cache = new EndpointCache();
    const { shown } = await show(cache, "asleep");
    monotonic += 5;
    wall += privateDisplayLifetimeMs - 1;
    expect(shown()).toBe(true);
    wall += 1;
    expect(shown()).toBe(false);
  });

  it("ends when the monotonic clock passed the deadline while the wall clock stood", async () => {
    const cache = new EndpointCache();
    const { shown } = await show(cache, "stopped wall clock");
    monotonic += privateDisplayLifetimeMs;
    expect(shown()).toBe(false);
  });

  it.each([2_000, 6 * 60 * 60 * 1000])(
    "ends at once when the wall clock is set back by %i ms, since a sleep could hide behind it",
    async (back) => {
      const cache = new EndpointCache();
      const { shown } = await show(cache, "set back");
      pass(3_000);
      expect(shown()).toBe(true);
      wall -= back;
      expect(shown()).toBe(false);
    },
  );

  it("tolerates the small steps of an ordinary clock correction", async () => {
    const cache = new EndpointCache();
    const { shown } = await show(cache, "corrected");
    pass(3_000);
    wall -= 200;
    pass(privateDisplayLifetimeMs - 3_001);
    expect(shown()).toBe(true);
    pass(1);
    expect(shown()).toBe(false);
  });

  it("does not show an answer that arrives after its own deadline, nor mask others", async () => {
    const cache = new EndpointCache();
    const held = Promise.withResolvers<Reply>();
    const late = show(cache, "late", [held.promise]);
    pass(5_000);
    const other = await show(cache, "in time");
    pass(privateDisplayLifetimeMs - 5_000);
    held.resolve(answered());
    expect((await late).shown()).toBe(false);
    expect(other.shown()).toBe(true);
  });
});

describe("the refresh", () => {
  it("renews the lease without a mask, and is not due earlier", async () => {
    const cache = new EndpointCache();
    const { request, shown } = await show(cache, "case");
    const display = cache.display();
    pass(displayRefreshMs - 1);
    cache.refreshes.startWhenDue();
    expect(request).toHaveBeenCalledTimes(1);
    pass(1);
    cache.refreshes.startWhenDue();
    await settle();
    expect(request).toHaveBeenCalledTimes(2);
    pass(privateDisplayLifetimeMs - 1);
    expect(shown()).toBe(true);
    expect(cache.display()).toBe(display);
  });

  it("lets the old deadline stand for the whole page while one view is slow", async () => {
    const cache = new EndpointCache();
    const held = Promise.withResolvers<Reply>();
    const fast = await show(cache, "fast");
    const slow = await show(cache, "slow", [answered(), held.promise]);
    pass(displayRefreshMs);
    cache.refreshes.startWhenDue();
    await settle();
    expect(fast.request).toHaveBeenCalledTimes(2);
    pass(privateDisplayLifetimeMs - displayRefreshMs);
    expect(fast.shown()).toBe(false);
    cache.changeDisplay(true);
    held.resolve(answered());
    await settle();
    expect(slow.shown()).toBe(false);
  });

  it("reads the requester alone first, then at most three views at once", async () => {
    const cache = new EndpointCache();
    const requester = Promise.withResolvers<Reply>();
    const context = await show(cache, "context", [answered(), requester.promise], true);
    const waits = Array.from({ length: 5 }, () => Promise.withResolvers<Reply>());
    const views = await Promise.all(
      waits.map((wait, index) => show(cache, `view ${index}`, [answered(), wait.promise])),
    );
    const refreshed = () => views.filter(({ request }) => request.mock.calls.length === 2).length;
    const round = cache.refreshes.revalidate();
    await settle();
    expect(context.request).toHaveBeenCalledTimes(2);
    expect(refreshed()).toBe(0);
    requester.resolve(answered());
    await settle();
    expect(refreshed()).toBe(3);
    waits[0]!.resolve(answered());
    await settle();
    expect(refreshed()).toBe(4);
    waits.forEach((wait) => {
      wait.resolve(answered());
    });
    await round;
    expect(refreshed()).toBe(5);
  });

  it("never runs two at once, and a request during one gets the next", async () => {
    const cache = new EndpointCache();
    const held = Promise.withResolvers<Reply>();
    const { request } = await show(cache, "case", [answered(), held.promise]);
    void cache.refreshes.revalidate();
    const next = cache.refreshes.revalidate();
    expect(cache.refreshes.revalidate()).toBe(next);
    await settle();
    expect(request).toHaveBeenCalledTimes(2);
    held.resolve(answered());
    await next;
    expect(request).toHaveBeenCalledTimes(3);
  });

  it.each([
    ["a refusal", refused],
    [
      "another account",
      answered({
        ...activeRequester,
        subject: { ...activeRequester.subject, actorId: "01980a10-0000-7000-8000-0000000000ff" },
      }),
    ],
    [
      "changed authority",
      answered({
        ...activeRequester,
        subject: { ...activeRequester.subject, authorityVersion: 999 },
      }),
    ],
  ])("masks every other view at once after %s", async (name, reply) => {
    const cache = new EndpointCache();
    const other = await show(cache, "case");
    const context = await show(cache, "context", [answered(), reply], true);
    const display = cache.display();
    await cache.refreshes.revalidate();
    expect(cache.display()).toBeGreaterThan(display);
    expect(other.shown()).toBe(false);
    // The answer that shows the change was read under the new access. It alone stays.
    expect(context.shown()).toBe(name !== "a refusal");
    expect(other.request).toHaveBeenCalledTimes(1);
  });

  it("still masks for a refusal that arrives after another view failed", async () => {
    const cache = new EndpointCache();
    const held = Promise.withResolvers<Reply>();
    const failing = await show(cache, "failing", [answered(), unreachable]);
    await show(cache, "refusing", [answered(), held.promise]);
    const round = cache.refreshes.revalidate();
    await settle();
    expect(failing.shown()).toBe(true);
    held.resolve(refused);
    await round;
    expect(failing.shown()).toBe(false);
  });

  it("does not hold up the page for a view that already shows a failure", async () => {
    const cache = new EndpointCache();
    const good = await show(cache, "good");
    await show(cache, "bad", [unreachable, unreachable]);
    pass(displayRefreshMs);
    cache.refreshes.startWhenDue();
    await settle();
    pass(privateDisplayLifetimeMs - 1);
    expect(good.shown()).toBe(true);
  });
});

describe("an answer already under way when a refresh starts", () => {
  /** A view asked again after an invalidation, while another one is on screen. */
  const underWay = async (...later: Reply[]) => {
    const cache = new EndpointCache();
    const other = await show(cache, "other");
    const held = Promise.withResolvers<Reply>();
    const view = await show(cache, "asked again", [answered(), held.promise, ...later]);
    pass(displayRefreshMs - 1);
    cache.invalidate();
    void cache.fetch("asked again", view.request);
    return { cache, other, view, held };
  };

  describe("before the deadline", () => {
    const due = async () => {
      const started = await underWay();
      pass(1);
      started.cache.refreshes.startWhenDue();
      await settle();
      return started;
    };

    it("masks every view at once if it is a refusal", async () => {
      const { other, view, held } = await due();
      held.resolve(refused);
      await settle();
      expect(view.request).toHaveBeenCalledTimes(2);
      expect(other.shown()).toBe(false);
    });

    it("holds the next refresh back if the server is busy", async () => {
      const { cache, other, view, held } = await due();
      held.resolve(busy(5_000));
      await settle();
      const asked = other.request.mock.calls.length;
      pass(4_999);
      await cache.refreshes.startOnReturn();
      expect(view.request).toHaveBeenCalledTimes(2);
      expect(other.request).toHaveBeenCalledTimes(asked);
      pass(1);
      await cache.refreshes.startOnReturn();
      expect(other.request).toHaveBeenCalledTimes(asked + 1);
    });

    it("renews the view without a second request if it is good", async () => {
      const { other, view, held } = await due();
      held.resolve(answered());
      await settle();
      expect(view.request).toHaveBeenCalledTimes(2);
      expect(other.shown()).toBe(true);
    });
  });

  // What was asked before may not show what changed since, such as a recorded change.
  describe("for someone who asks now", () => {
    const newer = { ...activeRequester, displayName: "Newer" };

    it.each(["revalidate", "startOnReturn"] as const)(
      "does not count, however late it arrives: %s",
      async (ask) => {
        const { cache, view, held } = await underWay(answered(newer));
        const round = cache.refreshes[ask]();
        await settle();
        expect(view.request).toHaveBeenCalledTimes(3);
        held.resolve(answered());
        await round;
        expect(cache.snapshot("asked again").result).toEqual(answered(newer));
        expect(cache.snapshot("asked again").loading).toBe(false);
      },
    );

    it.each([
      ["no answer", unreachable],
      ["a busy server", busy(5_000)],
    ])("leaves nothing loading after %s", async (_name, reply) => {
      const { cache, held } = await underWay(reply);
      expect(await cache.refreshes.revalidate()).toEqual({ kind: "FAILED", reply });
      held.resolve(answered());
      await settle();
      expect(cache.snapshot("asked again")).toMatchObject({ result: reply, loading: false });
    });

    it("counts if it was itself asked for during the refresh", async () => {
      const cache = new EndpointCache();
      const first = Promise.withResolvers<Reply>();
      const leading = await show(cache, "requester", [answered(), first.promise], true);
      const view = await show(cache, "case");
      const round = cache.refreshes.revalidate();
      await settle();
      expect(leading.request).toHaveBeenCalledTimes(2);
      const held = Promise.withResolvers<Reply>();
      const opened = vi.fn(() => held.promise);
      void cache.fetch("case", opened, true);
      first.resolve(answered());
      await settle();
      held.resolve(answered());
      expect(await round).toEqual({ kind: "RENEWED" });
      expect(opened).toHaveBeenCalledTimes(1);
      expect(view.request).toHaveBeenCalledTimes(1);
    });
  });
});

describe("a view that stays due", () => {
  /** Reads before every paint, as the page does, for as long as an answer may be shown. */
  const paintFor = async (cache: EndpointCache, milliseconds: number) => {
    for (let passed = 0; passed < milliseconds; passed += 16) {
      pass(16);
      cache.refreshes.startWhenDue();
      await settle();
    }
  };
  const old = () => ({ sent: { monotonic, wall }, facts: true });
  it.each<RefreshResult>([
    { kind: "RENEWED" },
    { kind: "SUPERSEDED" },
    { kind: "FAILED", reply: unreachable },
    { kind: "WITHDRAWN" },
  ])("is asked a few times, not before every paint: $kind", async (result) => {
    const cache = new EndpointCache();
    const answer = old();
    const refresh = vi.fn(() => Promise.resolve(result));
    cache.views.register({ key: "stale", leads: false, answer: () => answer, refresh });
    pass(displayRefreshMs);
    await paintFor(cache, 3_200);
    expect(refresh.mock.calls.length).toBeGreaterThan(0);
    expect(refresh.mock.calls.length).toBeLessThan(5);
  });
});

describe("a busy server", () => {
  it("gets no automatic request before Retry-After, even after the mask", async () => {
    const cache = new EndpointCache();
    const { request, shown } = await show(cache, "case", [answered(), busy(20_000)]);
    pass(displayRefreshMs);
    cache.refreshes.startWhenDue();
    await settle();
    expect(shown()).toBe(true);
    expect(request).toHaveBeenCalledTimes(2);

    pass(privateDisplayLifetimeMs - displayRefreshMs);
    expect(shown()).toBe(false);
    cache.changeDisplay(true);
    expect((await cache.fetch("case", request)).result).toEqual(busy(20_000));
    pass(16_999);
    cache.refreshes.startWhenDue();
    await settle();
    expect(request).toHaveBeenCalledTimes(2);
    pass(1);
    cache.refreshes.startWhenDue();
    await settle();
    expect(request).toHaveBeenCalledTimes(3);
    expect(shown()).toBe(true);
  });

  it("is asked again after one second, then two, without advice", async () => {
    const cache = new EndpointCache();
    const { request } = await show(cache, "case", [answered(), unreachable, unreachable]);
    pass(displayRefreshMs - 2_000);
    await cache.refreshes.revalidate();
    const attempts = async (after: number) => {
      pass(after);
      cache.refreshes.startWhenDue();
      await settle();
      return request.mock.calls.length;
    };
    expect(await attempts(1_999)).toBe(2);
    expect(await attempts(1)).toBe(3);
    expect(await attempts(1_999)).toBe(3);
    expect(await attempts(1)).toBe(4);
  });
});

it("ends the lease for facts that nothing renews, and wastes no refresh on them", async () => {
  const cache = new EndpointCache();
  const sent = { monotonic, wall };
  const { request, shown } = await show(cache, "case");
  cache.views.register({
    key: Symbol("review"),
    leads: false,
    answer: () => ({ sent, facts: true }),
    refresh: null,
  });
  pass(displayRefreshMs);
  cache.refreshes.startWhenDue();
  expect(request).toHaveBeenCalledTimes(1);
  pass(privateDisplayLifetimeMs - displayRefreshMs);
  expect(shown()).toBe(false);
});

it("ends the lease at the deadline of an older fact that nothing renews", async () => {
  const cache = new EndpointCache();
  const sent = { monotonic, wall };
  pass(5_000);
  const { shown } = await show(cache, "case");
  cache.views.register({
    key: Symbol("review"),
    leads: false,
    answer: () => ({ sent, facts: true }),
    refresh: null,
  });
  pass(privateDisplayLifetimeMs - 5_001);
  expect(shown()).toBe(true);
  pass(1);
  expect(shown()).toBe(false);
});

it("frees the lease from a view that left the page", async () => {
  const cache = new EndpointCache();
  const gone = await show(cache, "gone");
  pass(5_000);
  const stays = await show(cache, "stays");
  gone.leave();
  pass(privateDisplayLifetimeMs - 1);
  expect(stays.shown()).toBe(true);
});

it("sends new requests after a mask although a list still holds its old answer", async () => {
  const cache = new EndpointCache();
  const { request } = await show(cache, "case");
  const sent = { monotonic, wall };
  cache.views.register({
    key: Symbol("list"),
    leads: false,
    answer: () => ({ sent, facts: true }),
    refresh: () => Promise.resolve({ kind: "RENEWED" }),
  });
  pass(privateDisplayLifetimeMs);
  expect(cache.admitsDisplay(cache.display())).toBe(false);
  cache.changeDisplay(true);
  expect(cache.admitsDisplay(cache.display())).toBe(true);
  await cache.fetch("case", request);
  expect(request).toHaveBeenCalledTimes(2);
});

it("does not count a good answer as a failure because another view's lease ended", async () => {
  const cache = new EndpointCache();
  const old = { monotonic, wall };
  const held = Promise.withResolvers<Reply>();
  pass(5_000);
  const { request, shown } = await show(cache, "case", [answered(), held.promise]);
  cache.views.register({
    key: Symbol("review"),
    leads: false,
    answer: () => ({ sent: old, facts: true }),
    refresh: null,
  });
  const round = cache.refreshes.revalidate();
  pass(privateDisplayLifetimeMs - 5_000);
  held.resolve(answered());
  expect(await round).toEqual({ kind: "RENEWED" });
  expect(shown()).toBe(false);
  cache.changeDisplay(true);
  await cache.fetch("case", request);
  expect(request).toHaveBeenCalledTimes(3);
  expect(shown()).toBe(true);
});

it("reads once more for someone who returns during a refresh, however often", async () => {
  const cache = new EndpointCache();
  const held = Promise.withResolvers<Reply>();
  const { request } = await show(cache, "case", [answered(), held.promise]);
  void cache.refreshes.revalidate();
  await settle();
  void cache.refreshes.startOnReturn();
  void cache.refreshes.startOnReturn();
  await settle();
  expect(request).toHaveBeenCalledTimes(2);
  held.resolve(answered());
  await settle();
  expect(request).toHaveBeenCalledTimes(3);
});

it("respects Retry-After when someone returns to the window", async () => {
  const cache = new EndpointCache();
  const { request } = await show(cache, "case", [answered(), busy(5_000)]);
  await cache.refreshes.startOnReturn();
  expect(request).toHaveBeenCalledTimes(2);
  pass(4_999);
  await cache.refreshes.startOnReturn();
  expect(request).toHaveBeenCalledTimes(2);
  pass(1);
  await cache.refreshes.startOnReturn();
  expect(request).toHaveBeenCalledTimes(3);
});

it("sends what someone opens after another view failed, but nothing by itself", async () => {
  const cache = new EndpointCache();
  const failing = await show(cache, "failing", [answered(), unreachable]);
  await cache.refreshes.revalidate();
  cache.refreshes.startWhenDue();
  await cache.refreshes.startOnReturn();
  expect(failing.request).toHaveBeenCalledTimes(2);
  const opened = await show(cache, "opened");
  expect(opened.request).toHaveBeenCalledTimes(1);
  expect(opened.shown()).toBe(true);
});

it("neither stops nor waits after a refresh that a retry replaced", async () => {
  const cache = new EndpointCache();
  const replaced = Promise.withResolvers<Reply>();
  const retried = await show(cache, "retried", [answered(), replaced.promise], true);
  const other = await show(cache, "other");
  const round = cache.refreshes.revalidate();
  await settle();
  cache.retry("retried");
  replaced.resolve(answered());
  expect(await round).toEqual({ kind: "RENEWED" });
  expect(retried.shown()).toBe(true);
  expect(other.request).toHaveBeenCalledTimes(2);
  await cache.refreshes.startOnReturn();
  expect(other.request).toHaveBeenCalledTimes(3);
});

describe("two views that renew the same answer", () => {
  it("share one request, which renews both", async () => {
    const cache = new EndpointCache();
    const held = Promise.withResolvers<Reply>();
    const { request } = await show(cache, "list", [answered(), held.promise]);
    const reads = [cache.fetch("list", request, true), cache.fetch("list", request, true)];
    expect(request).toHaveBeenCalledTimes(2);
    held.resolve(answered());
    for (const { result } of await Promise.all(reads)) {
      expect(refreshResult(result)).toEqual({ kind: "RENEWED" });
    }
  });

  it("share its age as well, however late the second one asks", async () => {
    const cache = new EndpointCache();
    const held = Promise.withResolvers<Reply>();
    const { request } = await show(cache, "list", [answered(), held.promise]);
    const first = cache.fetch("list", request, true);
    const asked = { monotonic, wall };
    pass(6_000);
    const second = cache.fetch("list", request, true);
    held.resolve(answered());
    expect((await first).sent).toEqual(asked);
    expect((await second).sent).toEqual(asked);
  });

  it.each([
    ["no answer", unreachable],
    ["a good answer", answered()],
  ])("leave nothing loading if one joined the other's refresh and got %s", async (_name, reply) => {
    const cache = new EndpointCache();
    const held = Promise.withResolvers<Reply>();
    const { request } = await show(cache, "list", [answered(), held.promise]);
    const refresh = cache.refresh("list", request);
    const joined = cache.fetch("list", request, true);
    expect(request).toHaveBeenCalledTimes(2);
    expect(cache.snapshot("list").loading).toBe(true);
    held.resolve(reply);
    expect((await joined).result).toEqual(reply);
    await refresh;
    expect(cache.snapshot("list")).toMatchObject({ result: reply, loading: false });
  });

  it("ask again if the request under way is older than what they are asked for", async () => {
    const cache = new EndpointCache();
    const early = Promise.withResolvers<Reply>();
    const renamed = { ...activeRequester, displayName: "Newer" };
    const newer = answered(renamed);
    const request = vi.fn(() => Promise.resolve<Reply>(newer));
    cache.subscribe("list", () => undefined);
    const opened = cache.fetch("list", () => early.promise);
    const refresh = vi.fn(async (): Promise<RefreshResult> => {
      const { result } = await cache.fetch("list", request, true);
      return refreshResult(result);
    });
    const sent = { monotonic, wall };
    cache.views.register({
      key: Symbol("page"),
      leads: false,
      answer: () => ({ sent, facts: true }),
      refresh,
    });
    expect(await cache.refreshes.revalidate()).toEqual({ kind: "RENEWED" });
    expect(request).toHaveBeenCalledTimes(1);
    early.resolve(answered());
    // Whoever waited for the replaced request gets the answer that took its place.
    expect((await opened).result).toEqual(newer);
  });
});

it("sends what a person tries again, after a failure and during another request", async () => {
  const cache = new EndpointCache();
  const held = Promise.withResolvers<Reply>();
  const { request } = await show(cache, "case", [unreachable, held.promise]);
  cache.retry("case");
  expect(request).toHaveBeenCalledTimes(2);
  cache.retry("case");
  expect(request).toHaveBeenCalledTimes(3);
  await settle();
  held.resolve(unreachable);
  await settle();
  expect(cache.snapshot("case")).toMatchObject({ result: answered(), loading: false });
});

describe("an answer that arrives while someone presses on the page", () => {
  const erased = (): Reply => {
    const reply = humanReadReply("context", activeRequester);
    const { outcome } = reply;
    if (outcome.kind !== "SUCCEEDED") {
      throw new Error("Expected a document.");
    }
    const document = { ...outcome.document, disclosure: "ERASED" as const };
    return { kind: "outcome", status: 200, value: { ...reply, outcome: { ...outcome, document } } };
  };
  /** A view that is being renewed, and what it shows. */
  const pressed = async (reply: Reply) => {
    const cache = new EndpointCache();
    await show(cache, "context");
    const view = await show(cache, "list", [answered(), reply]);
    const before = cache.snapshot("list").result;
    cache.press.begin(1);
    pass(5_000);
    const round = cache.refreshes.revalidate();
    await settle();
    expect(view.request).toHaveBeenCalledTimes(2);
    return { cache, view, round, replaced: () => cache.snapshot("list").result !== before };
  };

  it("replaces nothing until the click that follows the release", async () => {
    const { cache, view, round, replaced } = await pressed(answered());
    expect(replaced()).toBe(false);
    expect(view.shown()).toBe(true);
    cache.press.end(1);
    await settle();
    expect(replaced()).toBe(false);
    expect(await round).toEqual({ kind: "RENEWED" });
    expect(replaced()).toBe(true);
  });

  it("waits for the last of several fingers, and for a second click", async () => {
    const { cache, round, replaced } = await pressed(answered());
    cache.press.begin(2);
    cache.press.end(1);
    await new Promise((resolve) => {
      setTimeout(resolve, 80);
    });
    expect(replaced()).toBe(false);
    cache.press.end(2);
    cache.press.begin(2);
    await new Promise((resolve) => {
      setTimeout(resolve, 80);
    });
    expect(replaced()).toBe(false);
    cache.press.end(2);
    await round;
    expect(replaced()).toBe(true);
  });

  it("waits no longer than a click takes", async () => {
    const { round, replaced } = await pressed(answered());
    await new Promise((resolve) => {
      setTimeout(resolve, longestClickMs - 200);
    });
    expect(replaced()).toBe(false);
    await round;
    expect(replaced()).toBe(true);
  });

  it("extends neither the time of what is on screen nor its own", async () => {
    const { cache, view } = await pressed(answered());
    pass(privateDisplayLifetimeMs - 5_000 - 1);
    expect(view.shown()).toBe(true);
    pass(1);
    expect(view.shown()).toBe(false);
    pass(5_000);
    cache.press.end(1);
    await new Promise((resolve) => {
      setTimeout(resolve, 80);
    });
    expect(view.shown()).toBe(false);
  });

  it.each([
    ["a refusal", refused],
    ["an erasure", erased()],
    [
      "changed authority",
      answered({
        ...activeRequester,
        subject: { ...activeRequester.subject, authorityVersion: 999 },
      }),
    ],
  ])("does not wait if it is %s", async (_name, reply) => {
    const { replaced } = await pressed(reply);
    expect(replaced()).toBe(true);
  });

  it("no longer waits once a mask took what was pressed", async () => {
    const { cache } = await pressed(answered());
    expect(cache.press.over(0)).not.toBeNull();
    cache.changeDisplay(false);
    expect(cache.press.over(0)).toBeNull();
  });

  it("does not wait if the click asked for it", async () => {
    const cache = new EndpointCache();
    cache.press.begin(1);
    cache.press.end(1);
    const { shown } = await show(cache, "next page");
    expect(shown()).toBe(true);
    expect(cache.press.over(0)).not.toBeNull();
  });
});

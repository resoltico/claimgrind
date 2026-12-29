import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { hearPersonInput } from "../../../src/session/personInput";

const refused = () =>
  new Response(JSON.stringify({ hostFailure: { code: "RATE_LIMITED", phase: "NOT_STARTED" } }), {
    status: 429,
    headers: { "Content-Type": "application/json", "Retry-After": "2" },
  });
/** The age that every request so far stated, in the order sent. */
const stated = () =>
  vi
    .mocked(fetch)
    .mock.calls.map(([, init]) => new Headers(init?.headers).get("ClaimGrind-Activity"));

// Each test starts with a page in which nobody has done anything.
const page = async () => {
  vi.resetModules();
  const { recordPersonActivity } = await import("../../../src/session/personActivity");
  const { requestEndpoint } = await import("../../../src/api/service");
  const ask = async () => {
    const answer = requestEndpoint("session", "csrf", {});
    await vi.runAllTimersAsync();
    await answer;
  };
  return { recordPersonActivity, ask };
};

beforeEach(() => {
  vi.useFakeTimers();
  // Without the spread, the second try goes exactly when the server advised.
  vi.spyOn(Math, "random").mockReturnValue(0);
  vi.stubGlobal(
    "fetch",
    vi.fn(() => Promise.resolve(new Response("{}"))),
  );
});
afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

it("says nothing while nobody has done anything", async () => {
  const { ask } = await page();
  await ask();
  expect(stated()).toEqual([null]);
});

it("states the time since the last input anew when a refused request goes again", async () => {
  const { recordPersonActivity, ask } = await page();
  vi.mocked(fetch).mockImplementationOnce(() => Promise.resolve(refused()));
  recordPersonActivity();
  vi.advanceTimersByTime(4_200);
  await ask();
  expect(stated()).toEqual(["4200", "6200"]);
});

it("goes by the clock that ran on during a sleep and says nothing it cannot know", async () => {
  const { recordPersonActivity, ask } = await page();
  recordPersonActivity();
  // Only the wall clock went on.
  vi.setSystemTime(Date.now() + 60_000);
  await ask();
  // It was set back.
  vi.setSystemTime(Date.now() - 3_600_000);
  await ask();
  recordPersonActivity();
  vi.advanceTimersByTime(24 * 3_600_000 + 1);
  await ask();
  expect(stated()).toEqual(["60000", null, null]);
});

it("does not take an event that a script made for a person's", () => {
  const heard = vi.fn();
  hearPersonInput(window, heard);
  window.dispatchEvent(new KeyboardEvent("keydown", { key: "a" }));
  window.dispatchEvent(new MouseEvent("click"));
  expect(heard).not.toHaveBeenCalled();
});

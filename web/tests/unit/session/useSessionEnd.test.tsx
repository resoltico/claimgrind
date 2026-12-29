import { act, renderHook } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { readClocks } from "../../../src/hooks/displayLease";
import { recordPersonActivity } from "../../../src/session/personActivity";
import { forgetSessionEnd, observeSessionEnd } from "../../../src/session/sessionEnd";
import { useSessionEnd, type SessionCheck } from "../../../src/session/useSessionEnd";

const state = (limit: string, remaining: number, notice = 120_000) => {
  observeSessionEnd(
    readClocks(),
    new Headers({ "ClaimGrind-Session-End": `${limit};remaining=${remaining};notice=${notice}` }),
  );
};
const confirm = vi.fn<() => Promise<SessionCheck>>();
const lapse = vi.fn();
const advance = (milliseconds: number) =>
  act(async () => {
    await vi.advanceTimersByTimeAsync(milliseconds);
  });
const follow = () => renderHook(() => useSessionEnd(true, confirm, lapse)).result;

beforeEach(() => {
  vi.useFakeTimers();
  forgetSessionEnd();
  confirm.mockReset().mockResolvedValue("OPEN");
  lapse.mockReset();
});
afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
});

it("tells the person before an idle end, once more near it, and asks when they do something", async () => {
  state("IDLE", 180_000);
  const phase = follow();
  const endsAt = Date.now() + 180_000;
  await advance(59_000);
  expect(phase.current).toEqual({ kind: "OPEN" });
  await advance(1_500);
  expect(phase.current).toMatchObject({
    kind: "NOTICE",
    notice: { limit: "IDLE", lastCall: false },
  });
  const [first] = [phase.current];
  await advance(60_000);
  expect(phase.current).toBe(first);
  await advance(30_000);
  expect(phase.current).toMatchObject({ kind: "NOTICE", notice: { lastCall: true } });
  expect(
    phase.current.kind === "NOTICE" && Math.abs(phase.current.notice.endsAt - endsAt),
  ).toBeLessThan(100);
  expect(confirm).not.toHaveBeenCalled();
  confirm.mockImplementationOnce(() => {
    state("IDLE", 1_800_000);
    return Promise.resolve("OPEN");
  });
  act(recordPersonActivity);
  expect(confirm).toHaveBeenCalledOnce();
  await advance(0);
  expect(phase.current).toEqual({ kind: "OPEN" });
  expect(lapse).not.toHaveBeenCalled();
});

it("tells of the end of the sign-in without asking for more time", async () => {
  state("SIGN_IN", 100_000);
  const phase = follow();
  expect(phase.current).toMatchObject({ kind: "NOTICE", notice: { limit: "SIGN_IN" } });
  act(recordPersonActivity);
  await advance(0);
  expect(confirm).not.toHaveBeenCalled();
});

it("asks once the end has passed, and goes on only if the server says that the session lives", async () => {
  state("IDLE", 1_000);
  const phase = follow();
  confirm.mockImplementationOnce(() => Promise.resolve("OPEN"));
  confirm.mockImplementationOnce(() => {
    state("IDLE", 1_800_000);
    return Promise.resolve("OPEN");
  });
  await advance(1_100);
  expect(phase.current).toEqual({ kind: "OVER" });
  await advance(300);
  expect(confirm).toHaveBeenCalledTimes(2);
  expect(phase.current).toEqual({ kind: "OPEN" });
  expect(lapse).not.toHaveBeenCalled();
});

it.each(["no connection", "no answer"])("ends in the page past the end with %s", async (reason) => {
  if (reason === "no connection") {
    vi.spyOn(navigator, "onLine", "get").mockReturnValue(false);
  } else {
    confirm.mockResolvedValue("UNKNOWN");
  }
  state("IDLE", 1_000);
  follow();
  await advance(900);
  expect(lapse).not.toHaveBeenCalled();
  await advance(300);
  expect(lapse).toHaveBeenCalledOnce();
  expect(confirm).toHaveBeenCalledTimes(reason === "no connection" ? 0 : 1);
});

it("notices after a sleep that the end has passed", async () => {
  state("IDLE", 600_000);
  follow();
  vi.setSystemTime(Date.now() + 3_600_000);
  confirm.mockResolvedValue("UNKNOWN");
  window.dispatchEvent(new Event("focus"));
  await advance(0);
  expect(lapse).toHaveBeenCalledOnce();
});

it("keeps the newest statement and ignores what is not one", async () => {
  state("IDLE", 1_800_000);
  const old = { ...readClocks(), monotonic: performance.now() - 5_000 };
  observeSessionEnd(old, new Headers({ "ClaimGrind-Session-End": "IDLE;remaining=1;notice=1" }));
  for (const text of ["", "IDLE", "OTHER;remaining=1;notice=1", "IDLE;remaining=-1;notice=1"]) {
    observeSessionEnd(readClocks(), new Headers({ "ClaimGrind-Session-End": text }));
  }
  const phase = follow();
  await advance(1_000);
  expect(phase.current).toEqual({ kind: "OPEN" });
});

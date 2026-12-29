import type { SessionLimit } from "@contracts/client";
import { useEffect, useEffectEvent, useState } from "react";
import { readClocks } from "../hooks/displayLease";
import { observePersonActivity } from "./personActivity";
import { knownSessionEnd, subscribeSessionEnd, timeLeft, type SessionEnd } from "./sessionEnd";

/** The notice is said a second time when this much is left, or half of a shorter notice. */
const lastCallMs = 30_000;
/** A computer that slept wakes with its timers late, so none runs longer than this. */
const longestTimerMs = 10_000;
/** The end moves by the time that a request takes. The notice does not change for that. */
const steadyMs = 5_000;

export type SessionNotice = Readonly<{ limit: SessionLimit; endsAt: number; lastCall: boolean }>;
/** OVER: by the last answer the session has ended, and no newer one says otherwise. */
export type SessionPhase =
  | Readonly<{ kind: "OPEN" }>
  | Readonly<{ kind: "NOTICE"; notice: SessionNotice }>
  | Readonly<{ kind: "OVER" }>;

const open: SessionPhase = { kind: "OPEN" };
const lastCallOf = ({ noticeMs }: SessionEnd) => Math.min(lastCallMs, noticeMs / 2);

const nextPhase = (
  previous: SessionPhase,
  end: SessionEnd | null,
  left: number,
  wall: number,
): SessionPhase => {
  if (end === null || left > end.noticeMs) {
    return open;
  }
  if (left <= 0) {
    return previous.kind === "OVER" ? previous : { kind: "OVER" };
  }
  const shown = previous.kind === "NOTICE" ? previous.notice : null;
  const lastCall = left <= lastCallOf(end);
  const endsAt = wall + left;
  if (shown?.limit !== end.limit || Math.abs(shown.endsAt - endsAt) >= steadyMs) {
    return { kind: "NOTICE", notice: { limit: end.limit, endsAt, lastCall } };
  }
  return shown.lastCall === lastCall
    ? previous
    : { kind: "NOTICE", notice: { ...shown, lastCall } };
};

const untilNextPhase = (end: SessionEnd, left: number): number =>
  [end.noticeMs, lastCallOf(end), 0].map((edge) => left - edge).find((wait) => wait > 0) ??
  longestTimerMs;

/** What the server answered when asked once more. ENDED has already ended the session here. */
export type SessionCheck = "OPEN" | "ENDED" | "UNKNOWN";
/** Between questions while the server and the page differ by less than one request. */
const recheckMs = 250;

/**
 * Follows the end of the session that the server stated. `confirm` asks the server once more, and
 * `lapse` ends the session in the page when nothing can be asked.
 */
export const useSessionEnd = (
  authenticated: boolean,
  confirm: () => Promise<SessionCheck>,
  lapse: () => void,
): SessionPhase => {
  const [phase, setPhase] = useState<SessionPhase>(open);
  const ask = useEffectEvent(confirm);
  const giveUp = useEffectEvent(lapse);
  useEffect(() => {
    if (!authenticated) {
      return;
    }
    let timer: number | undefined;
    const evaluate = () => {
      window.clearTimeout(timer);
      const end = knownSessionEnd();
      const now = readClocks();
      const left = end === null ? Number.POSITIVE_INFINITY : timeLeft(end, now);
      setPhase((previous) => nextPhase(previous, end, left, now.wall));
      if (end !== null) {
        timer = window.setTimeout(
          evaluate,
          Math.min(untilNextPhase(end, left) + 1, longestTimerMs),
        );
      }
    };
    const events = new AbortController();
    for (const name of ["focus", "pageshow", "online", "offline"]) {
      window.addEventListener(name, evaluate, { signal: events.signal });
    }
    document.addEventListener("visibilitychange", evaluate, { signal: events.signal });
    const unsubscribe = subscribeSessionEnd(evaluate);
    evaluate();
    return () => {
      window.clearTimeout(timer);
      events.abort();
      unsubscribe();
      setPhase(open);
    };
  }, [authenticated]);

  const over = phase.kind === "OVER";
  useEffect(() => {
    if (!over) {
      return;
    }
    let settled = false;
    let timer: number | undefined;
    const settle = async () => {
      const check = navigator.onLine ? await ask() : "UNKNOWN";
      if (settled || check === "ENDED") {
        return;
      }
      if (check === "UNKNOWN") {
        giveUp();
      } else {
        timer = window.setTimeout(() => void settle(), recheckMs);
      }
    };
    void settle();
    return () => {
      settled = true;
      window.clearTimeout(timer);
    };
  }, [over]);

  // Any input answers the notice, so it goes at once instead of with the next refresh.
  const answerable = phase.kind === "NOTICE" && phase.notice.limit === "IDLE";
  useEffect(
    () =>
      answerable
        ? observePersonActivity(() => {
            void ask();
          })
        : undefined,
    [answerable],
  );
  return phase;
};

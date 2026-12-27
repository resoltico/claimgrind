import { sessionEndHeader, type SessionLimit } from "@contracts/client";
import { elapsedSince, type ClockReading } from "../hooks/displayLease";

/** What the server last said about the end of this session. The page never works it out itself. */
export type SessionEnd = Readonly<{
  limit: SessionLimit;
  /** The time left runs from when the request was sent, so the page is never later than the server. */
  sent: ClockReading;
  remainingMs: number;
  noticeMs: number;
}>;

let current: SessionEnd | null = null;
const listeners = new Set<() => void>();
const publish = (value: SessionEnd | null): void => {
  current = value;
  for (const listener of listeners) {
    listener();
  }
};

const stated = /^(IDLE|SIGN_IN);remaining=(\d{1,10});notice=(\d{1,10})$/u;

export const observeSessionEnd = (sent: ClockReading, headers: Headers): void => {
  const match = stated.exec(headers.get(sessionEndHeader) ?? "");
  if (match === null || (current !== null && current.sent.monotonic > sent.monotonic)) {
    return;
  }
  publish({
    limit: match[1] === "IDLE" ? "IDLE" : "SIGN_IN",
    sent,
    remainingMs: Number(match[2]),
    noticeMs: Number(match[3]),
  });
};

export const forgetSessionEnd = (): void => {
  publish(null);
};

export const knownSessionEnd = (): SessionEnd | null => current;

export const subscribeSessionEnd = (listener: () => void): (() => void) => {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
};

/** Not above zero once the end has passed, or when a clock that was set back leaves it unknown. */
export const timeLeft = (end: SessionEnd, now: ClockReading): number =>
  end.remainingMs - elapsedSince(end.sent, now);

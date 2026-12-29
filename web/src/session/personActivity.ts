import { maximumActivityAgeMs, sessionActivityHeader } from "@contracts/client";
import { elapsedSince, readClocks, type ClockReading } from "../hooks/displayLease";

let last: ClockReading | null = null;
const listeners = new Set<() => void>();

/** The one place that says a person did something. Nothing that the page does by itself calls it. */
export const recordPersonActivity = (): void => {
  last = readClocks();
  for (const listener of listeners) {
    listener();
  }
};

export const observePersonActivity = (listener: () => void): (() => void) => {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
};

/** How long ago the person last did something, for a request that is sent at this moment. */
export const activityHeaders = (): Readonly<Record<string, string>> => {
  if (last === null) {
    return {};
  }
  const age = Math.ceil(Math.max(0, elapsedSince(last, readClocks())));
  return age <= maximumActivityAgeMs ? { [sessionActivityHeader]: String(age) } : {};
};

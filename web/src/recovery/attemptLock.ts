import { attachmentTransport, unwitnessedRetryAfterSeconds } from "@contracts/client";
import { responseDeadlineMs } from "../api/responseDeadline";
import { recoveryTask, type RecoveryRecord } from "../protocol/recoveryJournal";

/**
 * The page that sends a change holds this lock for as long as it answers for the result, so no other
 * tab checks the change meanwhile. A tab that closes or crashes loses its locks by itself.
 */
const lockName = (attemptId: string): string => `claimgrind-recovery-attempt:${attemptId}`;

/** Resolves once the lock is held, or cannot be. Without it, other tabs may check the change too. */
export const holdAttempt = (
  attemptId: string,
): Readonly<{ held: Promise<void>; release: () => void }> => {
  let release: () => void = () => undefined;
  const released = new Promise<void>((resolve) => {
    release = resolve;
  });
  const { locks } = navigator;
  if (locks === undefined) {
    return { held: Promise.resolve(), release };
  }
  const held = new Promise<void>((resolve) => {
    // Sending again takes the change back from a tab that is checking it.
    void locks
      .request(lockName(attemptId), { steal: true }, () => {
        resolve();
        return released;
      })
      .catch(() => undefined)
      .then(resolve);
  });
  return { held, release };
};

/** A browser may run the timers of a hidden page only once a minute. */
const lateTimersMs = 60_000;
/**
 * A send ends by itself within this time: two requests, each with its deadline, and the pause between
 * them. A page that holds its lock longer does not run: the browser suspended it, and may keep its
 * locks until it wakes.
 */
const longestSendMs = (record: RecoveryRecord): number => {
  const task = recoveryTask(record);
  const deadline =
    task === undefined || task.execution === "ATTACHMENT_UPLOAD"
      ? attachmentTransport.deadlineMilliseconds
      : responseDeadlineMs;
  return 2 * deadline + unwitnessedRetryAfterSeconds * 1_000 + lateTimersMs;
};
/** The locks that pages held at the last look, and since when this tab has seen them do so. */
let holders = new Map<string, Readonly<{ clientId: string; since: number }>>();
/** Keeps nobody from the change, since the page that holds its lock no longer runs. */
const isSuspended = (record: RecoveryRecord): boolean => {
  const holder = holders.get(lockName(record.attemptId));
  return holder !== undefined && performance.now() - holder.since > longestSendMs(record);
};

/** Which attempts a page is sending. This only decides what is listed; a check claims its attempt. */
export const attemptsBeingSent = async (): Promise<(record: RecoveryRecord) => boolean> => {
  try {
    const { held = [] } = (await navigator.locks?.query()) ?? {};
    const now = performance.now();
    const seen = new Map(
      held.flatMap(({ name = "", mode, clientId = "" }) => {
        if (mode !== "exclusive" || !name.startsWith(lockName(""))) {
          return [];
        }
        const before = holders.get(name);
        return [[name, before?.clientId === clientId ? before : { clientId, since: now }] as const];
      }),
    );
    holders = seen;
    return (record) => seen.has(lockName(record.attemptId)) && !isSuspended(record);
  } catch {
    return () => false;
  }
};

/**
 * Runs the check while no page may send the change, or not at all. It ends when a page sends it again.
 * Past a suspended page it runs without the lock, as in a browser that has none.
 * Checks share the lock, so that a listing can tell them from a page that sends.
 */
export const claimAttempt = async (
  record: RecoveryRecord,
  signal: AbortSignal,
  check: (signal: AbortSignal) => Promise<void>,
): Promise<void> => {
  const { locks } = navigator;
  if (locks === undefined) {
    await check(signal);
    return;
  }
  const lost = new AbortController();
  try {
    await locks.request(
      lockName(record.attemptId),
      { mode: "shared", ifAvailable: true },
      async (lock) => {
        if (lock !== null || isSuspended(record)) {
          await check(AbortSignal.any([signal, lost.signal]));
        }
      },
    );
  } catch {
    lost.abort();
  }
};

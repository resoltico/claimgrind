import { holdAttempt } from "./attemptLock";

/** A change that a page of this tab is sending. The page reports what became of it. */
export type OwnSend = {
  /** Resolves once other tabs leave the change alone. Only then may the journal show it. */
  readonly claimed: Promise<void>;
  /** Whether the page still answers for the change. */
  readonly held: () => boolean;
  /** The page knows the result, so recovery never lists the change. */
  readonly settle: () => void;
  /** Recovery takes over: the outcome stayed uncertain, or the page left. After an end, nothing. */
  readonly handOver: () => void;
};

/**
 * Recovery is for changes that nobody waits for. This keeps the ones that this tab is sending out
 * of it. Only memory holds them, so after a reload or a crash recovery finds them in the journal.
 */
export const createOwnSends = () => {
  const withheld = new Set<string>();
  const listeners = new Set<() => void>();
  const changed = () => {
    for (const listener of listeners) {
      listener();
    }
  };
  return {
    begin: (attemptId: string): OwnSend => {
      let held = true;
      const lock = holdAttempt(attemptId);
      withheld.add(attemptId);
      changed();
      return {
        claimed: lock.held,
        held: () => held,
        // The attempt stays withheld: a listing read before it left the journal may still name it.
        settle: () => {
          held = false;
          lock.release();
        },
        handOver: () => {
          if (held) {
            held = false;
            lock.release();
            withheld.delete(attemptId);
            changed();
          }
        },
      };
    },
    withholds: (attemptId: string): boolean => withheld.has(attemptId),
    subscribe: (listener: () => void) => {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
  };
};

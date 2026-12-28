import type { ChangeFate } from "../protocol/delivery";

const channel = <Facts extends string[]>() => {
  const listeners = new Set<(...facts: Facts) => void>();
  return {
    observe: (listener: (...facts: Facts) => void) => {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    report: (...facts: Facts): void => {
      for (const listener of listeners) {
        listener(...facts);
      }
    },
  };
};

/** The server said that the session of this credential has ended. */
export const { observe: observeSessionLoss, report: reportSessionLoss } =
  channel<[credential: string]>();

/**
 * The server refused the credential but not the browser's session. Another tab may have replaced
 * the session, and only the server can tell.
 */
export const { observe: observeSessionDoubt, report: reportSessionDoubt } =
  channel<[credential: string]>();

/** What became of a change, for the text that it carries. */
export const { observe: observeChange, report: reportChange } =
  channel<[operationId: string, fate: ChangeFate]>();

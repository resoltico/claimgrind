/** The change that the refusal kept from being recorded, if the request was one. */
type Listener = (credential: string, refusedOperation?: string) => void;

const channel = () => {
  const listeners = new Set<Listener>();
  return {
    observe: (listener: Listener) => {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    report: (credential: string, refusedOperation?: string): void => {
      for (const listener of listeners) {
        listener(credential, refusedOperation);
      }
    },
  };
};

/** The server said that the session of this credential has ended. */
export const { observe: observeSessionLoss, report: reportSessionLoss } = channel();

/**
 * The server refused the credential but not the browser's session. Another tab may have replaced
 * the session, and only the server can tell.
 */
export const { observe: observeSessionDoubt, report: reportSessionDoubt } = channel();

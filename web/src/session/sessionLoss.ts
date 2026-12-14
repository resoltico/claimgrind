const listeners = new Set<(credential: string, refusedOperation?: string) => void>();

export const observeSessionLoss = (
  listener: (credential: string, refusedOperation?: string) => void,
) => {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
};

export const reportSessionLoss = (credential: string, refusedOperation?: string): void => {
  for (const listener of listeners) {
    listener(credential, refusedOperation);
  }
};

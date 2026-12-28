import { setTimeout } from "node:timers/promises";

type Held = { name: string; mode: LockMode; reject: (reason: unknown) => void };

/** The part of the browser's lock manager that recovery uses; jsdom has none. */
export const fakeLocks = (): LockManager => {
  let held: Held[] = [];
  const waiting: (() => boolean)[] = [];
  const wake = () => {
    for (const attempt of [...waiting]) {
      if (attempt()) {
        waiting.splice(waiting.indexOf(attempt), 1);
      }
    }
  };
  const available = (name: string, mode: LockMode) =>
    held.every((lock) => lock.name !== name || (mode === "shared" && lock.mode === "shared"));
  const request = (
    name: string,
    first: LockOptions | LockGrantedCallback<unknown>,
    second?: LockGrantedCallback<unknown>,
  ): Promise<unknown> => {
    const options = typeof first === "function" ? {} : first;
    const granted = typeof first === "function" ? first : second!;
    const mode = options.mode ?? "exclusive";
    // A browser asks another process, so no request is granted at once.
    return setTimeout(20).then(
      () =>
        new Promise((resolve, reject) => {
          const grant = () => {
            const lock: Held = { name, mode, reject };
            held.push(lock);
            void Promise.resolve(granted({ name, mode }))
              .then(resolve, reject)
              .finally(() => {
                held = held.filter((other) => other !== lock);
                wake();
              });
          };
          if (options.steal === true) {
            for (const lock of held.filter((other) => other.name === name)) {
              lock.reject(new DOMException("Stolen", "AbortError"));
            }
            held = held.filter((other) => other.name !== name);
          }
          if (available(name, mode)) {
            grant();
          } else if (options.ifAvailable === true) {
            void Promise.resolve(granted(null)).then(resolve, reject);
          } else {
            waiting.push(() => {
              const ready = available(name, mode);
              if (ready) {
                grant();
              }
              return ready;
            });
          }
        }),
    );
  };
  return {
    request,
    query: () =>
      Promise.resolve({
        held: held.map(({ name, mode }) => ({ name, mode, clientId: "tab" })),
        pending: [],
      }),
  };
};

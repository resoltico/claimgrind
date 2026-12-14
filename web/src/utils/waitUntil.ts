export const waitUntil = (next: number, signal: AbortSignal): Promise<void> =>
  new Promise((resolve) => {
    if (signal.aborted || next <= Date.now()) {
      resolve();
      return;
    }
    const timer = setTimeout(() => {
      signal.removeEventListener("abort", abort);
      resolve();
    }, next - Date.now());
    function abort() {
      clearTimeout(timer);
      resolve();
    }
    signal.addEventListener("abort", abort, { once: true });
  });

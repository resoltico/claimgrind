import type { ApiResult } from "../protocol/types";
import { localNotice } from "../protocol/notices";

export const responseDeadlineMs = 20_000;

/** Transport cancellation bounds consumption; a dispatched mutation remains uncertain. */
export const withinResponseDeadline = async <T>(
  work: (signal: AbortSignal, admit: (value: ApiResult<T>) => void) => Promise<ApiResult<T>>,
  callerSignal?: AbortSignal,
  milliseconds = responseDeadlineMs,
): Promise<ApiResult<T>> => {
  const controller = new AbortController();
  let notifyCancellation: (value: ApiResult<T>) => void = () => undefined;
  const cancelled = new Promise<ApiResult<T>>((resolve) => {
    notifyCancellation = resolve;
  });
  let admitted: ApiResult<T> | undefined;
  const cancel = () => {
    if (admitted !== undefined) {
      return;
    }
    notifyCancellation({ kind: "deliveryFailure", notice: localNotice("cancelled") });
    controller.abort();
  };
  callerSignal?.addEventListener("abort", cancel, { once: true });
  if (callerSignal?.aborted === true) {
    cancel();
  }
  if (controller.signal.aborted) {
    callerSignal?.removeEventListener("abort", cancel);
    return { kind: "deliveryFailure", notice: localNotice("cancelled"), dispatched: false };
  }
  let timer: ReturnType<typeof setTimeout> | undefined;
  const expired = new Promise<ApiResult<T>>((resolve) => {
    timer = setTimeout(() => {
      if (admitted === undefined) {
        resolve({ kind: "deliveryFailure", notice: localNotice("responseTimeout") });
        controller.abort();
      }
    }, milliseconds);
  });
  let completed = false;
  try {
    const response = work(controller.signal, (value) => {
      if (!controller.signal.aborted) {
        admitted = value;
      }
    }).then((result) => {
      completed = true;
      return admitted ?? result;
    });
    return await Promise.race([response, expired, cancelled]);
  } finally {
    clearTimeout(timer);
    callerSignal?.removeEventListener("abort", cancel);
    if (!completed) {
      controller.abort();
    }
  }
};

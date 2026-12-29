/** Tells the page that waits for an approval that the window for it came back. */
const channelName = "claimgrind-approval";

/** The approval itself is a cookie that no script can read; this names only the operation. */
export const announceApprovalEnd = (operationId: string): void => {
  const channel = new BroadcastChannel(channelName);
  channel.postMessage(operationId);
  channel.close();
};

/** Whether the window for this operation came back before the signal ended the wait. */
export const approvalWindowEnded = (operationId: string, signal: AbortSignal): Promise<boolean> =>
  new Promise((resolve) => {
    if (signal.aborted) {
      resolve(false);
      return;
    }
    const channel = new BroadcastChannel(channelName);
    function settle(ended: boolean) {
      channel.close();
      signal.removeEventListener("abort", stop);
      resolve(ended);
    }
    function stop() {
      settle(false);
    }
    signal.addEventListener("abort", stop, { once: true });
    channel.addEventListener("message", ({ data }) => {
      if (data === operationId) {
        settle(true);
      }
    });
  });

import { replyKinds } from "@contracts/client";
import type { ApprovalRequest } from "@contracts/client";
import { apiEndpoints, readerNotice, service } from "../api/service";
import { recordPersonActivity } from "../session/personActivity";
import { approvalWindowEnded } from "./approvalWindow";
import { localNotice, type OpenNotice } from "../protocol/notices";

/** The server and the provider keep a started approval for as long. */
const waitMilliseconds = 5 * 60 * 1000;

/**
 * Has the person sign in again in a second window, so that this page and its request stay. Answers
 * why the request may not be sent, or null once that window came back. Whether they approved
 * it there is for the server to say when the request arrives.
 */
export const obtainApproval = async (
  request: ApprovalRequest,
  credential: string,
  signal: AbortSignal,
  opened: (location: string) => void,
): Promise<OpenNotice | null> => {
  // Opened while the browser still counts the person's click. If it refuses, the page's link remains.
  const approving = window.open("", "", "popup,width=520,height=760");
  const reply = await service.startApproval(
    request,
    document.documentElement.lang,
    credential,
    signal,
  );
  if (reply.kind !== "outcome" || reply.value.outcome.kind !== replyKinds.SUCCEEDED) {
    approving?.close();
    return readerNotice(apiEndpoints.approvalStart, reply);
  }
  const waiting = AbortSignal.any([signal, AbortSignal.timeout(waitMilliseconds)]);
  const ended = approvalWindowEnded(
    request.kind === "CHANGE" ? request.submission.operationId : request.approvalId,
    waiting,
  );
  const { location } = reply.value.outcome.data;
  approving?.location.replace(location);
  opened(location);
  if (await ended) {
    // The person was busy in the other window, which this page could not see.
    recordPersonActivity();
    return null;
  }
  return localNotice(signal.aborted ? "cancelled" : "approvalMissed");
};

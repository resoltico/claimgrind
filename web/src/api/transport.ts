import { readClocks } from "../hooks/displayLease";
import { activityHeaders } from "../session/personActivity";
import { observeSessionEnd } from "../session/sessionEnd";
import { reportSessionDoubt, reportSessionLoss } from "../session/sessionLoss";
import { deliveryOptions } from "./deliveryOptions";
/** The only browser network handoff; callers supply immutable serialized bytes. */
export const sendHttp = async (
  endpoint: { readonly path: string; readonly method: string },
  headers: Readonly<Record<string, string>>,
  body: BodyInit | undefined,
  signal: AbortSignal,
  deferSessionLoss = false,
): Promise<Response> => {
  // Each send states the person's activity at that moment, also when it repeats an earlier one.
  const sent = readClocks();
  const response = await fetch(endpoint.path, {
    method: endpoint.method,
    headers: { ...headers, ...activityHeaders() },
    body: body ?? null,
    ...deliveryOptions(signal),
  });
  observeSessionEnd(sent, response.headers);
  const credential = headers["X-ClaimGrind-Antiforgery"];
  if (credential !== undefined && !signal.aborted && !deferSessionLoss) {
    if (response.status === 401) {
      reportSessionLoss(credential);
    } else if (response.status === 403) {
      reportSessionDoubt(credential);
    }
  }
  return response;
};

/** Public text never establishes or refreshes a session. */
export const getCatalogHttp = (path: string, signal: AbortSignal): Promise<Response> =>
  fetch(path, {
    method: "GET",
    credentials: "omit",
    redirect: "error",
    headers: { Accept: "application/json" },
    signal,
  });

export const getAttachmentPreviewResourceHttp = (
  path: string,
  signal: AbortSignal,
): Promise<Response> =>
  fetch(path, {
    credentials: "omit",
    redirect: "error",
    signal,
  });

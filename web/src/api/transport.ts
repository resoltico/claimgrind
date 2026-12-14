import { reportSessionLoss } from "../session/sessionLoss";
import { deliveryOptions } from "./deliveryOptions";
/** The only browser network handoff; callers supply immutable serialized bytes. */
export const sendHttp = async (
  endpoint: { readonly path: string; readonly method: string },
  headers: Readonly<Record<string, string>>,
  body: BodyInit | undefined,
  signal: AbortSignal,
  deferSessionLoss = false,
): Promise<Response> => {
  const response = await fetch(endpoint.path, {
    method: endpoint.method,
    headers,
    body: body ?? null,
    ...deliveryOptions(signal),
  });
  const credential = headers["X-ClaimGrind-Antiforgery"];
  if (response.status === 401 && credential !== undefined && !signal.aborted && !deferSessionLoss) {
    reportSessionLoss(credential);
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

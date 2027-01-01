import {
  antiforgeryHeader,
  contractHeader,
  installationHeader,
  csvExportTransport,
  consumerContractIdentity,
  strictByteProfile,
  isCsvExportFailure,
  isHostFailure,
  matchesApplicationReplyStatus,
  type ExportRequest,
  type ExportFailureReply,
} from "@contracts/client";
import type { ApiResult } from "../protocol/types";
import { localNotice, type OpenNotice } from "../protocol/notices";
import type { OwnerScope } from "../protocol/ownerScope";
import { acceptsJsonMedia, admitBytes } from "../protocol/schema";
import { openNotice } from "./outcomes";
import { responseBytes } from "./responseBytes";
import { withinResponseDeadline } from "./responseDeadline";
import { sendHttp } from "./transport";

export type CsvDownload = { readonly bytes: Uint8Array<ArrayBuffer>; readonly filename: string };
type CsvOutcome =
  | { readonly kind: "DOWNLOAD"; readonly document: CsvDownload }
  | { readonly kind: "FAILED"; readonly reply: ExportFailureReply };
const media = (response: Response) =>
  response.headers.get("content-type")?.split(";", 1)[0]?.trim().toLowerCase();
const csvLength = (response: Response): number | null => {
  const value = response.headers.get("content-length");
  if (value === null || !/^(0|[1-9][0-9]*)$/u.test(value)) {
    return null;
  }
  const length = Number(value);
  return Number.isSafeInteger(length) &&
    length > 0 &&
    length <= csvExportTransport.maximumResponseBytes
    ? length
    : null;
};
const invalid = (status: number): ApiResult<CsvOutcome> => ({
  kind: "deliveryFailure",
  notice: { kind: "invalidHttp", status },
});
const jsonFailure = async (
  response: Response,
  signal: AbortSignal,
): Promise<ApiResult<CsvOutcome>> => {
  if (!acceptsJsonMedia(response.headers)) {
    void response.body?.cancel().catch(() => undefined);
    return invalid(response.status);
  }
  const value = admitBytes(
    await responseBytes(response, strictByteProfile.maximumResponseBytes, signal),
  );
  if (matchesApplicationReplyStatus(value, response.status) && isCsvExportFailure(value)) {
    return { kind: "outcome", status: response.status, value: { kind: "FAILED", reply: value } };
  }
  if (isHostFailure(value, response.status)) {
    return { kind: "hostFailure", status: response.status, failure: value.hostFailure };
  }
  return invalid(response.status);
};
const csvMetadata = (response: Response, selection: ExportRequest, owner: OwnerScope) => {
  const length = csvLength(response);
  const filename = csvExportTransport.filenames[selection.query];
  const disposition = response.headers.get("content-disposition");
  const safeDisposition =
    disposition === `attachment; filename="${filename}"` ||
    disposition === `attachment; filename=${filename}`;
  if (
    length === null ||
    response.headers.get(csvExportTransport.completeHeader) !== csvExportTransport.completeValue ||
    response.headers.has(csvExportTransport.nextHeader) ||
    response.headers.get("content-encoding")?.trim().toLowerCase() !== "identity" ||
    !safeDisposition ||
    response.headers.get(installationHeader) !== owner.installationId ||
    response.headers.get(csvExportTransport.requesterHeader) !== owner.actorId
  ) {
    return null;
  }
  return { length, filename };
};
const receive = async (
  response: Response,
  selection: ExportRequest,
  owner: OwnerScope,
  signal: AbortSignal,
): Promise<ApiResult<CsvOutcome>> => {
  try {
    if (response.status !== 200 || media(response) !== csvExportTransport.mediaType) {
      const result = await jsonFailure(response, signal);
      return signal.aborted
        ? { kind: "deliveryFailure", notice: localNotice("cancelled") }
        : result;
    }
    const metadata = csvMetadata(response, selection, owner);
    if (metadata === null) {
      void response.body?.cancel().catch(() => undefined);
      return invalid(response.status);
    }
    const bytes = await responseBytes(response, csvExportTransport.maximumResponseBytes, signal);
    if (bytes.length !== metadata.length || signal.aborted) {
      return invalid(response.status);
    }
    new TextDecoder("utf-8", { fatal: true }).decode(bytes);
    return {
      kind: "outcome",
      status: response.status,
      value: { kind: "DOWNLOAD", document: { bytes, filename: metadata.filename } },
    };
  } catch {
    return signal.aborted
      ? { kind: "deliveryFailure", notice: localNotice("cancelled") }
      : invalid(response.status);
  }
};
/** Admits only a complete file that the server released to the person who asked for it. */
export const requestCsvExport = (
  selection: ExportRequest,
  credential: string,
  owner: OwnerScope,
  callerSignal: AbortSignal,
): Promise<ApiResult<CsvOutcome>> =>
  withinResponseDeadline(async (signal) => {
    if (owner.serviceOrigin !== window.location.origin) {
      return { kind: "deliveryFailure", notice: localNotice("cancelled"), dispatched: false };
    }
    const body = JSON.stringify(selection);
    if (new TextEncoder().encode(body).length > strictByteProfile.maximumRequestBytes) {
      return { kind: "deliveryFailure", notice: localNotice("invalidInput"), dispatched: false };
    }
    try {
      const response = await sendHttp(
        csvExportTransport,
        {
          Accept: "text/csv, application/json",
          "Content-Type": "application/json",
          [contractHeader]: consumerContractIdentity,
          [installationHeader]: owner.installationId,
          [antiforgeryHeader]: credential,
        },
        body,
        signal,
      );
      return await receive(response, selection, owner, signal);
    } catch {
      return {
        kind: "deliveryFailure",
        notice: localNotice(signal.aborted ? "cancelled" : "unreachable"),
      };
    }
  }, callerSignal);

/** An export is a read of a list. Its other advice has no arguments (ExportAdvice.fs). */
export const csvExportNotice = (result: ApiResult<CsvOutcome>): OpenNotice | null => {
  if (result.kind === "deliveryFailure") {
    return result.notice;
  }
  if (result.kind === "hostFailure") {
    return result.failure.code === "CONTRACT_MISMATCH"
      ? localNotice("definitionMismatch")
      : { kind: "diagnostic", diagnostic: result.failure };
  }
  if (result.value.kind === "DOWNLOAD") {
    return null;
  }
  const { outcome } = result.value.reply;
  switch (outcome.kind) {
    case "REJECTED":
      return (
        openNotice({ kind: "human", advice: outcome.rejection.advice }) ??
        localNotice("resourceUnavailable")
      );
    case "FAILED":
      return { kind: "fault", fault: outcome.fault };
    case "LIMIT_EXCEEDED":
    case "PROCESSING_TIMEOUT":
    case "INVALID_CONTINUATION":
      return openNotice({ kind: "human", advice: outcome.advice }) ?? localNotice("downloadFailed");
  }
};

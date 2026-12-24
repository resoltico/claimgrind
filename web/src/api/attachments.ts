import {
  attachmentTransport,
  consumerContractIdentity,
  isAttachmentTransferFailure,
  isHostFailure,
  matchesApplicationReplyStatus,
  strictByteProfile,
  type AttachmentDelivery,
  type AttachmentReadRequest,
  type AttachmentTransferControl,
  type AttachmentTransferFailureReply,
} from "@contracts/client";
import previewResources from "virtual:attachment-preview-resources";
import { sameOwnerScope, type OwnerScope } from "../protocol/ownerScope";
import { localNotice, type OpenNotice } from "../protocol/notices";
import { acceptsJsonMedia, admitBytes } from "../protocol/schema";
import type { ApiResult } from "../protocol/types";
import { isDisclosureRefused, openNotice } from "./outcomes";
import { exactResponseBytes, responseBytes } from "./responseBytes";
import { withinResponseDeadline } from "./responseDeadline";
import { getAttachmentPreviewResourceHttp, sendHttp } from "./transport";

type TransferKind = AttachmentTransferControl["kind"];
export type AttachmentBinary = {
  readonly bytes: Uint8Array<ArrayBuffer>;
  readonly mediaType: string;
};
type TransferOutcome =
  | { readonly kind: "RECEIVED"; readonly file: AttachmentBinary }
  | { readonly kind: "FAILED"; readonly reply: AttachmentTransferFailureReply };
const invalid = (status: number): ApiResult<TransferOutcome> => ({
  kind: "deliveryFailure",
  notice: { kind: "invalidHttp", status },
});
const expired = {
  kind: "deliveryFailure",
  notice: localNotice("cancelled"),
} as const;
const admittedMedia = (kind: TransferKind, mediaType: string) =>
  kind === "DOWNLOAD"
    ? mediaType === attachmentTransport.downloadMediaType
    : mediaType === attachmentTransport.pngMediaType ||
      mediaType === attachmentTransport.jpegMediaType ||
      mediaType === attachmentTransport.pdfMediaType;
const admittedLength = (header: string | null): number | null => {
  if (header === null || !/^(0|[1-9][0-9]{0,7})$/u.test(header)) {
    return null;
  }
  const length = Number(header);
  return length <= attachmentTransport.maximumFileBytes ? length : null;
};
const admittedName = (disposition: string | null, name: string): boolean =>
  disposition === `${attachmentTransport.dispositionPrefix}${encodeURIComponent(name)}`;
const uncached = (headers: Headers): boolean => {
  const directives = (headers.get("cache-control") ?? "")
    .toLowerCase()
    .split(",")
    .map((value) => value.trim());
  return directives.includes("no-store") && directives.includes("no-transform");
};
const identified = (headers: Headers, selection: AttachmentReadRequest, owner: OwnerScope) =>
  selection.target.kind === "ID" &&
  headers.get(attachmentTransport.caseHeader) === selection.target.caseId &&
  headers.get(attachmentTransport.attachmentHeader) === selection.attachmentId &&
  headers.get("ClaimGrind-Installation") === owner.installationId;

const admission = (
  response: Response,
  kind: TransferKind,
  selection: AttachmentReadRequest,
  delivery: AttachmentDelivery,
  owner: OwnerScope,
) => {
  const { headers } = response;
  const mediaType = headers.get("content-type");
  const length = admittedLength(headers.get("content-length"));
  const digest = headers.get(attachmentTransport.digestHeader);
  if (
    response.status !== 200 ||
    mediaType === null ||
    !admittedMedia(kind, mediaType) ||
    length !== delivery.length ||
    digest === null ||
    !identified(headers, selection, owner) ||
    !/^sha-256=:[A-Za-z0-9+/]{43}=:$/u.test(digest) ||
    headers.get("content-encoding") !== "identity" ||
    !uncached(headers) ||
    (kind === "DOWNLOAD"
      ? !admittedName(headers.get("content-disposition"), delivery.name)
      : headers.has("content-disposition"))
  ) {
    return null;
  }
  return { mediaType, length, digest };
};
const jsonFailure = async (
  response: Response,
  owner: OwnerScope,
  signal: AbortSignal,
): Promise<ApiResult<TransferOutcome>> => {
  const value = admitBytes(
    await responseBytes(response, strictByteProfile.maximumResponseBytes, signal),
  );
  if (
    matchesApplicationReplyStatus(value, response.status) &&
    response.headers.get("ClaimGrind-Installation") === owner.installationId &&
    isAttachmentTransferFailure(value)
  ) {
    return { kind: "outcome", status: response.status, value: { kind: "FAILED", reply: value } };
  }
  if (isHostFailure(value, response.status)) {
    return { kind: "hostFailure", status: response.status, failure: value.hostFailure };
  }
  return invalid(response.status);
};
const digestBytes = (bytes: Uint8Array<ArrayBuffer>) => crypto.subtle.digest("SHA-256", bytes);
const binaryResult = async (
  response: Response,
  metadata: NonNullable<ReturnType<typeof admission>>,
  expectedDigest: string,
  current: () => boolean,
  signal: AbortSignal,
): Promise<ApiResult<TransferOutcome>> => {
  const bytes = await exactResponseBytes(response, metadata.length, signal);
  const hash = new Uint8Array(await digestBytes(bytes));
  const digest = btoa(String.fromCharCode(...hash));
  const hexadecimal = Array.from(hash, (byte) => byte.toString(16).padStart(2, "0")).join("");
  if (signal.aborted || !current()) {
    return expired;
  }
  return metadata.digest === `sha-256=:${digest}:` && hexadecimal === expectedDigest
    ? {
        kind: "outcome",
        status: response.status,
        value: { kind: "RECEIVED", file: { bytes, mediaType: metadata.mediaType } },
      }
    : invalid(response.status);
};
const receive = async (
  response: Response,
  kind: TransferKind,
  selection: AttachmentReadRequest,
  delivery: AttachmentDelivery,
  owner: OwnerScope,
  current: () => boolean,
  signal: AbortSignal,
): Promise<ApiResult<TransferOutcome>> => {
  try {
    if (acceptsJsonMedia(response.headers)) {
      const result = await jsonFailure(response, owner, signal);
      return signal.aborted || !current() ? expired : result;
    }
    const metadata = admission(response, kind, selection, delivery, owner);
    if (metadata === null) {
      void response.body?.cancel().catch(() => undefined);
      return invalid(response.status);
    }
    return await binaryResult(response, metadata, delivery.sha256, current, signal);
  } catch {
    return signal.aborted || !current() ? expired : invalid(response.status);
  }
};

export const requestAttachment = (
  kind: TransferKind,
  selection: AttachmentReadRequest,
  delivery: AttachmentDelivery,
  credential: string,
  owner: OwnerScope,
  currentOwner: () => OwnerScope | null,
  callerSignal: AbortSignal,
): Promise<ApiResult<TransferOutcome>> =>
  withinResponseDeadline(
    async (signal) => {
      const current = () =>
        sameOwnerScope(owner, currentOwner()) && owner.serviceOrigin === window.location.origin;
      if (!current()) {
        return { ...expired, dispatched: false };
      }
      const body = JSON.stringify(selection);
      if (new TextEncoder().encode(body).length > strictByteProfile.maximumRequestBytes) {
        return { kind: "deliveryFailure", notice: localNotice("invalidInput"), dispatched: false };
      }
      try {
        const path =
          kind === "DOWNLOAD" ? attachmentTransport.downloadPath : attachmentTransport.previewPath;
        const media =
          kind === "DOWNLOAD"
            ? attachmentTransport.downloadMediaType
            : `${attachmentTransport.pngMediaType}, ${attachmentTransport.jpegMediaType}, ${attachmentTransport.pdfMediaType}`;
        const response = await sendHttp(
          { path, method: attachmentTransport.method },
          {
            Accept: `${media}, application/json`,
            "Content-Type": "application/json",
            "ClaimGrind-Contract": consumerContractIdentity,
            "ClaimGrind-Installation": owner.installationId,
            "X-ClaimGrind-Antiforgery": credential,
          },
          body,
          signal,
        );
        return await receive(response, kind, selection, delivery, owner, current, signal);
      } catch {
        return signal.aborted || !current()
          ? expired
          : { kind: "deliveryFailure", notice: localNotice("unreachable") };
      }
    },
    callerSignal,
    attachmentTransport.deadlineMilliseconds,
  );

export const isAttachmentDisclosureRefused = (result: ApiResult<TransferOutcome>): boolean =>
  result.kind === "outcome"
    ? result.value.kind === "FAILED" &&
      isDisclosureRefused({ ...result, value: result.value.reply })
    : isDisclosureRefused(result);

/** AttachmentReads.fs refuses a file for the reader's access, or its preview without a detail. */
export const attachmentNotice = (result: ApiResult<TransferOutcome>): OpenNotice | null => {
  if (result.kind === "deliveryFailure") {
    return result.notice;
  }
  if (result.kind === "hostFailure") {
    return { kind: "diagnostic", diagnostic: result.failure };
  }
  if (result.value.kind === "RECEIVED") {
    return null;
  }
  const { outcome } = result.value.reply;
  if (outcome.kind === "REJECTED") {
    return (
      openNotice({ kind: "human", advice: outcome.rejection.advice }) ??
      localNotice("resourceUnavailable")
    );
  }
  return { kind: "fault", fault: outcome.fault };
};

/** Resolve only assets identified by the viewer build. The frame supplies neither a URL nor credentials. */
export const readAttachmentPreviewResource = async (
  type: keyof typeof previewResources,
  name: string,
  signal: AbortSignal,
): Promise<ArrayBuffer | null> => {
  const resources = previewResources[type];
  if (!Object.hasOwn(resources, name)) {
    return null;
  }
  const response = await getAttachmentPreviewResourceHttp(resources[name]!, signal);
  return response.ok ? response.arrayBuffer() : null;
};

export type CapturedAttachment = { file: File; digest: string };

type AttachmentCapture =
  | { kind: "captured"; value: CapturedAttachment }
  | { kind: "tooLarge"; actualBytes: number }
  | { kind: "changed" }
  | { kind: "unreadable" }
  | { kind: "inactive" };

const snapshotAttachment = async (file: File, signal: AbortSignal): Promise<AttachmentCapture> => {
  const actualBytes = file.size;
  if (actualBytes > attachmentTransport.maximumFileBytes) {
    return { kind: "tooLarge", actualBytes };
  }
  let buffer: ArrayBuffer;
  try {
    buffer = await file.arrayBuffer();
  } catch {
    return { kind: "unreadable" };
  }
  if (signal.aborted) {
    return { kind: "inactive" };
  }
  if (buffer.byteLength !== actualBytes) {
    return { kind: "changed" };
  }
  const bytes = new Uint8Array(buffer);
  const hash = new Uint8Array(await digestBytes(bytes));
  if (signal.aborted) {
    return { kind: "inactive" };
  }
  const digest = Array.from(hash, (byte) => byte.toString(16).padStart(2, "0")).join("");
  return { kind: "captured", value: { file: new File([bytes], file.name), digest } };
};

let capturing = false;
const captureListeners = new Set<() => void>();

export const attachmentCaptureBusy = () => capturing;

export const subscribeAttachmentCapture = (listener: () => void) => {
  captureListeners.add(listener);
  return () => {
    captureListeners.delete(listener);
  };
};

const captureActivity = (active: boolean) => {
  capturing = active;
  for (const listener of captureListeners) {
    listener();
  }
};

export const captureAttachment = async (
  select: () => File | Promise<File>,
  signal: AbortSignal,
): Promise<AttachmentCapture> => {
  if (capturing || signal.aborted) {
    return { kind: "inactive" };
  }
  captureActivity(true);
  try {
    let file: File;
    try {
      file = await select();
    } catch {
      return { kind: "unreadable" };
    }
    return signal.aborted ? { kind: "inactive" } : await snapshotAttachment(file, signal);
  } finally {
    captureActivity(false);
  }
};

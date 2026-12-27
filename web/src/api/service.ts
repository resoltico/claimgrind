import { hostFailureConsequence } from "../protocol/delivery";
import { waitUntil } from "../utils/waitUntil";
import { captureBusinessDateObserver, type BusinessDateScope } from "./businessDateObservation";
import type { PreparedRequest } from "../protocol/preparedRequest";
import { sendHttp } from "./transport";
import { reportSessionDoubt, reportSessionLoss } from "../session/sessionLoss";
import { responseBytes } from "./responseBytes";
import type { ApiResult, EndpointOutcome, ServiceResponse } from "../protocol/types";
import { withinResponseDeadline } from "./responseDeadline";
import { localNotice, type OpenNotice } from "../protocol/notices";
import { openNotice, resultNotice } from "./outcomes";
import {
  type ApprovalRequest,
  type EndpointId,
  type Link,
  type Representation,
  representationHeader,
  type RequestByEndpoint,
  endpoints,
  attachmentTransport,
  strictByteProfile,
  consumerContractIdentity,
  correlationOf,
  isEndpointResponse,
  matchesApplicationReplyStatus,
  replyKinds,
} from "@contracts/client";
import { operationTask } from "../protocol/taskCatalog";
import { acceptsJsonMedia, admitBytes } from "../protocol/schema";
import { isHostFailure, isObject } from "../protocol/client";
export type * from "../protocol/types";
export { isCurrentCase } from "../protocol/types";
export { resultNotice } from "./outcomes";
/** Typed endpoint bindings belong to the transport; operation tasks are selected from Core controls. */
export const apiEndpoints = {
  session: "session",
  sessionLogout: "session.logout",
  approvalStart: "approval.start",
  operationPreview: "operation.preview",
  operationExecute: "operation.execute",
  caseGet: "case.get",
  caseAssignees: "case.assignees",
  caseList: "case.list",
  caseSummary: "case.summary",
  caseTimeline: "case.timeline",
  caseNotes: "case.notes",
  caseAttachments: "case.attachments",
  casePayments: "case.payments",
  reminderList: "reminder.list",
  reminderGet: "reminder.get",
  workViews: "work.views",
  operationGet: "operation.get",
  peopleList: "people.list",
  peopleGrants: "people.grants",
  peopleHistory: "people.history",
  peopleRequests: "people.requests",
  disclosureTrail: "disclosure.trail",
  context: "context",
  peopleRequestsSubmit: "people.requests.submit",
  peopleRequestsDismiss: "people.requests.dismiss",
  terminateOwnSessions: "session.terminateOwn",
  terminatePersonSessions: "people.terminateSessions",
} as const satisfies Readonly<Record<string, EndpointId>>;
/**
 * Requests that the server refuses only for the reader's access or question. The reads are those a
 * document may link to. They end in Refusal.Access, InvalidCursor,
 * TraversalChanged, InvalidInput, CaseDateRange, DisclosureDateRange or ApprovalRequired (Application/Reads,
 * PeopleQueries.fs, OperationService.fs for a lookup). A request for access is about the person who
 * sends it (AccessRequestQueries.fs). A refused command also says something about the case or
 * account it was for, even without arguments, so no other command belongs here. Starting an
 * approval looks at the person's sign-in only, not at what they ask to have approved.
 */
export type ReaderEndpoint =
  | Link["endpoint"]
  | (typeof apiEndpoints)["peopleRequestsSubmit" | "session" | "sessionLogout" | "approvalStart"];
export const readerNotice = (
  _endpoint: ReaderEndpoint,
  result: ApiResult<EndpointOutcome>,
): OpenNotice => openNotice(resultNotice(result)) ?? localNotice("incomplete");
const businessDateScope = (id: EndpointId): BusinessDateScope =>
  id === apiEndpoints.context ? "REQUESTER" : "RESOURCE";
const responseLimit = strictByteProfile.maximumResponseBytes;
const readJson = async (response: Response, signal: AbortSignal): Promise<unknown> => {
  if (!acceptsJsonMedia(response.headers)) {
    void response.body?.cancel().catch(() => undefined);
    return null;
  }
  try {
    return admitBytes(await responseBytes(response, responseLimit, signal));
  } catch {
    return null;
  }
};
const echoesOperationId = <K extends EndpointId>(
  id: K,
  input: RequestByEndpoint[K] | undefined,
  reply: unknown,
): boolean =>
  !correlationOf[id] ||
  (input !== undefined &&
    "operationId" in input &&
    typeof input.operationId === "string" &&
    isObject(reply) &&
    input.operationId === reply["operationId"]);

const structurallyValid = (id: EndpointId, value: unknown): boolean =>
  isEndpointResponse(id, value);

const retryAfterDelay = (response: Response): number | null => {
  const value = response.status === 429 ? response.headers.get("retry-after") : null;
  if (value === null) {
    return null;
  }
  if (/^[0-9]{1,3}$/u.test(value)) {
    const delay = Number(value) * 1000;
    return delay <= 300_000 ? delay : null;
  }
  const timestamp = Date.parse(value);
  const delay = timestamp - Date.now();
  return Number.isFinite(timestamp) &&
    new Date(timestamp).toUTCString() === value &&
    delay >= 0 &&
    delay <= 300_000
    ? delay
    : null;
};

const result = async <K extends EndpointId, R extends Representation>(
  id: K,
  response: Response,
  signal: AbortSignal,
  input: RequestByEndpoint[K] | undefined,
  representation: R,
): Promise<ApiResult<ServiceResponse<K, R>>> => {
  const value = await readJson(response, signal);
  const { requiresRepresentation } = endpoints.find((endpoint) => endpoint.id === id)!;
  if (signal.aborted) {
    return { kind: "deliveryFailure", notice: localNotice("cancelled") };
  }
  if (
    matchesApplicationReplyStatus(value, response.status) &&
    isObject(value) &&
    (!requiresRepresentation || value["representation"] === representation) &&
    echoesOperationId(id, input, value) &&
    structurallyValid(id, value)
  ) {
    const reply = {
      kind: "outcome",
      // oxlint-disable-next-line typescript/no-unsafe-type-assertion -- Generated structural admission plus representation and operation correlation establish this endpoint response.
      value: value as ServiceResponse<K, R>,
      status: response.status,
    } as const;
    return reply;
  }
  if (isHostFailure(value, response.status)) {
    const retryAfterMs = retryAfterDelay(response);
    const reply = {
      kind: "hostFailure",
      failure: value.hostFailure,
      status: response.status,
      ...(retryAfterMs === null ? {} : { retryAfterMs }),
    } as const;
    return reply;
  }
  return { kind: "deliveryFailure", notice: { kind: "invalidHttp", status: response.status } };
};
/**
 * Wide enough for what one person's queue of reads refuses at once to be read in turn, and short
 * enough that a renewal can be refused twice and still arrive before the facts leave the screen.
 */
const resendSpreadMs = 500;
const retryRateLimited = async <T>(
  request: () => Promise<{ response: Response; reply: ApiResult<T> }>,
  signal: AbortSignal,
) => {
  const first = await request();
  if (
    first.reply.kind !== "hostFailure" ||
    first.reply.failure.code !== "RATE_LIMITED" ||
    hostFailureConsequence(first.reply.failure.phase).mayHaveRecorded
  ) {
    return first;
  }
  // A resend sooner than the host advises would be refused again; a longer or unreadable advice
  // leaves the refusal standing.
  const advised =
    first.reply.retryAfterMs ?? (first.response.headers.has("retry-after") ? null : 1000);
  if (advised === null || advised > 5000) {
    return first;
  }
  // Views that renew together are refused together. Coming back at one moment, they would be again.
  await waitUntil(Date.now() + advised + Math.random() * resendSpreadMs, signal);
  return signal.aborted ? first : request();
};

const reportOwnedSessionLoss = (
  response: Response,
  signal: AbortSignal,
  reply: ApiResult<unknown>,
  credential: string | undefined,
  preparationId: string | undefined,
) => {
  if (signal.aborted || credential === undefined || preparationId === undefined) {
    return;
  }
  const refusal = reply.kind === "hostFailure" ? reply.failure.code : null;
  if (response.status === 401) {
    reportSessionLoss(credential, refusal === "SESSION_REJECTED" ? preparationId : undefined);
  } else if (response.status === 403) {
    reportSessionDoubt(credential, refusal === "ANTIFORGERY_REJECTED" ? preparationId : undefined);
  }
};

/** What a request for a read that needs an approval shows, and who learns what came of it. */
export type PresentedApproval = Readonly<{
  headers: Readonly<Record<string, string>>;
  answered: (headers: Headers, refused: boolean) => void;
}>;
const requestHeaders = (
  credential: string | undefined,
  {
    representation,
    installationId,
    hasBody,
    approval,
  }: Readonly<{
    representation: Representation | undefined;
    installationId: string | undefined;
    hasBody: boolean;
    approval: PresentedApproval | undefined;
  }>,
): Record<string, string> => ({
  Accept: "application/json",
  "ClaimGrind-Contract": consumerContractIdentity,
  ...(representation === undefined ? {} : { [representationHeader]: representation }),
  ...(installationId === undefined ? {} : { "ClaimGrind-Installation": installationId }),
  ...(credential === undefined ? {} : { "X-ClaimGrind-Antiforgery": credential }),
  ...(hasBody ? { "Content-Type": "application/json" } : {}),
  ...approval?.headers,
});
const reportToApproval = (
  approval: PresentedApproval | undefined,
  response: Response,
  reply: ApiResult<EndpointOutcome>,
) => {
  if (reply.kind === "outcome") {
    approval?.answered(response.headers, reply.value.outcome.kind === replyKinds.REJECTED);
  }
};

function send<K extends EndpointId>(
  id: K,
  credential: string | undefined,
  body: string | undefined,
  signal: AbortSignal,
  input: RequestByEndpoint[K] | undefined,
  installationId?: string,
): Promise<ApiResult<ServiceResponse<K>>>;
function send<K extends EndpointId, R extends Representation>(
  id: K,
  credential: string | undefined,
  body: string | undefined,
  signal: AbortSignal,
  input: RequestByEndpoint[K] | undefined,
  installationId: string | undefined,
  representation: R,
  preparationId?: string,
  approval?: PresentedApproval,
): Promise<ApiResult<ServiceResponse<K, R>>>;
function send<K extends EndpointId>(
  id: K,
  credential: string | undefined,
  body: string | undefined,
  signal: AbortSignal,
  input: RequestByEndpoint[K] | undefined,
  installationId?: string,
  representation: Representation = "HUMAN",
  preparationId?: string,
  approval?: PresentedApproval,
): Promise<ApiResult<ServiceResponse<K, Representation>>> {
  if (signal.aborted) {
    return Promise.resolve({
      kind: "deliveryFailure",
      notice: localNotice("cancelled"),
      dispatched: false,
    });
  }
  try {
    if (body !== undefined) {
      if (new TextEncoder().encode(body).length > strictByteProfile.maximumRequestBytes) {
        throw new Error("Request exceeds its byte allowance.");
      }
    }
  } catch {
    return Promise.resolve({
      kind: "deliveryFailure",
      notice: localNotice("incomplete"),
      dispatched: false,
    });
  }
  const endpoint = endpoints.find((candidate) => candidate.id === id)!;
  if (endpoint.requiresInstallation && installationId === undefined) {
    return Promise.resolve({
      kind: "deliveryFailure",
      notice: localNotice("invalidInput"),
      dispatched: false,
    });
  }
  const headers = requestHeaders(credential, {
    representation: endpoint.requiresRepresentation ? representation : undefined,
    installationId,
    hasBody: body !== undefined,
    approval,
  });
  const observeDate = captureBusinessDateObserver(businessDateScope(id), credential);
  const network = async (
    deliveredSignal: AbortSignal,
  ): Promise<ApiResult<ServiceResponse<K, Representation>>> => {
    if (deliveredSignal.aborted) {
      return { kind: "deliveryFailure", notice: localNotice("cancelled"), dispatched: false };
    }
    try {
      const { response, reply } = await retryRateLimited(async () => {
        const attempted = await sendHttp(
          endpoint,
          headers,
          body,
          deliveredSignal,
          preparationId !== undefined,
        );
        const decoded = await result(id, attempted, deliveredSignal, input, representation);
        return { response: attempted, reply: decoded };
      }, deliveredSignal);
      reportOwnedSessionLoss(response, deliveredSignal, reply, credential, preparationId);
      if (!signal.aborted && !deliveredSignal.aborted && reply.kind === "outcome") {
        observeDate(reply.value);
      }
      reportToApproval(approval, response, reply);
      return reply;
    } catch {
      return {
        kind: "deliveryFailure",
        notice: localNotice(deliveredSignal.aborted ? "cancelled" : "unreachable"),
      };
    }
  };
  return network(signal);
}
function request<K extends EndpointId>(
  id: K,
  credential: string | undefined,
  body: RequestByEndpoint[K] | undefined,
  signal?: AbortSignal,
  installationId?: string,
): Promise<ApiResult<ServiceResponse<K>>>;
function request<K extends EndpointId, R extends Representation>(
  id: K,
  credential: string | undefined,
  body: RequestByEndpoint[K] | undefined,
  signal: AbortSignal | undefined,
  installationId: string | undefined,
  representation: R,
  approval?: PresentedApproval,
): Promise<ApiResult<ServiceResponse<K, R>>>;
function request<K extends EndpointId>(
  id: K,
  credential: string | undefined,
  body: RequestByEndpoint[K] | undefined,
  signal?: AbortSignal,
  installationId?: string,
  representation: Representation = "HUMAN",
  approval?: PresentedApproval,
): Promise<ApiResult<ServiceResponse<K, Representation>>> {
  return withinResponseDeadline(
    (owned) =>
      send(
        id,
        credential,
        body === undefined ? undefined : JSON.stringify(body),
        owned,
        body,
        installationId,
        representation,
        undefined,
        approval,
      ),
    signal,
  );
}
export function requestEndpoint<K extends EndpointId>(
  id: K,
  credential: string,
  input: RequestByEndpoint[K],
  signal?: AbortSignal,
  installationId?: string,
): Promise<ApiResult<ServiceResponse<K>>>;
export function requestEndpoint<K extends EndpointId, R extends Representation>(
  id: K,
  credential: string,
  input: RequestByEndpoint[K],
  signal: AbortSignal | undefined,
  installationId: string | undefined,
  representation: R,
  approval?: PresentedApproval,
): Promise<ApiResult<ServiceResponse<K, R>>>;
export function requestEndpoint<K extends EndpointId>(
  id: K,
  credential: string,
  input: RequestByEndpoint[K],
  signal?: AbortSignal,
  installationId?: string,
  representation: Representation = "HUMAN",
  approval?: PresentedApproval,
): Promise<ApiResult<ServiceResponse<K, Representation>>> {
  return request(id, credential, input, signal, installationId, representation, approval);
}
const uploadAttachment = (
  prepared: PreparedRequest<"operation.execute">,
  file: File,
  credential: string,
  installationId: string,
  callerSignal: AbortSignal,
  firstWrite = false,
): Promise<ApiResult<ServiceResponse<"operation.execute">>> =>
  withinResponseDeadline(
    async (signal, admit) => {
      if (
        signal.aborted ||
        operationTask(prepared.input.task).execution !== "ATTACHMENT_UPLOAD" ||
        file.size > attachmentTransport.maximumFileBytes
      ) {
        return { kind: "deliveryFailure", notice: localNotice("cancelled"), dispatched: false };
      }
      const form = new FormData();
      form.append(
        attachmentTransport.manifestPartName,
        new Blob([prepared.bytes], { type: attachmentTransport.manifestMediaType }),
        attachmentTransport.manifestFileName,
      );
      form.append(
        attachmentTransport.filePartName,
        new Blob([file], { type: attachmentTransport.downloadMediaType }),
        attachmentTransport.fileName,
      );
      const observeDate = captureBusinessDateObserver("RESOURCE", credential);
      try {
        const { response, reply } = await retryRateLimited(async () => {
          const attempted = await sendHttp(
            { path: attachmentTransport.uploadPath, method: attachmentTransport.method },
            {
              Accept: "application/json",
              "ClaimGrind-Contract": consumerContractIdentity,
              "ClaimGrind-Installation": installationId,
              "X-ClaimGrind-Antiforgery": credential,
              [representationHeader]: "HUMAN",
            },
            form,
            signal,
            firstWrite,
          );
          const decoded = await result(
            prepared.endpoint,
            attempted,
            signal,
            prepared.input,
            "HUMAN",
          );
          return { response: attempted, reply: decoded };
        }, signal);
        if (
          reply.kind === "outcome" &&
          response.headers.get("ClaimGrind-Installation") !== installationId
        ) {
          return {
            kind: "deliveryFailure",
            notice: { kind: "invalidHttp", status: response.status },
          };
        }
        admit(reply);
        reportOwnedSessionLoss(
          response,
          signal,
          reply,
          credential,
          firstWrite ? prepared.input.operationId : undefined,
        );
        if (!signal.aborted && reply.kind === "outcome") {
          observeDate(reply.value);
        }
        return reply;
      } catch {
        return {
          kind: "deliveryFailure",
          notice: localNotice(signal.aborted ? "cancelled" : "unreachable"),
        };
      }
    },
    callerSignal,
    attachmentTransport.deadlineMilliseconds,
  );

export const service = {
  uploadAttachment,
  session: (signal?: AbortSignal) => request("session", undefined, undefined, signal),
  logout: (credential: string) => request("session.logout", credential, {}),
  startApproval: (
    approved: ApprovalRequest,
    language: string,
    credential: string,
    signal: AbortSignal,
  ) => request(apiEndpoints.approvalStart, credential, { request: approved, language }, signal),
  context: (credential: string, signal?: AbortSignal) => request("context", credential, {}, signal),
  list: (cursor: string | null, limit: number, credential: string, signal?: AbortSignal) =>
    request("case.list", credential, { ...(cursor === null ? {} : { cursor }), limit }, signal),
  peopleList: (cursor: string | null, credential: string, signal?: AbortSignal) =>
    request(
      "people.list",
      credential,
      { ...(cursor === null ? {} : { cursor }), limit: 50 },
      signal,
    ),
  peopleGrants: (
    actorId: string,
    cursor: string | null,
    credential: string,
    signal?: AbortSignal,
  ) =>
    request(
      "people.grants",
      credential,
      { actorId, ...(cursor === null ? {} : { cursor }), limit: 50 },
      signal,
    ),
  operationGet: (
    operationId: string,
    credential: string,
    installationId: string | undefined,
    signal?: AbortSignal,
  ) => request("operation.get", credential, { operationId }, signal, installationId),
  preview: (
    prepared: PreparedRequest<"operation.execute">,
    credential: string,
    signal?: AbortSignal,
  ) =>
    withinResponseDeadline(
      (owned) =>
        send(
          apiEndpoints.operationPreview,
          credential,
          prepared.bytes,
          owned,
          prepared.input,
          undefined,
          "HUMAN",
          prepared.input.operationId,
        ),
      signal,
    ),
  execute: (
    prepared: PreparedRequest<"operation.execute">,
    credential: string,
    installationId: string | undefined,
    firstWrite = false,
  ) =>
    withinResponseDeadline((owned) =>
      send(
        prepared.endpoint,
        credential,
        prepared.bytes,
        owned,
        prepared.input,
        installationId,
        "HUMAN",
        firstWrite ? prepared.input.operationId : undefined,
      ),
    ),
};

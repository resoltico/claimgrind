import { recommendedActions } from "@contracts/client";
import { diagnosticMessageKeys } from "@contracts/messages";
import type { AttachmentTransferFailureReply } from "@contracts/client";
import type { ApiResult, EndpointOutcome } from "../protocol/types";
import { localNotice, type Notice, type OpenNotice } from "../protocol/notices";
const humanNotice = (value: EndpointOutcome): Notice | null => {
  if ("representation" in value && value.representation === "HUMAN") {
    if (value.outcome.kind === "REJECTED") {
      return { kind: "human", advice: value.outcome.rejection.advice };
    }
  }
  if (value.outcome.kind === "FAILED") {
    return { kind: "fault", fault: value.outcome.fault };
  }
  return null;
};
export const resultNotice = (result: ApiResult<EndpointOutcome>): Notice => {
  if (result.kind === "deliveryFailure") {
    return result.notice;
  }
  if (result.kind === "hostFailure") {
    return result.failure.code === "CONTRACT_MISMATCH"
      ? localNotice("definitionMismatch")
      : {
          kind: "diagnostic",
          diagnostic: result.failure,
        };
  }
  const { value } = result;
  const human = humanNotice(value);
  if (human !== null) {
    return human;
  }
  const { outcome } = value;
  if (outcome.kind === "PENDING") {
    return localNotice("unresolved");
  }
  if (outcome.kind === "NOT_ACCEPTED") {
    return localNotice("notAccepted");
  }
  if (outcome.kind === "RECEIPT_UNAVAILABLE") {
    return localNotice("receiptUnavailable");
  }
  if (outcome.kind === "OUTCOME_UNKNOWN") {
    return localNotice("outcomeUnknown");
  }
  if (outcome.kind === "COMMITTED_UNANCHORED") {
    return localNotice("committedUnanchored");
  }
  return localNotice("incomplete");
};
/** The only messages with arguments that a notice without private facts may carry. */
const argumentsAboutReader: ReadonlySet<string> = new Set([
  // The field of the reader's own filter.
  diagnosticMessageKeys.CASE_DATE_RANGE,
  // What the reader's account lacks.
  diagnosticMessageKeys.HUMAN_ACCOUNT_REQUIRED,
  // How many of the reader's own inputs need a correction.
  diagnosticMessageKeys.INVALID_INPUT,
  // The roles that would have allowed the request.
  diagnosticMessageKeys.NOT_AUTHORIZED,
]);
/**
 * Lets a notice about the reader into state that no display lease covers. Null for a message whose
 * arguments nobody checked, so that a new or changed message of the server stays out.
 */
export const openNotice = (notice: Notice): OpenNotice | null => {
  switch (notice.kind) {
    case "human": {
      const { messageId, arguments: values } = notice.advice.message;
      return values.length === 0 || argumentsAboutReader.has(messageId)
        ? { ...notice, about: "REQUESTER" }
        : null;
    }
    case "humanIssues":
      return null;
    default:
      return notice;
  }
};
/**
 * Why access was refused. The server advises to ask for access only after Refusal.Access, whose
 * message names a role or the reader's own state (Refusals.action in ReplyPresentation.fs).
 */
export const accessNotice = (notice: Notice): OpenNotice =>
  (notice.kind === "human" && !recommendedActions[notice.advice.action].requestsAccess
    ? null
    : openNotice(notice)) ?? localNotice("resourceUnavailable");
export const isDisclosureRefused = (
  result: ApiResult<EndpointOutcome | AttachmentTransferFailureReply>,
): boolean => {
  if (result.kind === "hostFailure") {
    return (
      result.failure.code === "SESSION_REJECTED" || result.failure.code === "ANTIFORGERY_REJECTED"
    );
  }
  if (result.kind !== "outcome") {
    return false;
  }
  const { outcome } = result.value;
  if (outcome.kind !== "REJECTED" || !("rejection" in outcome)) {
    return false;
  }
  const { rejection } = outcome;
  if ("diagnostic" in rejection) {
    return (
      rejection.diagnostic.code === "RESOURCE_UNAVAILABLE" ||
      rejection.diagnostic.code === "NOT_AUTHORIZED"
    );
  }
  return "advice" in rejection
    ? recommendedActions[rejection.advice.action].requestsAccess
    : rejection.code === "RESOURCE_UNAVAILABLE";
};

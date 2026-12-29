import {
  recommendedActions,
  type Fault,
  type HostFailure,
  type HumanAdvice,
  type HumanInputIssue,
  type Screen,
} from "@contracts/client";
export type LocalNoticeReason =
  | "downloadFailed"
  | "responseTimeout"
  | "unreachable"
  | "incomplete"
  | "resourceUnavailable"
  | "invalidInput"
  | "invalidAmountFormat"
  | "cancelled"
  | "approvalMissed"
  | "definitionMismatch"
  | "invalidSession"
  | "missingCsrf"
  | "receiptUnavailable"
  | "reviewChanged"
  | "outcomeUnknown"
  | "committedUnanchored"
  | "outcomeCheckRequired"
  | "notAccepted"
  | "unresolved"
  | "recoveryUnavailable"
  | "recoveryCoordinationUnavailable"
  | "recoveryListingUnavailable"
  | "recoveryCleanupUnavailable";
type ClientNotice =
  | { kind: "client"; reason: "attachmentTooLarge"; actualBytes: number; maximumBytes: number }
  | {
      kind: "client";
      reason:
        | "attachmentChanged"
        | "attachmentUnreadable"
        | "attachmentPreparationFailed"
        | "attachmentSingleFile"
        | "attachmentPreviewFailed"
        | "attachmentPreviewEnded"
        | "sessionTerminationUnconfirmed";
    };

export type Notice =
  | ClientNotice
  | { readonly kind: "fault"; readonly fault: Fault }
  | { readonly kind: "human"; readonly advice: HumanAdvice; readonly about?: "REQUESTER" }
  | { readonly kind: "humanIssues"; readonly issues: ReadonlyArray<HumanInputIssue> }
  | { readonly kind: "local"; readonly reason: LocalNoticeReason }
  | { readonly kind: "diagnostic"; readonly diagnostic: HostFailure }
  | { readonly kind: "invalidHttp"; readonly status: number }
  | { readonly kind: "accepted"; readonly operationId: string };
/**
 * A notice without private facts. The server's own message may name them, so it is one only if it
 * is about the reader: their access or their question. Only `openNotice` in api/outcomes.ts says so.
 */
export type OpenNotice =
  | Exclude<Notice, { kind: "human" | "humanIssues" }>
  | (Extract<Notice, { kind: "human" }> & { readonly about: "REQUESTER" });
/** A pending outcome shows a screen from the server, so only the owners of replies may keep it. */
export type OutcomeNotice = Notice | { readonly kind: "pending"; readonly screen: Screen };
export const localNotice = (reason: LocalNoticeReason): OpenNotice => ({ kind: "local", reason });

export const offersNoticeReread = (notice: Notice): boolean => {
  switch (notice.kind) {
    case "human":
      return recommendedActions[notice.advice.action].offersReread;
    case "fault":
      return recommendedActions[notice.fault.action].offersReread;
    default:
      return true;
  }
};

import type { HostFailure, HumanAdvice, HumanInputIssue, Screen } from "@contracts/client";
export type LocalNoticeReason =
  | "downloadFailed"
  | "responseTimeout"
  | "unreachable"
  | "incomplete"
  | "resourceUnavailable"
  | "invalidInput"
  | "invalidAmountFormat"
  | "cancelled"
  | "definitionMismatch"
  | "invalidSession"
  | "missingCsrf"
  | "receiptUnavailable"
  | "outcomeUnknown"
  | "notAccepted"
  | "unresolved"
  | "recoveryUnavailable"
  | "recoveryCoordinationUnavailable"
  | "recoveryListingUnavailable"
  | "recoveryCleanupUnavailable";
export type Notice =
  | { readonly kind: "human"; readonly advice: HumanAdvice }
  | { readonly kind: "humanIssues"; readonly issues: ReadonlyArray<HumanInputIssue> }
  | { readonly kind: "pending"; readonly screen: Screen }
  | { readonly kind: "local"; readonly reason: LocalNoticeReason }
  | { readonly kind: "diagnostic"; readonly diagnostic: HostFailure }
  | { readonly kind: "invalidHttp"; readonly status: number }
  | { readonly kind: "accepted"; readonly operationId: string };
export const localNotice = (reason: LocalNoticeReason): Notice => ({ kind: "local", reason });

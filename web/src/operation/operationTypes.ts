import type { RecoveryAnswer } from "../recovery/recoveryLookup";
import type { ApiResult, EndpointOutcome, apiEndpoints } from "../api/service";
import type { OperationAffordance } from "./affordances";
import type { OwnerScope } from "../protocol/ownerScope";
import type { DateEntryPart, DateEntryDrafts } from "./dateEntryDraft";
import type {
  Screen,
  CaseGetRequest,
  CaseSelector,
  HumanReview,
  HumanRejection,
  OperationSubmission,
  HumanRejection_CONFLICT,
  OperationBinding,
} from "@contracts/client";
import type { OperationReceipt, CurrentCase, CaseDocument } from "../protocol/types";
import type { Notice, OutcomeNotice } from "../protocol/notices";
import type { OperationSelection } from "../protocol/operationCatalog";
import type { FormValues, FormValue } from "../protocol/forms";
import type { PreparedRequest } from "../protocol/preparedRequest";
import type { TaskSubmission } from "./taskForm";

import type { FieldErrors } from "./inputErrors";
import type { ClockReading } from "../hooks/displayLease";
export type EffectIdentity = {
  owner: OwnerScope;
  contextGeneration: number;
  id: string;
  credential: string;
  target: string;
};
export type LocalSource = {
  readonly reviewedSeeds?: FormValues;
  prepared: PreparedRequest<typeof apiEndpoints.operationExecute>;
  submittedRows: TaskSubmission["submittedRows"];
};
export type ConflictSource = LocalSource & {
  prepared: PreparedRequest<typeof apiEndpoints.operationExecute> & {
    input: Extract<OperationSubmission, { binding: { target: CaseSelector } }>;
  };
};
export type ConflictObservation = {
  readonly current: CaseDocument;
  readonly revision: number | null;
  readonly latestSeeds: FormValues | null;
};
export type RevisionConflictSnapshot = {
  readonly identity: EffectIdentity;
  readonly source: ConflictSource;
  readonly target: Extract<CaseSelector, { kind: "ID" }>;
  readonly minimumRevision: number;
  readonly erased: boolean;
  readonly diagnostic: HumanRejection_CONFLICT | null;
  readonly latest: ConflictObservation | null;
  /** Its last read was refused. */
  readonly refused: boolean;
};
export type OperationPhase =
  | {
      kind: "EDITING";
      exposed: LocalSource | null;
    }
  | {
      kind: "PREVIEWING";
      source: LocalSource;
      effect: EffectIdentity;
    }
  | {
      kind: "REVIEWING";
      source: LocalSource;
      reviewIdentity: EffectIdentity;
      confirmed: boolean;
    }
  | {
      kind: "PREPARING" | "SUBMITTING";
      source: LocalSource;
      effect: EffectIdentity;
      reviewIdentity: EffectIdentity | null;
    }
  | {
      kind: "UNRESOLVED";
      recoveryOnly: boolean;
      source: LocalSource;
      pending: { readonly kind: "EXECUTE" | "LOOKUP"; readonly identity: EffectIdentity } | null;
    }
  | {
      kind: "RECORDED";
      source: LocalSource;
    };
export type OperationEffect =
  | {
      kind: "READ_CONFLICT";
      identity: EffectIdentity;
      conflictId: string;
      source: ConflictSource;
      target: RevisionConflictSnapshot["target"];
      minimumRevision: number;
    }
  | { kind: "READ_CASE"; identity: EffectIdentity; caseId: string; reference: string }
  | {
      kind: "PREVIEW";
      identity: EffectIdentity;
      source: LocalSource;
    }
  | {
      kind: "EXECUTE";
      identity: EffectIdentity;
      source: LocalSource;
      /** Under the same ID, without an answer that says what became of it. */
      sentBefore: boolean;
    }
  | {
      kind: "CHECK_OPERATION";
      identity: EffectIdentity;
      answered?: RecoveryAnswer;
      source: LocalSource;
    }
  | {
      kind: "RECORDED";
      identity: EffectIdentity;
      operationId: string;
      receipt: "AVAILABLE" | "WITHHELD";
    }
  | {
      kind: "DISCLOSURE_REFUSED";
      identity: EffectIdentity;
    };
type OperationContext = Readonly<{
  generation: number;
  owner: OwnerScope | null;
  epoch: number;
  credential: string;
  target: string;
}>;
export type OperationDraft = {
  affordance: OperationAffordance | null;
  caseBasis: CurrentCase | null;
  /** The case and its revisions that the form was opened at. They outlast a refusal. */
  openedAt: Readonly<{ caseId: string; revision: number; workRevision: number }> | null;
  /** After a refusal, the names of the inputs that the form had. Null while it has its opening. */
  released: ReadonlyArray<string> | null;
  /** The entry no longer offers what the form was for. Only the reason is left of the form. */
  withdrawn: boolean;
  owner: OwnerScope | null;
  entry: OperationSelection;
  target: string;
  binding: OperationBinding;
  values: FormValues;
  dateEntries: DateEntryDrafts;
  baseline: FormValues;
  /** The inputs in which the person began to edit or compose. */
  entered: ReadonlySet<string>;
  generation: number;
  pendingDiscard: string | null;
};
export type OperationDelivery = {
  owner: OwnerScope | null;
  credential: string;
  phase: OperationPhase;
  notice: Extract<OutcomeNotice, { kind: "local" | "pending" | "accepted" }> | null;
};
type DisclosureRead =
  | { resource: typeof apiEndpoints.caseGet; identity: EffectIdentity; query: CaseGetRequest }
  | { resource: "conflict"; identity: EffectIdentity; query: ConflictSource };
/** When and under which mask an answer was asked for. The lease decides from it what is painted. */
export type AnswerCredential = Readonly<{ sent: ClockReading; display: number }>;
export type DisclosedReview = {
  identity: EffectIdentity;
  value: HumanReview;
  credential: AnswerCredential;
  /** Asked for no more: a later answer differed after the person had confirmed this one. */
  final: boolean;
};
/**
 * Private facts of this operation. A mask changes only what is painted. They leave this state with
 * a refusal, an erasure, another requester or the end of the task.
 */
export type DisclosedResource = {
  review: DisclosedReview | null;
  receipt: OperationReceipt | null;
  /** The oldest reply that the receipt or the conflict shows. */
  replied: AnswerCredential | null;
  context: OperationContext;
  caseObservation: CurrentCase | null;
  read: DisclosureRead | null;
  conflict: RevisionConflictSnapshot | null;
  refused: boolean;
  revision: number;
  /** Why the last read of the case or conflict failed. The next good one removes it. */
  readNotice: Notice | null;
  /** What the last command was refused for. A refresh of the case leaves it alone. */
  notice: Notice | null;
  fieldErrors: FieldErrors;
  rejection: HumanRejection | null;
};
/** One coordinator commits cross-lifetime transitions and its ephemeral effect outbox. */
export type OperationState = {
  draft: OperationDraft;
  delivery: OperationDelivery;
  disclosed: DisclosedResource;
  outbox: ReadonlyArray<OperationEffect>;
};
export type DirectAction =
  | {
      type: "DATE_ENTRY";
      path: string;
      canonical: string;
      parts: ReadonlyArray<DateEntryPart> | null;
      painted: boolean;
    }
  /** An input method starts to compose. Nothing may replace the value from then on. */
  | { type: "COMPOSE"; path: string; painted: boolean }
  | { type: "CLEAR_DATE_ENTRIES" }
  | { type: "GRANTED"; disclosureRevision: number; offered: OperationAffordance | undefined }
  | { type: "WITHDRAWN" }
  | {
      type: "READ_CONFLICT";
      identity: EffectIdentity;
      conflictId: string;
      erased?: true;
    }
  | {
      type: "CONFLICT_OBSERVED";
      identity: EffectIdentity;
      conflictId: string;
      value: ConflictObservation;
    }
  | {
      type: "CONFLICT_READ_FAILED";
      identity: EffectIdentity;
      conflictId: string;
      notice: Notice;
      refused: boolean;
    }
  | {
      type: "REVIEW_CONFLICT";
      identity: EffectIdentity;
      conflictId: string;
      generation: number;
      values: FormValues;
      source: LocalSource;
      painted: boolean;
    }
  | { type: "READ_CASE"; identity: EffectIdentity; caseId: string; reference: string }
  | { type: "CASE_REFRESHED"; identity: EffectIdentity; value: CurrentCase }
  | { type: "DISCLOSED"; identity: EffectIdentity; value: CurrentCase }
  | { type: "DISCLOSURE_READ_FAILED"; identity: EffectIdentity; notice: Notice; refused: boolean }
  | { type: "HANDOFF"; identity: EffectIdentity }
  | {
      type: "RESET";
      state: OperationState;
      abandon: boolean;
    }
  | {
      type: "EDIT";
      path: string;
      value: FormValue;
      /** Whether the page showed the private facts of the form when the person did this. */
      painted: boolean;
    }
  | {
      type: "EDIT_FIELDS";
      values: FormValues;
      omitted: ReadonlyArray<string>;
      painted: boolean;
    }
  | {
      type: "DISCARD";
      kind: string | null;
    }
  | {
      type: "PREVIEW";
      source: LocalSource;
      identity: EffectIdentity;
      generation: number;
      /** Whether the person could see the facts when they asked. Nothing starts otherwise. */
      painted: boolean;
    }
  | {
      type: "REVIEW_CHANGED_CASE";
      source: LocalSource;
      identity: EffectIdentity;
      generation: number;
      painted: boolean;
    }
  | {
      type: "REVIEW";
      review: HumanReview;
      identity: EffectIdentity;
    }
  | {
      type: "RECORD";
      receipt: OperationReceipt | null;
      identity: EffectIdentity;
    }
  | {
      type: "REFUSE";
      recoveryOnly?: boolean;
      rejection?: HumanRejection | undefined;
      localRows?: TaskSubmission["submittedRows"] | undefined;
      notice: Notice;
      target: string | null;
      uncertain: boolean;
      disclosure: boolean;
      identity?: EffectIdentity | undefined;
    }
  | {
      type: "CONTEXT";
      owner: OwnerScope | null;
      epoch: number;
      credential: string;
      target: string;
    }
  | {
      type: "ACCESS_REFUSED";
    }
  | {
      type: "RETURN";
    }
  | {
      type: "CONFIRM";
      value: boolean;
      painted: boolean;
    }
  | {
      type: "EXECUTE";
      identity: EffectIdentity;
      painted: boolean;
      /** The ID for a request that someone must approve before it is sent. */
      operationId: string;
    }
  | {
      type: "CHECK_OPERATION";
      identity: EffectIdentity;
      answered?: RecoveryAnswer;
    }
  | {
      type: "OPERATION_PENDING";
      identity: EffectIdentity;
      screen: Screen;
    }
  | {
      type: "RECORD_ABSENT";
      identity: EffectIdentity;
    }
  | {
      type: "EFFECT_STARTED";
      id: string;
    };
type RenewalAnswer = Extract<
  DirectAction,
  { type: "REVIEW" | "REFUSE" | "RECORD" | "CONFLICT_OBSERVED" | "CONFLICT_READ_FAILED" }
>;
/** What the server said about a reply on screen, and its own reply if it said nothing about it. */
export type Renewal = Readonly<{
  answer: RenewalAnswer;
  failure: ApiResult<EndpointOutcome> | null;
}>;
export type OperationAction =
  | DirectAction
  | {
      /** A reply to one of this operation's own requests. */
      type: "ANSWERED";
      answer: DirectAction;
      credential: AnswerCredential;
    }
  | {
      /** The review or conflict on screen was asked for again, without the person's doing. */
      type: "RENEWED";
      /** What was on screen then. The answer says nothing about what replaced it. */
      shown: EffectIdentity;
      answer: RenewalAnswer;
      credential: AnswerCredential;
    };
export const operationSource = (phase: OperationPhase): LocalSource | null =>
  phase.kind === "EDITING" ? phase.exposed : phase.source;

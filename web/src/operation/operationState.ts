import { entryReadOf } from "./entryControls";
import type { OperationBinding, Screen } from "@contracts/client";
import {
  deliveryBusy,
  deliveryEditable,
  sameRequest,
  deliveryCompleting,
  invalidateDelivery,
  deliveryStatus,
} from "./operationDelivery";
import {
  ownsDisclosure,
  admitCase,
  dropFacts,
  grant,
  noFeedback,
  caseChanged,
  conflictReviewBasis,
  beginCaseRead,
  beginConflictRead,
  observeCase,
  observeConflict,
} from "./operationDisclosure";
import { sameOwnerScope } from "../protocol/ownerScope";
import {
  editDraft,
  editDraftFields,
  captureDraftDate,
  clearDraftDates,
  beginEntry,
  carriedEntries,
  reopenedDraft,
  revisionsOf,
  withdrawnDraft,
  withoutOpening,
  isPrivateInput,
} from "./operationDraft";
import {
  conflictFromCaseChange,
  conflictFromRefusal,
  matchesConflictReview,
  sameCaseAction,
} from "./operationConflict";
import { operationEntry } from "../protocol/operationCatalog";
import { operationTask, taskForAct } from "../protocol/taskCatalog";
import { prepareRequest } from "../protocol/preparedRequest";
import { inputErrors } from "./inputErrors";
import { allActions, type OperationAffordance } from "./affordances";
import type { CurrentCase } from "../protocol/types";
import { oldestReading } from "../hooks/displayLease";
import { reviewUnderId, sameObservation, sameReview } from "./reviewComparison";
import {
  operationSource,
  type EffectIdentity,
  type OperationDraft,
  type OperationPhase,
  type OperationEffect,
  type OperationState,
  type RevisionConflictSnapshot,
  type DirectAction,
  type OperationAction,
  type AnswerCredential,
} from "./operationTypes";
export type { EffectIdentity, OperationState, OperationAction } from "./operationTypes";
const operationBusy = (state: OperationState) => deliveryBusy(state.delivery);
const canEdit = (state: OperationState) => deliveryEditable(state.delivery);
const current = (state: OperationState, identity: EffectIdentity): boolean =>
  sameOwnerScope(state.delivery.owner, identity.owner) && ownsDisclosure(state.disclosed, identity);
const sameEffect = sameRequest;
const completing = (state: OperationState, identity: EffectIdentity) =>
  deliveryCompleting(state.delivery, identity, current(state, identity));
const append = (state: OperationState, effect: OperationEffect): OperationState => ({
  ...state,
  outbox: [...state.outbox, effect],
});
const localSource = operationSource;
const uncertain = (phase: OperationPhase): boolean => phase.kind === "UNRESOLVED";
const authored = (state: OperationState, draft: OperationState["draft"]): OperationState => {
  if (draft === state.draft) {
    return state;
  }
  if (draft.generation === state.draft.generation) {
    return { ...state, draft };
  }
  return {
    ...state,
    draft,
    delivery: { ...state.delivery, phase: { kind: "EDITING", exposed: null } },
    disclosed: {
      ...state.disclosed,
      review: null,
      readNotice: null,
      ...noFeedback,
    },
  };
};
/** A refusal takes away what the case said, and with it a review made from it. */
const refuseAccess = (state: OperationState): OperationState => ({
  ...state,
  outbox: state.outbox.filter(({ kind }) => kind === "RECORDED"),
  draft: withoutOpening(state.draft),
  delivery: invalidateDelivery(state.delivery),
  disclosed: { ...dropFacts(state.disclosed), refused: true },
});
/** The same control in a fresh answer about the case. Never another action, nor another entry's. */
const reopenedInCase = (state: OperationState, value: CurrentCase): OperationDraft => {
  const { draft } = state;
  const { kind: task } = draft.entry;
  const offered = allActions(value).find(
    (action): action is OperationAffordance =>
      action.blocked === null && sameCaseAction({ task, binding: draft.binding }, action),
  );
  return offered === undefined &&
    draft.released !== null &&
    canEdit(state) &&
    entryReadOf(draft.binding) === null
    ? withdrawnDraft(draft)
    : reopenedDraft(draft, offered, value);
};
const preview = (
  state: OperationState,
  action: Extract<
    OperationAction,
    {
      type: "PREVIEW";
    }
  >,
): OperationState => {
  if (
    !action.painted ||
    !canEdit(state) ||
    state.disclosed.refused ||
    state.disclosed.conflict !== null ||
    !current(state, action.identity) ||
    state.draft.generation !== action.generation ||
    state.disclosed.read !== null
  ) {
    return state;
  }
  const { source } = action;
  return append(
    {
      ...state,
      delivery: {
        ...state.delivery,
        notice: null,
        phase: {
          kind: "PREVIEWING",
          source,
          effect: action.identity,
        },
      },
      disclosed: {
        ...state.disclosed,
        readNotice: null,
        ...noFeedback,
      },
    },
    {
      kind: "PREVIEW",
      identity: action.identity,
      source,
    },
  );
};
const reviewedForExecution = (state: OperationState): boolean => {
  const { phase } = state.delivery;
  return (
    phase.kind === "REVIEWING" &&
    phase.confirmed &&
    state.disclosed.review !== null &&
    sameEffect(phase.reviewIdentity, state.disclosed.review.identity) &&
    !state.disclosed.refused
  );
};
/**
 * An approval may take most of an ID's life, and the review may have used some. Nothing was sent under
 * the reviewed ID, so a new one leaves all of its life for the approval.
 */
const underNewId = (state: OperationState, operationId: string): OperationState => {
  const { phase } = state.delivery;
  const { review } = state.disclosed;
  if (phase.kind !== "REVIEWING" || review === null) {
    return state;
  }
  const { source } = phase;
  const { endpoint, input } = source.prepared;
  if (!operationTask(input.task).requiresApproval) {
    return state;
  }
  const prepared = prepareRequest(endpoint, { ...input, operationId });
  // The review names the request, and its renewal while the person approves names the new one.
  const value = reviewUnderId(review.value, input.operationId, operationId);
  return {
    ...state,
    delivery: { ...state.delivery, phase: { ...phase, source: { ...source, prepared } } },
    disclosed: { ...state.disclosed, review: { ...review, value } },
  };
};
const execute = (
  shown: OperationState,
  { identity, painted, operationId }: Extract<OperationAction, { type: "EXECUTE" }>,
): OperationState => {
  if (!current(shown, identity)) {
    return shown;
  }
  // Trying an unresolved command again confirms nothing new and shows no fact.
  const reviewed = painted && reviewedForExecution(shown);
  const before = shown.delivery.phase;
  if (operationBusy(shown) || (before.kind === "UNRESOLVED" ? before.recoveryOnly : !reviewed)) {
    return shown;
  }
  const state = underNewId(shown, operationId);
  const { phase } = state.delivery;
  const source = operationSource(phase);
  if (source === null) {
    return shown;
  }
  return append(
    {
      ...state,
      delivery: {
        ...state.delivery,
        notice: null,
        phase:
          phase.kind === "UNRESOLVED"
            ? {
                ...phase,
                pending: {
                  kind: "EXECUTE",
                  identity,
                },
              }
            : {
                kind: "PREPARING",
                source,
                effect: identity,
                reviewIdentity: phase.kind === "REVIEWING" ? phase.reviewIdentity : null,
              },
      },
      disclosed: {
        ...state.disclosed,
        notice: null,
      },
    },
    {
      kind: "EXECUTE",
      identity,
      source,
      sentBefore: phase.kind === "UNRESOLVED",
    },
  );
};
const acquireConflict = (
  state: OperationState,
  snapshot: RevisionConflictSnapshot,
  identity: EffectIdentity,
) =>
  append(
    { ...state, disclosed: beginConflictRead(state.disclosed, identity, snapshot) },
    {
      kind: "READ_CONFLICT",
      identity,
      conflictId: snapshot.identity.id,
      source: snapshot.source,
      target: snapshot.target,
      minimumRevision: snapshot.minimumRevision,
    },
  );
const readConflict = (
  state: OperationState,
  action: Extract<
    OperationAction,
    {
      type: "READ_CONFLICT";
    }
  >,
) => {
  const snapshot = state.disclosed.conflict;
  if (
    snapshot === null ||
    snapshot.identity.id !== action.conflictId ||
    !current(state, action.identity) ||
    operationBusy(state) ||
    uncertain(state.delivery.phase) ||
    (state.disclosed.read !== null && action.erased !== true)
  ) {
    return state;
  }
  return acquireConflict(
    state,
    action.erased === true ? { ...snapshot, erased: true } : snapshot,
    action.identity,
  );
};
const reviewChangedCase = (
  state: OperationState,
  action: Extract<OperationAction, { type: "REVIEW_CHANGED_CASE" }>,
): OperationState => {
  const observed = state.disclosed.caseObservation;
  if (
    observed === null ||
    !caseChanged(state.draft.openedAt, observed) ||
    !canEdit(state) ||
    !current(state, action.identity) ||
    state.draft.generation !== action.generation ||
    !action.painted ||
    state.disclosed.refused ||
    state.disclosed.conflict !== null ||
    state.disclosed.read !== null
  ) {
    return state;
  }
  const snapshot = conflictFromCaseChange(action.source, action.identity, observed.subject.caseId);
  return snapshot === null ? state : acquireConflict(state, snapshot, action.identity);
};
/** Tells the page that access was refused, so that nothing else goes on with what it had. */
const reportRefusal = (state: OperationState, identity: EffectIdentity): OperationState =>
  append(state, { kind: "DISCLOSURE_REFUSED", identity });

const conflictObservation = (
  state: OperationState,
  action: Extract<OperationAction, { type: "CONFLICT_OBSERVED" | "CONFLICT_READ_FAILED" }>,
): OperationState => {
  if (!current(state, action.identity)) {
    return state;
  }
  const disclosed = observeConflict(state.disclosed, action);
  if (disclosed === state.disclosed) {
    return state;
  }
  const next = { ...state, disclosed };
  if (action.type !== "CONFLICT_READ_FAILED" || !action.refused) {
    return next;
  }
  const released = { ...next, draft: withoutOpening(state.draft) };
  // The conflict is read again with each answer about its case. Refused again, it takes nothing away.
  return state.disclosed.conflict?.refused === true
    ? released
    : reportRefusal(released, action.identity);
};
/** The comparison on screen goes on with the case as it is now. */
const conflictRenewed = (state: OperationState, { shown, answer }: Renewed): OperationState => {
  const { conflict, read, notice } = state.disclosed;
  if (
    (answer.type !== "CONFLICT_OBSERVED" && answer.type !== "CONFLICT_READ_FAILED") ||
    conflict === null ||
    conflict.identity.id !== shown.id ||
    // What the person asked for since then answers more than this does.
    read !== null ||
    (answer.type === "CONFLICT_READ_FAILED" && !answer.refused)
  ) {
    return state;
  }
  if (answer.type === "CONFLICT_OBSERVED" && sameObservation(conflict.latest, answer.value)) {
    return { ...state };
  }
  const renewed = conflictObservation(
    {
      ...state,
      disclosed: {
        ...state.disclosed,
        read: { resource: "conflict", identity: answer.identity, query: conflict.source },
      },
    },
    answer,
  );
  return answer.type === "CONFLICT_OBSERVED"
    ? { ...renewed, disclosed: { ...renewed.disclosed, notice } }
    : renewed;
};
const caseRefreshed = (
  state: OperationState,
  action: Extract<OperationAction, { type: "CASE_REFRESHED" }>,
): OperationState => {
  if (
    !current(state, action.identity) ||
    state.draft.openedAt?.caseId !== action.value.subject.caseId ||
    state.disclosed.caseObservation === action.value ||
    state.disclosed.read !== null
  ) {
    return state;
  }
  const { conflict } = state.disclosed;
  if (conflict !== null) {
    return conflict.latest === null && !operationBusy(state) && !uncertain(state.delivery.phase)
      ? acquireConflict(
          {
            ...state,
            draft: reopenedInCase(state, action.value),
            disclosed: grant(state.disclosed),
          },
          conflict,
          action.identity,
        )
      : state;
  }
  return {
    ...state,
    draft: reopenedInCase(state, action.value),
    disclosed: admitCase(state.disclosed, action.value),
  };
};
const reviewLatest = (
  state: OperationState,
  action: Extract<
    OperationAction,
    {
      type: "REVIEW_CONFLICT";
    }
  >,
): OperationState => {
  const snapshot = state.disclosed.conflict;
  const basis = snapshot === null ? null : conflictReviewBasis(snapshot);
  if (
    snapshot === null ||
    basis === null ||
    !action.painted ||
    snapshot.identity.id !== action.conflictId ||
    !canEdit(state) ||
    !current(state, action.identity) ||
    state.draft.generation !== action.generation ||
    state.disclosed.read !== null ||
    state.disclosed.refused
  ) {
    return state;
  }
  if (
    !matchesConflictReview(
      snapshot.source.prepared.input,
      action.source.prepared.input,
      snapshot.target,
      basis.revision,
    )
  ) {
    return state;
  }
  const { source } = action;
  return append(
    {
      ...state,
      draft: {
        ...state.draft,
        values: action.values,
        binding: action.source.prepared.input.binding,
        caseBasis: basis.current,
        openedAt: { ...revisionsOf(basis.current), revision: basis.revision },
        released: null,
        generation: state.draft.generation + 1,
      },
      disclosed: {
        ...state.disclosed,
        conflict: null,
        readNotice: null,
        ...noFeedback,
      },
      delivery: {
        ...state.delivery,
        phase: {
          kind: "PREVIEWING",
          source,
          effect: action.identity,
        },
      },
    },
    {
      kind: "PREVIEW",
      source,
      identity: action.identity,
    },
  );
};
type RefuseAction = Extract<
  OperationAction,
  {
    type: "REFUSE";
  }
>;
const refusedPhase = (
  retainUncertainty: boolean,
  recoveryOnly: boolean,
  source: ReturnType<typeof operationSource>,
): OperationPhase =>
  retainUncertainty && source !== null
    ? {
        kind: "UNRESOLVED",
        recoveryOnly,
        source,
        pending: null,
      }
    : {
        kind: "EDITING",
        exposed: source,
      };
const canPublishRefusal = (state: OperationState, action: RefuseAction) =>
  action.identity === undefined || (current(state, action.identity) && !state.disclosed.refused);
const refusalFeedback = (
  state: OperationState,
  action: RefuseAction,
  source: ReturnType<typeof operationSource>,
) => ({
  notice: deliveryStatus(action.notice) === null ? action.notice : null,
  fieldErrors: inputErrors(
    action.rejection,
    taskForAct(state.draft.entry.subject, state.draft.entry.kind),
    action.localRows ?? source?.submittedRows ?? {},
    action.target,
    action.notice,
  ),
  rejection: action.rejection ?? null,
});
const refusalDisclosure = (
  state: OperationState,
  action: RefuseAction,
  source: ReturnType<typeof operationSource>,
  sticky: boolean,
) => {
  if (!canPublishRefusal(state, action)) {
    return { readNotice: null, ...noFeedback, conflict: null };
  }
  const conflict = conflictFromRefusal(
    action,
    source,
    operationEntry(state.draft.entry),
    sticky,
    state.disclosed.caseObservation?.subject.caseId,
  );
  return {
    readNotice: null,
    ...refusalFeedback(state, action, source),
    conflict: conflict ?? state.disclosed.conflict,
  };
};
const recoveryOnlyAfterRefusal = (phase: OperationPhase, action: RefuseAction) =>
  action.recoveryOnly === true || (phase.kind === "UNRESOLVED" && phase.recoveryOnly);

/** The refusal of a request that belongs to another requester or form says nothing about this page. */
const reportOwnRefusal = (state: OperationState, asked: EffectIdentity | undefined) =>
  asked !== undefined && current(state, asked) ? reportRefusal(state, asked) : state;
const refuse = (
  state: OperationState,
  action: RefuseAction,
  asked = action.identity,
): OperationState => {
  if (action.identity !== undefined && !completing(state, action.identity)) {
    return state;
  }
  const source = operationSource(state.delivery.phase);
  const { phase } = state.delivery;
  const sticky = uncertain(phase) || action.uncertain;
  const recoveryOnly = recoveryOnlyAfterRefusal(phase, action);
  const next: OperationState = {
    ...state,
    draft: action.disclosure ? withoutOpening(state.draft) : state.draft,
    delivery: {
      ...state.delivery,
      phase: refusedPhase(sticky, recoveryOnly, source),
      notice: deliveryStatus(action.notice),
    },
    disclosed: {
      ...(action.disclosure ? dropFacts(state.disclosed) : state.disclosed),
      ...refusalDisclosure(state, action, source, sticky),
      refused: state.disclosed.refused || action.disclosure,
    },
  };
  if (next.disclosed.conflict !== null && next.disclosed.conflict !== state.disclosed.conflict) {
    return readConflict(next, {
      type: "READ_CONFLICT",
      identity: next.disclosed.conflict.identity,
      conflictId: next.disclosed.conflict.identity.id,
    });
  }
  return action.disclosure ? reportOwnRefusal(next, asked) : next;
};
const record = (
  state: OperationState,
  action: Extract<
    OperationAction,
    {
      type: "RECORD";
    }
  >,
): OperationState => {
  if (state.delivery.phase.kind === "PREPARING" || !completing(state, action.identity)) {
    return state;
  }
  const source = operationSource(state.delivery.phase);
  if (source === null) {
    return state;
  }
  const verified = current(state, action.identity);
  const publish = verified && !state.disclosed.refused;
  const receipt = publish ? action.receipt : null;
  const withheld = receipt === null;
  const accepted: OperationState = {
    ...state,
    delivery: {
      ...state.delivery,
      notice: verified && withheld ? { kind: "local", reason: "receiptUnavailable" } : null,
      phase: {
        kind: "RECORDED",
        source,
      },
    },
    draft: {
      ...state.draft,
      pendingDiscard: null,
      dateEntries: {},
    },
    disclosed: {
      ...state.disclosed,
      readNotice: null,
      notice: null,
      receipt,
    },
  };
  return verified
    ? append(accepted, {
        kind: "RECORDED",
        identity: action.identity,
        operationId: source.prepared.input.operationId,
        receipt: withheld ? "WITHHELD" : "AVAILABLE",
      })
    : accepted;
};
type ReviewAnswer = Extract<OperationAction, { type: "REVIEW" }>;
const reviewed = (
  state: OperationState,
  action: ReviewAnswer,
  credential: AnswerCredential,
): OperationState => {
  const { phase } = state.delivery;
  if (!completing(state, action.identity) || phase.kind !== "PREVIEWING") {
    return state;
  }
  return {
    ...state,
    delivery: {
      ...state.delivery,
      phase: {
        kind: "REVIEWING",
        source: phase.source,
        reviewIdentity: action.identity,
        confirmed: false,
      },
    },
    disclosed: {
      ...state.disclosed,
      review: { identity: action.identity, value: action.review, credential, final: false },
      refused: false,
    },
  };
};
type Renewed = Extract<OperationAction, { type: "RENEWED" }>;
/** A renewed review stays only if every fact it shows is unchanged. */
const reviewRenewed = (
  state: OperationState,
  { shown, answer, credential }: Renewed,
): OperationState => {
  const { review } = state.disclosed;
  if (review === null || !sameEffect(review.identity, shown)) {
    return state;
  }
  if (answer.type === "REVIEW" && sameReview(review.value, answer.review)) {
    return { ...state, disclosed: { ...state.disclosed, review: { ...review, credential } } };
  }
  const { phase } = state.delivery;
  const answered =
    answer.type === "REVIEW" ||
    (answer.type === "REFUSE" && (answer.rejection !== undefined || answer.disclosure));
  // Without an answer about the review, this one stands until its deadline.
  if (!answered) {
    return state;
  }
  // What the person confirmed is already on its way, so only its own reply counts. The review stands
  // until its deadline as well, and asking for it again would only bring the same difference.
  if (phase.kind !== "REVIEWING") {
    return { ...state, disclosed: { ...state.disclosed, review: { ...review, final: true } } };
  }
  const editing: OperationState = {
    ...state,
    disclosed: { ...state.disclosed, review: null },
    delivery: { ...state.delivery, phase: { kind: "EDITING", exposed: phase.source } },
  };
  return answer.type === "REFUSE"
    ? refuse(editing, { ...answer, identity: undefined }, answer.identity)
    : {
        ...editing,
        disclosed: { ...editing.disclosed, notice: { kind: "local", reason: "reviewChanged" } },
      };
};
const contextChanged = (
  state: OperationState,
  action: Extract<
    OperationAction,
    {
      type: "CONTEXT";
    }
  >,
): OperationState => {
  const { context } = state.disclosed;
  const sameTask =
    context.credential === action.credential &&
    context.target === action.target &&
    context.epoch === action.epoch;
  // A mask also hides who the requester is. That changes nothing here.
  if (sameTask && (action.owner === null || sameOwnerScope(context.owner, action.owner))) {
    return state;
  }
  const firstOwner = sameTask && context.owner === null;
  const next = firstOwner
    ? state
    : {
        ...state,
        outbox: [],
        draft: withoutOpening(state.draft),
        delivery: invalidateDelivery(state.delivery),
        // Not even the first requester sees anything again before a new answer grants it.
        disclosed: { ...dropFacts(state.disclosed), conflict: null, refused: true },
      };
  return {
    ...next,
    draft: { ...next.draft, owner: state.draft.owner ?? action.owner },
    delivery: {
      ...next.delivery,
      owner: state.delivery.owner ?? action.owner,
      credential: state.delivery.owner === null ? action.credential : state.delivery.credential,
    },
    disclosed: {
      ...next.disclosed,
      context: {
        owner: action.owner,
        generation: context.generation + (firstOwner ? 0 : 1),
        epoch: action.epoch,
        credential: action.credential,
        target: action.target,
      },
    },
  };
};
const returned = (state: OperationState): OperationState =>
  canEdit(state)
    ? {
        ...state,
        delivery: {
          ...state.delivery,
          phase: {
            kind: "EDITING",
            exposed: localSource(state.delivery.phase),
          },
        },
      }
    : state;
const confirmed = (
  state: OperationState,
  { value, painted }: Extract<OperationAction, { type: "CONFIRM" }>,
): OperationState =>
  painted && state.delivery.phase.kind === "REVIEWING" && !state.disclosed.refused
    ? {
        ...state,
        delivery: {
          ...state.delivery,
          phase: {
            ...state.delivery.phase,
            confirmed: value,
          },
        },
      }
    : state;
/** What a form that starts again after a refusal still waits for, unless it brings its control. */
const releasedInputs = (from: OperationDraft, to: OperationDraft): OperationDraft["released"] => {
  if (to.affordance !== null) {
    return null;
  }
  return from.entry.kind === to.entry.kind ? from.released : Object.keys(to.values);
};
/** A form that starts again after a refusal still belongs to the case that it was opened in. */
const releasedStart = (
  from: OperationDraft,
  to: OperationDraft,
): Partial<Pick<OperationDraft, "openedAt" | "released">> =>
  from.released === null || to.openedAt !== null || from.target !== to.target
    ? {}
    : { openedAt: from.openedAt, released: releasedInputs(from, to) };
const reset = (
  state: OperationState,
  action: Extract<
    OperationAction,
    {
      type: "RESET";
    }
  >,
): OperationState =>
  operationBusy(state) || (uncertain(state.delivery.phase) && !action.abandon)
    ? state
    : {
        ...action.state,
        delivery: {
          ...action.state.delivery,
          owner: state.delivery.owner ?? action.state.delivery.owner,
          credential:
            state.delivery.owner === null
              ? action.state.delivery.credential
              : state.delivery.credential,
        },
        draft: {
          ...action.state.draft,
          ...releasedStart(state.draft, action.state.draft),
          owner: state.draft.owner ?? action.state.draft.owner,
          dateEntries: {},
          entered: carriedEntries(state.draft, action.state.draft),
        },
        disclosed: {
          ...action.state.disclosed,
          revision: state.disclosed.revision + 1,
          refused: state.disclosed.refused || action.state.disclosed.refused,
          context: state.disclosed.context,
        },
      };
const checkingStatus = (
  state: OperationState,
  { identity, answered: known }: Extract<OperationAction, { type: "CHECK_OPERATION" }>,
): OperationState =>
  state.delivery.phase.kind === "UNRESOLVED" && !operationBusy(state) && current(state, identity)
    ? append(
        {
          ...state,
          delivery: {
            ...state.delivery,
            phase: {
              ...state.delivery.phase,
              pending: {
                kind: "LOOKUP",
                identity,
              },
            },
          },
        },
        {
          kind: "CHECK_OPERATION",
          identity,
          ...(known === undefined ? {} : { answered: known }),
          source: state.delivery.phase.source,
        },
      )
    : state;
const notAccepted = (
  state: OperationState,
  action: Extract<
    OperationAction,
    {
      type: "RECORD_ABSENT";
    }
  >,
): OperationState =>
  completing(state, action.identity)
    ? {
        ...state,
        delivery: {
          ...state.delivery,
          phase: { kind: "EDITING", exposed: null },
          notice: { kind: "local", reason: "notAccepted" },
        },
      }
    : state;
const stillUnresolved = (
  state: OperationState,
  identity: EffectIdentity,
  screen: Screen,
): OperationState =>
  completing(state, identity) && state.delivery.phase.kind === "UNRESOLVED"
    ? {
        ...state,
        delivery: {
          ...state.delivery,
          phase: {
            ...state.delivery.phase,
            pending: null,
          },
          notice: { kind: "pending", screen },
        },
      }
    : state;
const readCurrent = (
  state: OperationState,
  action: Extract<
    OperationAction,
    {
      type: "READ_CASE";
    }
  >,
): OperationState =>
  current(state, action.identity) && !operationBusy(state) && state.disclosed.read === null
    ? append(
        {
          ...state,
          disclosed: beginCaseRead(state.disclosed, action.identity, action.caseId),
        },
        {
          kind: "READ_CASE",
          identity: action.identity,
          caseId: action.caseId,
          reference: action.reference,
        },
      )
    : state;
const disclosed = (
  state: OperationState,
  action: Extract<OperationAction, { type: "DISCLOSED" | "DISCLOSURE_READ_FAILED" }>,
): OperationState => {
  if (!current(state, action.identity)) {
    return state;
  }
  const resource = observeCase(state.disclosed, action);
  if (resource === state.disclosed) {
    return state;
  }
  if (action.type === "DISCLOSURE_READ_FAILED" && action.refused) {
    return reportRefusal(
      { ...state, draft: withoutOpening(state.draft), disclosed: resource },
      action.identity,
    );
  }
  const { caseObservation } = resource;
  return {
    ...state,
    draft:
      caseObservation === null || resource.refused
        ? state.draft
        : reopenedInCase(state, caseObservation),
    disclosed: resource,
  };
};
type NavigationAction = Exclude<
  OperationAction,
  {
    type:
      | "EDIT"
      | "COMPOSE"
      | "DATE_ENTRY"
      | "CLEAR_DATE_ENTRIES"
      | "EDIT_FIELDS"
      | "ACCESS_REFUSED"
      | "READ_CASE"
      | "GRANTED"
      | "WITHDRAWN"
      | "DISCLOSED"
      | "DISCLOSURE_READ_FAILED"
      | "READ_CONFLICT"
      | "CONFLICT_OBSERVED"
      | "CONFLICT_READ_FAILED"
      | "REVIEW_CONFLICT"
      | "PREVIEW"
      | "REVIEW_CHANGED_CASE"
      | "CASE_REFRESHED"
      | "EXECUTE"
      | "REFUSE"
      | "RECORD"
      | "REVIEW"
      | "ANSWERED"
      | "RENEWED"
      | "HANDOFF"
      | "OPERATION_PENDING";
  }
>;
/** Whether the page still shows what it had before this operation was refused. */
const refusalUnreported = ({ outbox }: OperationState): boolean =>
  outbox.some(({ kind }) => kind === "DISCLOSURE_REFUSED");
const effectStarted = (state: OperationState, id: string): OperationState => {
  const next = { ...state, outbox: state.outbox.filter(({ identity }) => identity.id !== id) };
  // The page drops its answers now. A control from one of them, offered meanwhile, comes too late.
  return refusalUnreported(state) && !refusalUnreported(next)
    ? { ...next, disclosed: { ...next.disclosed, revision: next.disclosed.revision + 1 } }
    : next;
};
const navigation = (state: OperationState, action: NavigationAction): OperationState => {
  switch (action.type) {
    case "CONTEXT":
      return contextChanged(state, action);
    case "RETURN":
      return returned(state);
    case "CONFIRM":
      return confirmed(state, action);
    case "DISCARD":
      return operationBusy(state)
        ? state
        : {
            ...state,
            draft: {
              ...state.draft,
              pendingDiscard: action.kind,
            },
          };
    case "RESET":
      return reset(state, action);
    case "CHECK_OPERATION":
      return checkingStatus(state, action);
    case "RECORD_ABSENT":
      return notAccepted(state, action);
    case "EFFECT_STARTED":
      return effectStarted(state, action.id);
  }
};
const handoff = (state: OperationState, identity: EffectIdentity): OperationState =>
  completing(state, identity) && state.delivery.phase.kind === "PREPARING"
    ? {
        ...state,
        delivery: {
          ...state.delivery,
          phase: {
            ...state.delivery.phase,
            kind: "SUBMITTING",
          },
        },
      }
    : state;
type DisclosureAction = Extract<
  OperationAction,
  {
    type:
      | "ACCESS_REFUSED"
      | "READ_CASE"
      | "GRANTED"
      | "WITHDRAWN"
      | "DISCLOSED"
      | "DISCLOSURE_READ_FAILED";
  }
>;
const isDisclosureAction = (action: DirectAction): action is DisclosureAction =>
  action.type === "ACCESS_REFUSED" ||
  action.type === "READ_CASE" ||
  action.type === "GRANTED" ||
  action.type === "WITHDRAWN" ||
  action.type === "DISCLOSED" ||
  action.type === "DISCLOSURE_READ_FAILED";
const offersSameAccount = (
  binding: OperationBinding,
  offered: OperationAffordance | undefined,
): boolean =>
  !("actorId" in binding) ||
  (offered !== undefined &&
    "actorId" in offered.binding &&
    offered.binding.actorId === binding.actorId);
const awaitsOffer = ({ released }: OperationDraft, offered: OperationAffordance | undefined) =>
  released !== null && offered !== undefined;
const disclosureTransition = (state: OperationState, action: DisclosureAction): OperationState => {
  if (action.type === "ACCESS_REFUSED") {
    return refuseAccess(state);
  }
  if (action.type === "GRANTED") {
    // A refusal that came after the answer keeps its word. The form of an account goes on only with
    // a control for that same account.
    return state.disclosed.revision === action.disclosureRevision &&
      !refusalUnreported(state) &&
      (state.disclosed.refused || awaitsOffer(state.draft, action.offered)) &&
      offersSameAccount(state.draft.binding, action.offered)
      ? {
          ...state,
          draft: reopenedDraft(state.draft, action.offered, state.disclosed.caseObservation),
          disclosed: grant(state.disclosed),
        }
      : state;
  }
  if (action.type === "WITHDRAWN") {
    return !state.draft.withdrawn && canEdit(state)
      ? { ...state, draft: withdrawnDraft(state.draft) }
      : state;
  }
  return action.type === "READ_CASE" ? readCurrent(state, action) : disclosed(state, action);
};
type ConflictAction = Extract<
  OperationAction,
  {
    type:
      | "READ_CONFLICT"
      | "CONFLICT_OBSERVED"
      | "CONFLICT_READ_FAILED"
      | "REVIEW_CONFLICT"
      | "CASE_REFRESHED"
      | "REVIEW_CHANGED_CASE";
  }
>;
const isConflictAction = (action: DirectAction): action is ConflictAction =>
  [
    "READ_CONFLICT",
    "CONFLICT_OBSERVED",
    "CONFLICT_READ_FAILED",
    "REVIEW_CONFLICT",
    "CASE_REFRESHED",
    "REVIEW_CHANGED_CASE",
  ].includes(action.type);
const conflictTransition = (state: OperationState, action: ConflictAction): OperationState => {
  switch (action.type) {
    case "READ_CONFLICT":
      return readConflict(state, action);
    case "CONFLICT_OBSERVED":
    case "CONFLICT_READ_FAILED":
      return conflictObservation(state, action);
    case "REVIEW_CONFLICT":
      return reviewLatest(state, action);
    case "CASE_REFRESHED":
      return caseRefreshed(state, action);
    case "REVIEW_CHANGED_CASE":
      return reviewChangedCase(state, action);
  }
};
type FormEntryAction = Extract<
  OperationAction,
  { type: "EDIT" | "EDIT_FIELDS" | "DATE_ENTRY" | "COMPOSE" | "CLEAR_DATE_ENTRIES" }
>;
const isFormEntryAction = (action: DirectAction): action is FormEntryAction =>
  ["EDIT", "EDIT_FIELDS", "DATE_ENTRY", "COMPOSE", "CLEAR_DATE_ENTRIES"].includes(action.type);
/** While its facts are hidden, an input that the person did not touch shows no value to change. */
const changesHidden = (
  draft: OperationState["draft"],
  action: Exclude<FormEntryAction, { type: "CLEAR_DATE_ENTRIES" }>,
) => {
  if (action.painted) {
    return false;
  }
  const inputs =
    action.type === "EDIT_FIELDS"
      ? [...Object.keys(action.values), ...action.omitted]
      : [action.path];
  return inputs.some((input) => isPrivateInput(draft, input));
};
const formEntryTransition = (state: OperationState, action: FormEntryAction): OperationState => {
  if (action.type === "CLEAR_DATE_ENTRIES") {
    return authored(state, clearDraftDates(state.draft));
  }
  if (!canEdit(state) || changesHidden(state.draft, action)) {
    return state;
  }
  if (action.type === "COMPOSE") {
    return { ...state, draft: beginEntry(state.draft, action.path) };
  }
  if (action.type === "DATE_ENTRY") {
    const value = state.draft.values[action.path];
    const canonical = typeof value === "string" ? value : "";
    if (state.disclosed.refused || canonical !== action.canonical) {
      return state;
    }
    return authored(state, captureDraftDate(state.draft, action));
  }
  return authored(
    state,
    action.type === "EDIT" ? editDraft(state.draft, action) : editDraftFields(state.draft, action),
  );
};
/** Reads publish only within their current context; dispatched delivery settles its original effect identity. */
const transition = (state: OperationState, action: DirectAction): OperationState => {
  if (isFormEntryAction(action)) {
    return formEntryTransition(state, action);
  }
  if (isConflictAction(action)) {
    return conflictTransition(state, action);
  }
  if (isDisclosureAction(action)) {
    return disclosureTransition(state, action);
  }
  switch (action.type) {
    case "PREVIEW":
      return preview(state, action);
    case "EXECUTE":
      return execute(state, action);
    case "HANDOFF":
      return handoff(state, action.identity);
    case "REFUSE":
      return refuse(state, action);
    case "RECORD":
      return record(state, action);
    case "OPERATION_PENDING":
      return stillUnresolved(state, action.identity, action.screen);
    case "REVIEW":
      return state;
    default:
      return navigation(state, action);
  }
};
/** The receipt and the conflict show replies that only asking again can renew. */
const showsReplies = ({ receipt, rejection, conflict }: OperationState["disclosed"]): boolean =>
  receipt !== null ||
  rejection?.kind === "CONFLICT" ||
  (conflict !== null && (conflict.latest !== null || conflict.diagnostic !== null));
const oldestReply = (earlier: AnswerCredential | null, reply: AnswerCredential) =>
  earlier === null
    ? reply
    : {
        sent: oldestReading([earlier.sent, reply.sent]) ?? reply.sent,
        display: Math.min(earlier.display, reply.display),
      };
const answered = (
  state: OperationState,
  { answer, credential }: Extract<OperationAction, { type: "ANSWERED" }>,
): OperationState => {
  const next =
    answer.type === "REVIEW" ? reviewed(state, answer, credential) : transition(state, answer);
  if (next === state) {
    return state;
  }
  const earlier = showsReplies(state.disclosed) ? state.disclosed.replied : null;
  return {
    ...next,
    disclosed: {
      ...next.disclosed,
      replied: showsReplies(next.disclosed) ? oldestReply(earlier, credential) : null,
    },
  };
};
export const refusesDisclosure = (answer: Renewed["answer"]): boolean =>
  (answer.type === "REFUSE" && answer.disclosure) ||
  (answer.type === "CONFLICT_READ_FAILED" && answer.refused);
const renewed = (state: OperationState, action: Renewed): OperationState => {
  const { answer, credential } = action;
  if (
    answer.identity === undefined ||
    !current(state, answer.identity) ||
    state.disclosed.refused
  ) {
    return state;
  }
  const ofConflict = state.disclosed.conflict !== null;
  const next = ofConflict ? conflictRenewed(state, action) : reviewRenewed(state, action);
  if (next === state) {
    // The person went on meanwhile. A refusal counts all the same.
    return refusesDisclosure(answer) ? reportRefusal(refuseAccess(state), answer.identity) : state;
  }
  return {
    ...next,
    disclosed: { ...next.disclosed, replied: showsReplies(next.disclosed) ? credential : null },
  };
};
export const operationReducer = (
  state: OperationState,
  action: OperationAction,
): OperationState => {
  switch (action.type) {
    case "ANSWERED":
      return answered(state, action);
    case "RENEWED":
      return renewed(state, action);
    default:
      return transition(state, action);
  }
};
const disclosedReview = (state: OperationState) => {
  const { phase } = state.delivery;
  const reviewIdentity =
    phase.kind === "REVIEWING" || phase.kind === "PREPARING" || phase.kind === "SUBMITTING"
      ? phase.reviewIdentity
      : null;
  const review =
    reviewIdentity !== null &&
    state.disclosed.review !== null &&
    sameEffect(reviewIdentity, state.disclosed.review.identity)
      ? state.disclosed.review.value
      : null;
  return review;
};
const phaseConfirmed = (phase: OperationPhase): boolean =>
  phase.kind === "REVIEWING"
    ? phase.confirmed
    : (phase.kind === "PREPARING" || phase.kind === "SUBMITTING") && phase.reviewIdentity !== null;
/** A cached request can survive a refusal without representing authored or unconfirmed work. */
const protectsIntent = (state: OperationState): boolean => {
  const { phase } = state.delivery;
  const { values, baseline, dateEntries } = state.draft;
  const { inputs } = operationEntry(state.draft.entry);
  const initiallyBlank = (key: string) =>
    inputs.some((input) => input.id === key && input.mode === "REQUIRED");
  return (
    phase.kind !== "RECORDED" &&
    (uncertain(phase) ||
      (phase.kind === "REVIEWING" && disclosedReview(state) !== null) ||
      Object.keys(dateEntries).length > 0 ||
      Object.entries(baseline).some(([key, value]) => values[key] !== value) ||
      Object.entries(values).some(
        ([key, value]) => !Object.hasOwn(baseline, key) && (value !== "" || !initiallyBlank(key)),
      ))
  );
};
export const operationView = (state: OperationState) => {
  const { phase } = state.delivery;
  const source = operationSource(phase);
  const review = disclosedReview(state);
  return {
    entry: state.draft.entry,
    target: state.draft.target,
    values: state.draft.values,
    dateEntries: state.draft.dateEntries,
    notice: state.disclosed.readNotice ?? state.disclosed.notice ?? state.delivery.notice,
    fieldErrors: state.disclosed.fieldErrors,
    rejection: state.disclosed.rejection,
    conflict: state.disclosed.conflict,
    pendingDiscard: state.draft.pendingDiscard,
    disclosureRefused: state.disclosed.refused,
    phase: phase.kind,
    busy: operationBusy(state),
    priorUncertain: uncertain(phase),
    recoveryOnly: phase.kind === "UNRESOLVED" && phase.recoveryOnly,
    protectsIntent: protectsIntent(state),
    prepared: source?.prepared ?? null,
    review,
    reviewIdentity: review === null ? null : (state.disclosed.review?.identity ?? null),
    receipt: phase.kind === "RECORDED" ? state.disclosed.receipt : null,
    confirmed: phaseConfirmed(phase),
  };
};

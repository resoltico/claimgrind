import { entryReadOf } from "./entryControls";
import { reviewStep } from "./reviewStep";
import { objectIdentity } from "../utils/objectIdentity";
import { localNotice } from "../protocol/notices";
import { isCurrentCase } from "../protocol/types";
import { SessionDraftContext } from "../session/SessionDraft";
import {
  assembleTaskInputs,
  bindTaskSubmission,
  SelectionIssues,
  type TaskSubmission,
} from "./taskForm";
import { useEditorRecovery } from "../recovery/RecoveryContext";
import { createOwnSends, type OwnSend } from "../recovery/ownSends";
import { OperationFeedbackContext } from "../hooks/OperationFeedbackContext";
import { initialSubmissionBinding, InvalidAmountEntry } from "./submissionAssembly";
import { apiEndpoints, type CurrentCase, type OperationReceipt } from "../api/service";
import {
  allActions,
  documentActions,
  isOperationAffordance,
  operationActions,
  type OperationAffordance,
} from "./affordances";

import { operationTask } from "../protocol/taskCatalog";
import { createDraft, enteredDraft } from "./operationDraft";
import { ownerScope, sameOwnerScope } from "../protocol/ownerScope";
import type { MutationLockChange } from "../hooks/useWorkspaceMutationLock";
import type { Asked } from "../hooks/endpointCache";
import { readClocks, refreshOutcome, type RefreshResult } from "../hooks/displayLease";
import { useEndpointCache, useHeldFacts } from "../hooks/EndpointProvider";
import { operationId as mintOperationId } from "./operationId";
import type { DateEntryPart } from "./dateEntryDraft";
import { previewAgain, runOperationEffect } from "./operationEffects";
import { rebasedOperationBinding, sameCaseAction } from "./operationConflict";
import { SessionContext } from "../session/SessionContext";
import { useRequesterContext } from "../hooks/useRequesterContext";
import { useRecoveryJournal } from "../recovery/JournalContext";
import {
  type RecoveryScope,
  type RecoveryRecord,
  type RecoveryJournal,
} from "../protocol/recoveryJournal";
import {
  useCallback,
  useContext,
  useEffect,
  useEffectEvent,
  useLayoutEffect,
  useReducer,
  useRef,
  useState,
} from "react";
import { caseChanged, conflictReviewBasis, noFeedback } from "./operationDisclosure";

import { prepareRequest } from "../protocol/preparedRequest";
import type { FormValues, FormValue } from "../protocol/forms";
import type { OperationBinding } from "@contracts/client";
import { assembleOperation, initialOperationValues } from "./operationForm";
import { operationEntry } from "../protocol/operationCatalog";
import {
  operationReducer,
  operationView,
  refusesDisclosure,
  type OperationState,
  type OperationAction,
  type EffectIdentity,
} from "./operationState";
import {
  operationSource,
  type AnswerCredential,
  type LocalSource,
  type OperationEffect,
} from "./operationTypes";
import { readConflict } from "./readConflict";

type Options = {
  affordance?: OperationAffordance | undefined;
  affordances?: ReadonlyArray<OperationAffordance>;
  subject: ReturnType<typeof operationTask>["subject"];
  upload?: File | undefined;
  prefill?: FormValues | undefined;
  /** What the person typed on the page that opened the form, which keeps it. */
  typed?: FormValues | undefined;
  /** The person that the page shows, and whether an answer may show them now. */
  selectedPerson?: { actorId: string; observed: boolean } | null;
  binding?: OperationBinding | undefined;
  targetIdentity?: string | undefined;
  kind: string;
  /** The case that the page opened. It stays known when `current` is released. */
  caseId?: string | null;
  current: CurrentCase | null;
  /** The case's current answer. Without one, nothing about the case is painted. */
  observedCase: CurrentCase | null;
  /** Whoever shows the form read its entry again, and the entry no longer offers the action. */
  withdrawn?: boolean;
  credential: string;
  contextEpoch?: number;
  recoveryScope?: RecoveryScope;
  journal?: RecoveryJournal;
  normalizeValues?: (values: FormValues, entry: ReturnType<typeof operationEntry>) => FormValues;
  captureValue?: (
    path: string,
    value: FormValue,
    entry: ReturnType<typeof operationEntry>,
  ) => FormValue;
  onLockChange: MutationLockChange;
  onRecorded?: (receipt: OperationReceipt, operationId: string) => void;
  onRecordedWithoutReceipt?: ((operationId: string) => void) | undefined;
};
const caseOf = (options: Options) => options.caseId ?? options.current?.subject.caseId ?? null;
const targetKey = (options: Options): string =>
  JSON.stringify([
    options.subject,
    caseOf(options),
    options.targetIdentity ?? null,
    options.binding !== undefined && "actorId" in options.binding ? options.binding.actorId : null,
  ]);
const initialBinding = (options: Options, kind: string): OperationBinding => {
  const task = operationEntry({ subject: options.subject, kind });
  const { current } = options;
  return initialSubmissionBinding(task.id, {
    ...(current === null
      ? {}
      : { selection: { kind: "ID", caseId: current.subject.caseId } as const }),
    values:
      current === null
        ? {}
        : {
            "input:expectedRevision": current.subject.revision,
            "input:expectedWorkRevision": current.subject.workRevision,
          },
  });
};
const suppliedAffordance = (options: Options, kind: string) => {
  const actions = [
    ...(options.affordance === undefined ? [] : [options.affordance]),
    ...(options.affordances ?? []),
    ...(options.current === null ? [] : documentActions(options.current)),
  ];
  return actions.find(
    (action): action is OperationAffordance =>
      action.task === kind && isOperationAffordance(action),
  );
};
/** A form for an account starts only with that account's own control. */
const startsWithoutAccount = (
  options: Options,
  kind: string,
  affordance: OperationAffordance | undefined,
) =>
  affordance === undefined &&
  options.subject === "PEOPLE" &&
  !operationTask(operationEntry({ subject: options.subject, kind }).id).creates &&
  suppliedAffordance(options, kind) === undefined;
/** The same target goes on with its binding, except an account, which only its control names. */
const keptBinding = ({ draft }: OperationState, options: Options) =>
  draft.target === targetKey(options) && !("actorId" in draft.binding) ? draft.binding : undefined;
/** A mask hides the requester, and with it what the requester is offered. */
const requesterKnown = (options: Options) =>
  ownerScope(options.recoveryScope, options.contextEpoch ?? 0) !== null;
const currentAffordance = (state: OperationState, options: Options) => {
  const task = operationEntry(state.draft.entry);
  const supplied = suppliedAffordance(options, task.id);
  const createsCase = task.creates && task.binding?.kind === "CASE" && !task.binding.selectsCase;
  if (createsCase && requesterKnown(options)) {
    return supplied;
  }
  return state.draft.affordance ?? supplied;
};
const fresh = (
  options: Options,
  kind = options.kind,
  prefill: FormValues = {},
  binding?: OperationBinding,
  selected?: OperationAffordance,
): OperationState => {
  const affordance = selected ?? suppliedAffordance(options, kind);
  const selectedBinding =
    binding ??
    (kind === options.kind ? options.binding : undefined) ??
    affordance?.binding ??
    initialBinding(options, kind);
  const values = {
    ...(affordance === undefined ? {} : initialOperationValues(affordance)),
    ...options.prefill,
    ...prefill,
  };
  const epoch = options.contextEpoch ?? 0;
  const context = {
    generation: 0,
    owner: ownerScope(options.recoveryScope, epoch),
    epoch,
    credential: options.credential,
    target: targetKey(options),
  };
  return {
    outbox: [],
    draft: createDraft(
      { subject: options.subject, kind },
      targetKey(options),
      selectedBinding,
      values,
      context.owner,
      affordance ?? null,
      options.current,
      options.typed,
    ),
    disclosed: {
      review: null,
      receipt: null,
      replied: null,
      context,
      caseObservation: options.current,
      read: null,
      conflict: null,
      refused: false,
      revision: 0,
      readNotice: null,
      ...noFeedback,
    },
    delivery: {
      notice: null,
      owner: context.owner,
      credential: options.credential,
      phase: {
        kind: "EDITING",
        exposed: null,
      },
    },
  };
};
const identity = (options: Options, contextGeneration: number): EffectIdentity => {
  const owner = ownerScope(options.recoveryScope, options.contextEpoch ?? 0);
  if (owner === null) {
    throw new Error("A request requires a verified owner scope.");
  }
  return {
    owner,
    contextGeneration,
    id: crypto.randomUUID(),
    credential: options.credential,
    target: targetKey(options),
  };
};
const publishRecord = (
  state: OperationState,
  effect: Extract<OperationEffect, { kind: "RECORDED" }>,
  options: Options,
  cache: ReturnType<typeof useEndpointCache>,
) => {
  const { phase } = state.delivery;
  if (phase.kind !== "RECORDED" || phase.source.prepared.input.operationId !== effect.operationId) {
    return;
  }
  const { replied } = state.disclosed;
  const paintable = replied === null || cache === null || cache.admitsAnswer(replied);
  if (effect.receipt === "WITHHELD" || !paintable) {
    if (options.onRecordedWithoutReceipt === undefined) {
      void cache?.revalidate();
    } else {
      options.onRecordedWithoutReceipt(effect.operationId);
    }
  } else if (state.disclosed.receipt !== null) {
    options.onRecorded?.(state.disclosed.receipt, effect.operationId);
  }
};

const effectMatchesOptions = (requestIdentity: EffectIdentity, options: Options) =>
  sameOwnerScope(
    requestIdentity.owner,
    ownerScope(options.recoveryScope, options.contextEpoch ?? 0),
  ) &&
  requestIdentity.credential === options.credential &&
  requestIdentity.target === targetKey(options);
/** While a mask hides who the requester is, only a changed session or target ends a request. */
const requestStands = (request: EffectIdentity, options: Options) => {
  const epoch = options.contextEpoch ?? 0;
  const owner = ownerScope(options.recoveryScope, epoch);
  return (
    (owner === null
      ? request.owner.sessionEpoch === epoch
      : sameOwnerScope(request.owner, owner)) &&
    request.credential === options.credential &&
    request.target === targetKey(options)
  );
};
const transferIdentity = (phase: OperationState["delivery"]["phase"], file: File | undefined) => {
  if (file === undefined) {
    return null;
  }
  if (phase.kind === "PREPARING" || phase.kind === "SUBMITTING") {
    return phase.effect.id;
  }
  return phase.kind === "UNRESOLVED" && phase.pending?.kind === "EXECUTE"
    ? phase.pending.identity.id
    : null;
};

const transferController = (transfers: Map<string, AbortController>, id: string) => {
  const existing = transfers.get(id);
  if (existing !== undefined) {
    return existing;
  }
  const controller = new AbortController();
  transfers.set(id, controller);
  return controller;
};

const registerUpload = (
  transfers: Map<string, AbortController>,
  effect: { kind: string; identity: EffectIdentity },
  file: File | undefined,
) => {
  if (effect.kind === "EXECUTE" && file !== undefined) {
    transferController(transfers, effect.identity.id);
    return () => {
      transfers.delete(effect.identity.id);
    };
  }
  return () => undefined;
};

/** Without a recovery to keep changes out of, nothing asks which ones are being sent. */
const unlistedSends = createOwnSends();
/** The page leaves, or shows another owner or target: what it was sending is recovery's from now on. */
const handOverSends = (sends: Set<OwnSend>) => {
  for (const sending of sends) {
    sending.handOver();
  }
  sends.clear();
};

const askingOf = (cache: ReturnType<typeof useEndpointCache>): Asked =>
  cache?.asking() ?? { sent: readClocks(), generation: 0, display: 0 };
const useEffects = (
  state: OperationState,
  dispatch: React.Dispatch<OperationAction>,
  options: Options,
  { scopeVerified: ownerVerified, ownerChanged }: ReturnType<typeof operationOwnership>,
  reportRefusal: () => void,
) => {
  const recovery = useEditorRecovery();
  const subscribe = recovery?.subscribe ?? null;
  const ownSends = recovery?.ownSends ?? unlistedSends;
  const cache = useEndpointCache();
  useEffect(() => {
    if (
      !ownerVerified ||
      state.delivery.phase.kind !== "UNRESOLVED" ||
      state.delivery.phase.pending !== null ||
      options.recoveryScope === undefined
    ) {
      return;
    }
    if (subscribe !== null) {
      return subscribe(
        state.delivery.phase.source.prepared.input.operationId,
        (answered, owner) => {
          if (
            owner.credential === options.credential &&
            sameOwnerScope(owner, ownerScope(options.recoveryScope, options.contextEpoch ?? 0))
          ) {
            dispatch({
              type: "CHECK_OPERATION",
              identity: identity(options, state.disclosed.context.generation),
              answered,
            });
          }
        },
      );
    }
    const timer = window.setTimeout(() => {
      dispatch({
        type: "CHECK_OPERATION",
        identity: identity(options, state.disclosed.context.generation),
      });
    }, 1000);
    return () => {
      window.clearTimeout(timer);
    };
  }, [
    state.delivery.phase,
    state.disclosed.context.generation,
    dispatch,
    options,
    ownerVerified,
    subscribe,
  ]);
  const started = useRef(new Set<string>());
  const alive = useRef(true);
  const latest = useRef({
    options,
    generation: state.disclosed.context.generation,
    disclosureRevision: state.disclosed.revision,
  });
  const reads = useRef(new Map<string, AbortController>());
  const transfers = useRef(new Map<string, AbortController>());
  const sends = useRef(new Set<OwnSend>());
  const [cancelledTransfer, setCancelledTransfer] = useState<string | null>(null);
  const transfer = transferIdentity(state.delivery.phase, options.upload);
  const [approval, setApproval] = useState<{ id: string; location: string } | null>(null);
  useLayoutEffect(() => {
    // Another owner is another context generation. A mask hides the owner and ends nothing.
    if (
      latest.current.generation !== state.disclosed.context.generation ||
      latest.current.disclosureRevision !== state.disclosed.revision ||
      latest.current.options.credential !== options.credential ||
      targetKey(latest.current.options) !== targetKey(options)
    ) {
      for (const controller of reads.current.values()) {
        controller.abort();
      }
      for (const controller of transfers.current.values()) {
        controller.abort();
      }
    }
    // Another credential or target is another context generation too.
    if (latest.current.generation !== state.disclosed.context.generation) {
      handOverSends(sends.current);
    }
    latest.current = {
      options,
      generation: state.disclosed.context.generation,
      disclosureRevision: state.disclosed.revision,
    };
  }, [options, state.disclosed.context.generation, state.disclosed.revision]);
  const attempts = useRef(new Map<string, RecoveryRecord>());
  useEffect(() => {
    alive.current = true;
    const ownedReads = reads.current;
    const ownedTransfers = transfers.current;
    const ownedSends = sends.current;
    return () => {
      alive.current = false;
      handOverSends(ownedSends);
      for (const controller of ownedReads.values()) {
        controller.abort();
      }
      for (const controller of ownedTransfers.values()) {
        controller.abort();
      }
    };
  }, []);
  useEffect(() => {
    const queued = new Set(state.outbox.map((effect) => `${effect.kind}:${effect.identity.id}`));
    started.current = new Set([...started.current].filter((id) => queued.has(id)));
    for (const effect of state.outbox) {
      const scheduled = `${effect.kind}:${effect.identity.id}`;
      if (
        started.current.has(scheduled) ||
        // Nothing starts while masked. The queue waits for the requester, but no refusal does.
        (effect.kind !== "DISCLOSURE_REFUSED" && !requesterKnown(options))
      ) {
        continue;
      }
      started.current.add(scheduled);
      dispatch({
        type: "EFFECT_STARTED",
        id: effect.identity.id,
      });
      if (effect.kind === "DISCLOSURE_REFUSED") {
        reportRefusal();
        continue;
      }
      const unchanged = () =>
        latest.current.disclosureRevision === state.disclosed.revision &&
        latest.current.generation === effect.identity.contextGeneration;
      if (!ownerVerified || !effectMatchesOptions(effect.identity, options) || !unchanged()) {
        continue;
      }
      if (effect.kind === "RECORDED") {
        publishRecord(state, effect, options, cache);
      } else {
        // A mask doesn't end a request. Its reply waits in the state until it may be painted.
        const current = () =>
          alive.current && requestStands(effect.identity, latest.current.options) && unchanged();
        const finishTransfer = registerUpload(transfers.current, effect, options.upload);
        void runOperationEffect(effect, {
          journal: options.journal,
          scope: options.recoveryScope,
          attempts: attempts.current,
          reads: reads.current,
          transfers: transfers.current,
          current,
          asking: () => askingOf(cache),
          upload: options.upload,
          approving: (location) => {
            setApproval({ id: effect.identity.id, location });
          },
          handoff: () => {
            setApproval(null);
            dispatch({ type: "HANDOFF", identity: effect.identity });
          },
          beginSend: (attemptId) => {
            const sending = ownSends.begin(attemptId);
            sends.current.add(sending);
            return sending;
          },
        }).then(({ answer, credential }) => {
          finishTransfer();
          setApproval(null);
          // The outcome of a command that was sent is recorded whatever happened meanwhile.
          if ((effect.kind === "EXECUTE" && alive.current) || current()) {
            dispatch({ type: "ANSWERED", answer, credential });
          }
        });
      }
    }
  }, [state, dispatch, options, ownerVerified, cache, reportRefusal, ownSends]);
  return {
    /** Where the person approves the request that waits for it. */
    approval:
      ownerChanged || approval === null
        ? null
        : {
            location: approval.location,
            cancel: () => {
              reads.current.get(approval.id)?.abort();
            },
          },
    uploadPending: !ownerChanged && transfer !== null,
    uploadCancelling: transfer !== null && transfer === cancelledTransfer,
    cancelUpload: () => {
      if (!ownerChanged && transfer !== null) {
        transferController(transfers.current, transfer).abort();
        setCancelledTransfer(transfer);
      }
    },
  };
};
const useLock = (
  state: OperationState,
  onLockChange: Options["onLockChange"],
  ownerChanged: boolean,
) => {
  const locked = !ownerChanged && operationView(state).busy;
  const lease = useRef<object>({});
  useLayoutEffect(() => {
    const heldLease = lease.current;
    onLockChange(locked, heldLease);
    return () => {
      onLockChange(false, heldLease);
    };
  }, [locked, onLockChange]);
};
type Dispatch = React.Dispatch<OperationAction>;
const normalizeDraft = (state: OperationState, options: Options) => {
  const task = operationEntry(state.draft.entry);
  const affordance = currentAffordance(state, options);
  if (affordance === undefined || affordance.blocked !== null) {
    throw new Error("A current Core affordance is required.");
  }
  const { values } = state.draft;
  return {
    task,
    values: options.normalizeValues?.(values, task) ?? values,
    affordance,
  };
};
const prepareSubmission = (submission: TaskSubmission, reviewedSeeds: FormValues): LocalSource => ({
  prepared: prepareRequest(apiEndpoints.operationExecute, submission.command),
  submittedRows: submission.submittedRows,
  reviewedSeeds,
});
const preparationRefusal = (error: unknown): OperationAction => {
  const selection = error instanceof SelectionIssues ? error : null;
  const amount = error instanceof InvalidAmountEntry ? error.field : null;
  return {
    type: "REFUSE",
    notice:
      selection === null
        ? { kind: "local", reason: amount === null ? "invalidInput" : "invalidAmountFormat" }
        : { kind: "humanIssues", issues: selection.issues },
    target: amount,
    localRows: selection?.submittedRows,
    uncertain: false,
    disclosure: false,
  };
};
const comparisonDraft = (state: OperationState, options: Options) => {
  const { conflict } = state.disclosed;
  if (conflict === null || conflict.latest === null || conflict.erased) {
    return null;
  }
  try {
    const { task, values, affordance } = normalizeDraft(state, options);
    return {
      draft: {
        task: task.id,
        authored: assembleTaskInputs(task.id, values, affordance),
        reviewedSeeds: affordance.seeds,
      },
    };
  } catch (error) {
    return { refusal: preparationRefusal(error) };
  }
};
const reviewLatestDraft = (
  state: OperationState,
  dispatch: Dispatch,
  options: Options,
  comparison: ReturnType<typeof comparisonDraft>,
  painted: () => boolean,
): Promise<void> => {
  const { conflict } = state.disclosed;
  const basis = conflict === null ? null : conflictReviewBasis(conflict);
  if (
    conflict === null ||
    basis === null ||
    comparison === null ||
    state.disclosed.read !== null ||
    state.disclosed.refused
  ) {
    return Promise.resolve();
  }
  if ("refusal" in comparison) {
    dispatch(comparison.refusal);
    return Promise.resolve();
  }
  try {
    const binding = rebasedOperationBinding(
      conflict.source.prepared.input,
      conflict.target,
      basis.revision,
      documentActions(basis.current),
    );
    const { draft } = comparison;
    const source = prepareSubmission(
      bindTaskSubmission(draft.task, binding, mintOperationId(), draft.authored),
      draft.reviewedSeeds,
    );
    dispatch({
      type: "REVIEW_CONFLICT",
      conflictId: conflict.identity.id,
      generation: state.draft.generation,
      identity: identity(options, state.disclosed.context.generation),
      values: state.draft.values,
      source,
      painted: painted(),
    });
  } catch (error) {
    dispatch(preparationRefusal(error));
  }
  return Promise.resolve();
};
const previewDraft = (
  state: OperationState,
  dispatch: Dispatch,
  options: Options,
  painted: () => boolean,
  type: "PREVIEW" | "REVIEW_CHANGED_CASE" = "PREVIEW",
): Promise<void> => {
  if (!painted()) {
    // Nothing starts while facts are hidden, not even a message about the entries.
    return Promise.resolve();
  }
  try {
    const { task, values, affordance } = normalizeDraft(state, options);
    const source = prepareSubmission(
      assembleOperation(task, values, state.draft.binding, mintOperationId(), affordance),
      affordance.seeds,
    );
    dispatch({
      type,
      source,
      identity: identity(options, state.disclosed.context.generation),
      generation: state.draft.generation,
      painted: painted(),
    });
  } catch (error) {
    dispatch(preparationRefusal(error));
  }
  return Promise.resolve();
};
const editing = (
  state: OperationState,
  dispatch: Dispatch,
  options: Options,
  { ownerChanged }: ReturnType<typeof operationOwnership>,
  painted: () => boolean,
) => {
  const view = operationView(state);
  // Entering goes on while access is checked. What needs the facts asks painted(), which no other
  // account, credential or masked page satisfies.
  const settled =
    ownerChanged ||
    view.busy ||
    view.priorUncertain ||
    view.phase === "RECORDED" ||
    state.draft.target !== targetKey(options);
  const comparison = settled || !painted() ? null : comparisonDraft(state, options);
  const caseId = caseOf(options);
  const revalidate = (erased?: true) => {
    const canRead =
      state.draft.owner !== null &&
      sameOwnerScope(
        state.draft.owner,
        ownerScope(options.recoveryScope, options.contextEpoch ?? 0),
      ) &&
      !view.busy &&
      !view.priorUncertain;
    if (!canRead || (state.disclosed.read !== null && erased !== true)) {
      return;
    }
    if (state.disclosed.conflict !== null) {
      dispatch({
        type: "READ_CONFLICT",
        identity: identity(options, state.disclosed.context.generation),
        conflictId: state.disclosed.conflict.identity.id,
        ...(erased === true ? { erased } : {}),
      });
    } else if (options.subject !== "PEOPLE" && caseId !== null) {
      dispatch({
        type: "READ_CASE",
        identity: identity(options, state.disclosed.context.generation),
        caseId,
        reference: "",
      });
    }
  };
  return {
    editFields: (values: FormValues, omitted: ReadonlyArray<string> = []) => {
      if (!settled) {
        dispatch({
          type: "EDIT_FIELDS",
          values,
          omitted,
          painted: painted(),
        });
      }
    },
    compose: (path: string) => {
      if (!settled) {
        dispatch({ type: "COMPOSE", path, painted: painted() });
      }
    },
    edit: (path: string, value: FormValue) => {
      if (!settled) {
        dispatch({
          type: "EDIT",
          path,
          value: options.captureValue?.(path, value, operationEntry(state.draft.entry)) ?? value,
          painted: painted(),
        });
      }
    },
    returnToEdit: () => {
      if (!settled) {
        dispatch({
          type: "RETURN",
        });
      }
    },
    confirm: (value: boolean) => {
      if (!settled) {
        dispatch({
          type: "CONFIRM",
          value,
          painted: painted(),
        });
      }
    },
    comparisonInputs: comparison?.draft?.authored.inputs ?? null,
    reviewLatest: () => reviewLatestDraft(state, dispatch, options, comparison, painted),
    revalidateDisclosure: () => {
      revalidate();
    },
    revalidateErasedConflict: () => {
      revalidate(true);
    },
    discard: (
      acknowledgedUncertainty = false,
      kind = options.kind,
      prefill?: FormValues,
      binding?: OperationBinding,
      affordance?: OperationAffordance,
    ) => {
      if (startsWithoutAccount(options, kind, affordance)) {
        return;
      }
      if (!view.busy && (!view.priorUncertain || acknowledgedUncertainty)) {
        dispatch({
          type: "RESET",
          state: fresh(
            state.disclosed.caseObservation !== null &&
              !state.disclosed.refused &&
              state.draft.target === targetKey(options)
              ? {
                  ...options,
                  current: state.disclosed.caseObservation,
                }
              : options,
            kind,
            prefill,
            binding ?? keptBinding(state, options),
            affordance,
          ),
          abandon: acknowledgedUncertainty,
        });
      }
    },
    preview: () => (settled ? Promise.resolve() : previewDraft(state, dispatch, options, painted)),
    reviewChangedCase: () =>
      settled
        ? Promise.resolve()
        : previewDraft(state, dispatch, options, painted, "REVIEW_CHANGED_CASE"),
  };
};
const actions = (
  state: OperationState,
  dispatch: Dispatch,
  options: Options,
  ownership: ReturnType<typeof operationOwnership>,
  painted: () => boolean,
) => ({
  ...editing(state, dispatch, options, ownership, painted),
  requestDiscard: (kind: string | null) => {
    dispatch({
      type: "DISCARD",
      kind,
    });
  },
  /** Another part of the page was refused. */
  refuseAccess: () => {
    dispatch({ type: "ACCESS_REFUSED" });
  },
  /** The entry no longer offers this action. */
  withdraw: () => {
    dispatch({ type: "WITHDRAWN" });
  },
  /** The page's reads were granted again after a refusal, with the control they offer now. */
  grantAccess: (offered = suppliedAffordance(options, state.draft.entry.kind)) => {
    dispatch({
      type: "GRANTED",
      disclosureRevision: state.disclosed.revision,
      offered,
    });
  },
  checkOperation: () => {
    if (!ownership.ownerVerified) {
      return;
    }
    dispatch({
      type: "CHECK_OPERATION",
      identity: identity(options, state.disclosed.context.generation),
    });
  },
  execute: () => {
    if (!ownership.ownerVerified) {
      return Promise.resolve();
    }
    dispatch({
      type: "EXECUTE",
      operationId: mintOperationId(),
      identity: identity(options, state.disclosed.context.generation),
      painted: painted(),
    });
    return Promise.resolve();
  },
});
const personSelected = ({ draft: { binding } }: OperationState, { selectedPerson }: Options) =>
  !("actorId" in binding) || selectedPerson?.actorId === binding.actorId;
/** An operation on a person shows nothing before that person's own answer, the requester's aside. */
const personObserved = (state: OperationState, options: Options) =>
  !("actorId" in state.draft.binding) ||
  (personSelected(state, options) && options.selectedPerson?.observed === true);
/** The case was read again, but the entry that the form is for was not yet. */
const awaitsControl = ({ draft }: OperationState) =>
  draft.released !== null && !draft.withdrawn && entryReadOf(draft.binding) !== null;
const hasCurrentDisclosure = (state: OperationState, options: Options, epoch: number): boolean =>
  sameOwnerScope(state.disclosed.context.owner, ownerScope(options.recoveryScope, epoch)) &&
  state.disclosed.context.credential === options.credential &&
  state.disclosed.context.epoch === epoch &&
  state.draft.target === targetKey(options) &&
  (caseOf(options) === null || options.observedCase !== null) &&
  personObserved(state, options) &&
  !state.disclosed.refused &&
  !awaitsControl(state);
const createsCase = ({ draft, disclosed }: OperationState): boolean =>
  draft.entry.subject === "CASE" &&
  operationEntry(draft.entry).creates &&
  disclosed.caseObservation === null;
/** The first verified requester owns this coordinator; refresh never adopts a different owner. */
const requesterOffersCreation = (requester: ReturnType<typeof useRequesterContext>) =>
  requester?.actions.some(
    (action) =>
      isOperationAffordance(action) &&
      operationTask(action.task).creates &&
      operationTask(action.task).subject === "CASE" &&
      action.blocked === null,
  ) === true;
const useCreationGrant = (
  state: OperationState,
  dispatch: Dispatch,
  options: Options,
  ownerVerified: boolean,
  requester: ReturnType<typeof useRequesterContext>,
) => {
  // Only a new successful context observation supplies proof; stale offers never renew it.
  const observed = useRef({
    requester,
    revision: state.disclosed.revision,
    pending: false,
  });
  useLayoutEffect(() => {
    if (observed.current.requester !== requester) {
      observed.current = {
        requester,
        revision: state.disclosed.revision,
        pending: ownerVerified && requesterOffersCreation(requester),
      };
    }
    const proof = observed.current;
    if (!proof.pending) {
      return;
    }
    if (proof.revision !== state.disclosed.revision || !ownerVerified) {
      proof.pending = false;
      return;
    }
    if (
      !sameOwnerScope(
        state.disclosed.context.owner,
        ownerScope(options.recoveryScope, options.contextEpoch ?? 0),
      ) ||
      state.disclosed.context.target !== targetKey(options) ||
      state.disclosed.context.epoch !== options.contextEpoch ||
      state.disclosed.context.credential !== options.credential
    ) {
      return;
    }
    // Context alignment may take another render, but refusal/reset ordering cannot be bypassed.
    proof.pending = false;
    if (createsCase(state)) {
      dispatch({
        type: "GRANTED",
        disclosureRevision: proof.revision,
        offered: suppliedAffordance(options, state.draft.entry.kind),
      });
    }
  }, [dispatch, options, ownerVerified, requester, state]);
};
const requesterRecoveryScope = (
  requester: ReturnType<typeof useRequesterContext>,
): RecoveryScope | undefined =>
  requester === null
    ? undefined
    : {
        serviceOrigin: location.origin,
        installationId: requester.subject.installationId,
        actorId: requester.subject.actorId,
      };
const operationOwnership = (state: OperationState, options: Options, contextEpoch: number) => {
  const observedOwner = ownerScope(options.recoveryScope, contextEpoch);
  const original = state.delivery.owner;
  const sessionMatches = original !== null && original.sessionEpoch === contextEpoch;
  const scopeVerified =
    sessionMatches && observedOwner !== null && sameOwnerScope(original, observedOwner);
  const ownerVerified = scopeVerified && state.delivery.credential === options.credential;
  const ownerChanged =
    original !== null &&
    (state.delivery.credential !== options.credential ||
      !sessionMatches ||
      (observedOwner !== null && !sameOwnerScope(original, observedOwner)));
  return { ownerVerified, scopeVerified, ownerChanged };
};
const resolveOperationOptions = (
  supplied: Options,
  requester: ReturnType<typeof useRequesterContext>,
  journal: ReturnType<typeof useRecoveryJournal>,
  contextEpoch: number,
): Options => {
  const recoveryScope = supplied.recoveryScope ?? requesterRecoveryScope(requester);
  const requesterActions = requester === null ? [] : operationActions(requester.actions);
  return {
    ...supplied,
    affordances: [...(supplied.affordances ?? []), ...requesterActions],
    contextEpoch,
    journal: supplied.journal ?? journal,
    ...(recoveryScope === undefined ? {} : { recoveryScope }),
  };
};
const draftOperationId = (phase: OperationState["delivery"]["phase"]) =>
  phase.kind === "EDITING" ? undefined : phase.source.prepared.input.operationId;

/** What the person entered here, without anything that the form was opened with. */
const ownEntries = (
  { values, baseline, dateEntries }: OperationState["draft"],
  typed: FormValues | undefined,
) => ({
  values: Object.fromEntries(
    Object.entries(values).filter(
      ([field, value]) => value !== baseline[field] && value !== typed?.[field],
    ),
  ),
  omitted: Object.keys(baseline).filter((field) => !Object.hasOwn(values, field)),
  dates: dateEntries,
});
const useSessionDraft = (
  state: OperationState,
  dispatch: Dispatch,
  { ownerVerified, ownerChanged }: ReturnType<typeof operationOwnership>,
  typed: FormValues | undefined,
) => {
  const store = useContext(SessionDraftContext);
  const restored = useRef<string | null>(null);
  const { draft, delivery } = state;
  // While a check hides who the requester is, the entries are still the same person's.
  const owner = ownerChanged ? null : draft.owner;
  const key = JSON.stringify([location.pathname, draft.target, draft.entry.kind]);
  useLayoutEffect(() => {
    if (store === null || owner === null || draft.affordance === null) {
      return;
    }
    const version = JSON.stringify([key, owner.sessionEpoch]);
    const editable = new Set<string>(draft.affordance.editable);
    if (restored.current !== version) {
      if (!ownerVerified) {
        return;
      }
      restored.current = version;
      const previous = store.resume(owner, key);
      if (previous !== null) {
        dispatch({
          type: "EDIT_FIELDS",
          values: Object.fromEntries(
            Object.entries(previous.values).filter(([field]) => editable.has(field)),
          ),
          omitted: previous.omitted.filter((field) => editable.has(field)),
          painted: true,
        });
        for (const [path, { canonical, parts }] of Object.entries(previous.dates)) {
          if (editable.has(path)) {
            dispatch({ type: "DATE_ENTRY", path, canonical, parts, painted: true });
          }
        }
        return;
      }
    }
    store.record({
      owner,
      key,
      ...(delivery.phase.kind === "RECORDED"
        ? { values: {}, omitted: [], dates: {} }
        : ownEntries(draft, typed)),
      operationId: draftOperationId(delivery.phase),
    });
  }, [delivery.phase, dispatch, draft, key, owner, ownerVerified, store, typed]);
  useLayoutEffect(
    () => () => {
      store?.release(key);
    },
    [key, store],
  );
};

const useObservedCase = (
  state: OperationState,
  dispatch: Dispatch,
  options: Options,
  ownerVerified: boolean,
) => {
  const cache = useEndpointCache();
  const observeCase = useEffectEvent((value: CurrentCase) => {
    if (cache?.admitsDisplay(cache.display()) === false) {
      return;
    }
    dispatch({
      type: "CASE_REFRESHED",
      value,
      identity: identity(options, state.disclosed.context.generation),
    });
  });
  const { observedCase } = options;
  useLayoutEffect(() => {
    if (ownerVerified && observedCase !== null) {
      observeCase(observedCase);
    }
  }, [observedCase, ownerVerified]);
};

/** The case that the editor works on: the latest one of a conflict, or the one it opened with. */
const editorBasis = ({ disclosed: { conflict }, draft: { caseBasis } }: OperationState) => {
  if (conflict?.erased === true) {
    return null;
  }
  const latest = conflict?.latest?.current;
  if (latest === undefined) {
    return caseBasis;
  }
  return isCurrentCase(latest) ? latest : null;
};
const caseDisclosure = (
  state: OperationState,
  { disclosureCurrent, repliesAdmitted }: { disclosureCurrent: boolean; repliesAdmitted: boolean },
) => {
  const { conflict, caseObservation } = state.disclosed;
  const { openedAt, binding } = state.draft;
  const editorCase = editorBasis(state);
  // The case of a conflict came with the reply that shows the conflict, and leaves with it.
  const painted = disclosureCurrent && (conflict === null || repliesAdmitted);
  return {
    currentCase: painted ? caseObservation : null,
    editorCase: painted ? editorCase : null,
    editorCaseId: editorCase?.subject.caseId ?? openedAt?.caseId ?? null,
    caseChanged:
      disclosureCurrent &&
      conflict === null &&
      "expectedRevision" in binding &&
      caseChanged(openedAt, caseObservation),
  };
};

const stillOffered = (state: OperationState, requester: ReturnType<typeof useRequesterContext>) => {
  const { caseObservation } = state.disclosed;
  if (createsCase(state)) {
    return requesterOffersCreation(requester);
  }
  const { entry, binding } = state.draft;
  return (
    caseObservation === null ||
    // The answer about the case says nothing about these entries. The server decides.
    entryReadOf(binding) !== null ||
    allActions(caseObservation).some(
      (action) => action.blocked === null && sameCaseAction({ task: entry.kind, binding }, action),
    )
  );
};
type OperationView = ReturnType<typeof operationView>;
/** What a notice says in public words, or null while its facts may not be painted. */
const paintedNotice = (
  view: OperationView,
  disclosureCurrent: boolean,
  receiptAdmitted: boolean,
) => {
  const { notice } = view;
  if (view.receipt !== null && !receiptAdmitted) {
    return localNotice("receiptUnavailable");
  }
  const names =
    notice?.kind === "humanIssues" || (notice?.kind === "human" && notice.about !== "REQUESTER");
  return disclosureCurrent || !names ? notice : null;
};
/** The comparison keeps its place while its facts are hidden. */
const withoutConflictFacts = (conflict: OperationView["conflict"]) =>
  conflict === null ? null : { ...conflict, diagnostic: null, latest: null };
const paintedReplies = (
  view: OperationView,
  shown: { disclosureCurrent: boolean; reviewAdmitted: boolean; repliesAdmitted: boolean },
) => ({
  review: shown.reviewAdmitted ? view.review : null,
  receipt: shown.repliesAdmitted ? view.receipt : null,
  conflict: shown.repliesAdmitted ? view.conflict : withoutConflictFacts(view.conflict),
  rejection: shown.repliesAdmitted ? view.rejection : null,
  notice: paintedNotice(view, shown.disclosureCurrent, shown.repliesAdmitted),
  fieldErrors: shown.disclosureCurrent ? view.fieldErrors : {},
});
const nothingHidden: ReadonlySet<string> = new Set();
/** The form's values and offer, without the private ones while they may not be painted. */
const shownDraft = (state: OperationState, options: Options, disclosureCurrent: boolean) => {
  const affordance = currentAffordance(state, options);
  if (disclosureCurrent) {
    return { values: state.draft.values, affordance, hiddenInputs: nothingHidden };
  }
  const { values, hidden } = enteredDraft(state.draft);
  return {
    values,
    affordance: affordance === undefined ? undefined : { ...affordance, seeds: {} },
    hiddenInputs: hidden,
  };
};
/** What may be painted now, by the page's own disclosure and the lease. */
const admission = (
  { disclosed: { review, replied } }: OperationState,
  cache: ReturnType<typeof useEndpointCache>,
  disclosed: () => boolean,
) => {
  // Asked again at each event: the lease may have ended since the last render.
  const admits = (credential: AnswerCredential | null) =>
    disclosed() &&
    (cache === null ||
      (cache.admitsDisplay(cache.display()) &&
        (credential === null || cache.admitsAnswer(credential))));
  return {
    admits,
    disclosureCurrent: admits(null),
    reviewAdmitted: admits(review?.credential ?? null),
    repliesAdmitted: admits(replied),
  };
};
/** The reply on screen that can be asked for again, and how. */
const renewable = (state: OperationState) => {
  const { reviewIdentity, prepared } = operationView(state);
  const { conflict, read, review } = state.disclosed;
  const source = operationSource(state.delivery.phase);
  if (conflict !== null) {
    return read !== null || conflict.latest === null
      ? null
      : {
          shown: conflict.identity,
          ask: (request: EffectIdentity, signal: AbortSignal) =>
            readConflict(
              { ...conflict, conflictId: conflict.identity.id, identity: request },
              signal,
            ),
        };
  }
  return reviewIdentity === null || prepared === null || source === null || review?.final === true
    ? null
    : {
        shown: reviewIdentity,
        ask: (request: EffectIdentity, signal: AbortSignal) =>
          previewAgain(source, request, signal),
      };
};
/** Asks for the reply on screen again. A newer request for it ends the one before. */
const useRefresh = (
  state: OperationState,
  dispatch: Dispatch,
  options: Options,
  reply: ReturnType<typeof renewable>,
) => {
  const cache = useEndpointCache();
  const asking = useRef<AbortController | null>(null);
  useEffect(
    () => () => {
      asking.current?.abort();
    },
    [],
  );
  if (reply === null || !requesterKnown(options)) {
    return null;
  }
  return async (): Promise<RefreshResult> => {
    asking.current?.abort();
    const controller = new AbortController();
    asking.current = controller;
    const credential = askingOf(cache);
    const request = identity(options, state.disclosed.context.generation);
    const releases = cache?.press.releases() ?? 0;
    const { answer, failure } = await reply.ask(request, controller.signal);
    if (!refusesDisclosure(answer)) {
      await cache?.press.over(releases);
    }
    if (controller.signal.aborted) {
      return { kind: "SUPERSEDED" };
    }
    // The operation itself reports a refusal of its own, which masks the page once.
    dispatch({ type: "RENEWED", shown: reply.shown, answer, credential });
    return refreshOutcome(failure);
  };
};
/**
 * The review or the conflict on screen is renewed with the rest of the page. If its time ended all
 * the same, it is asked for again once the case is granted.
 */
const useReplyRenewal = (
  state: OperationState,
  dispatch: Dispatch,
  options: Options,
  requester: ReturnType<typeof useRequesterContext>,
  shown: { disclosureCurrent: boolean; reviewAdmitted: boolean; repliesAdmitted: boolean },
  expire: () => void,
) => {
  const { review, replied } = state.disclosed;
  // A conflict or a receipt takes the place of the review before it.
  const [credential, admitted] =
    replied === null
      ? [review?.credential ?? null, shown.reviewAdmitted]
      : [replied, shown.repliesAdmitted];
  const reply = stillOffered(state, requester) ? renewable(state) : null;
  const refresh = useRefresh(state, dispatch, options, reply);
  useHeldFacts(admitted && credential !== null ? credential.sent : null, { refresh, expire });
  // One attempt for each answer that grants the case, so that a failing server is not asked at once.
  const attempted = useRef<number | null>(null);
  const granting = options.observedCase ?? requester;
  const granted = granting === null ? null : objectIdentity(granting);
  // Once a change is on its way, its own reply comes next. A hidden review need not return.
  const idle = refresh !== null && !operationView(state).busy;
  const due = shown.disclosureCurrent && idle && !admitted;
  const askAgain = useEffectEvent(() => {
    void refresh?.();
  });
  useEffect(() => {
    if (due && granted !== null && attempted.current !== granted) {
      attempted.current = granted;
      askAgain();
    }
  }, [due, granted]);
};

/**
 * A refusal anywhere on the page ends what this operation may show. Returns how it reports one of its
 * own, whose reason it goes on showing.
 */
const useRefusals = (
  state: OperationState,
  dispatch: Dispatch,
  cache: ReturnType<typeof useEndpointCache>,
  ownerVerified: boolean,
) => {
  const publishing = useRef(false);
  useLayoutEffect(
    () =>
      cache?.subscribeRefusal(() => {
        if (!publishing.current) {
          dispatch({ type: "ACCESS_REFUSED" });
        }
      }),
    [cache, dispatch],
  );
  const conflictCase = state.disclosed.conflict?.latest?.current;
  useLayoutEffect(() => {
    if (!ownerVerified || conflictCase?.disclosure !== "ERASED") {
      return;
    }
    // The current conflict already applies the erased disclosure ceiling. Other
    // readers must revalidate, but this admitted observation should stay visible.
    publishing.current = true;
    try {
      cache?.observeCaseErasure(conflictCase);
    } finally {
      publishing.current = false;
    }
  }, [cache, conflictCase, ownerVerified]);
  return useCallback(() => {
    publishing.current = true;
    try {
      cache?.observeOperationRefusal();
    } finally {
      publishing.current = false;
    }
  }, [cache]);
};
/** A review that the person asked for against the latest case starts once that case arrived. */
const useRequestedReview = (
  state: OperationState,
  controls: ReturnType<typeof actions>,
  { ownerVerified, ownerChanged }: ReturnType<typeof operationOwnership>,
) => {
  const requestedReview = useRef<{
    context: typeof state.disclosed.context;
    previous: typeof state.disclosed.caseObservation;
  } | null>(null);
  useEffect(() => {
    const requested = requestedReview.current;
    if (requested === null) {
      return;
    }
    if (ownerChanged || requested.context !== state.disclosed.context) {
      requestedReview.current = null;
      return;
    }
    if (!ownerVerified) {
      return;
    }
    const current = state.disclosed.caseObservation;
    if (state.disclosed.read !== null || current === requested.previous) {
      return;
    }
    requestedReview.current = null;
    const { entry, binding, values } = state.draft;
    if (current === null || entryReadOf(binding) !== null) {
      // The server asks for this of what a case or an account offers itself, not of an entry.
      return;
    }
    const offered = allActions(current).find(
      (action): action is OperationAffordance =>
        action.blocked === null && sameCaseAction({ task: entry.kind, binding }, action),
    );
    if (offered === undefined) {
      controls.withdraw();
    } else {
      controls.discard(false, entry.kind, values, offered.binding, offered);
    }
  }, [controls, ownerVerified, ownerChanged, state]);
  return () => {
    requestedReview.current = {
      context: state.disclosed.context,
      previous: state.disclosed.caseObservation,
    };
  };
};

/** Whoever shows the form read its entry again. The form goes on with that control or ends. */
const useEntryControl = (
  state: OperationState,
  controls: ReturnType<typeof actions>,
  { affordance, withdrawn = false }: Options,
  { ownerVerified }: ReturnType<typeof operationOwnership>,
) => {
  const lost = state.draft.released !== null && !state.draft.withdrawn;
  const waits = ownerVerified && (awaitsControl(state) || (withdrawn && lost));
  const { kind } = state.draft.entry;
  const settle = useEffectEvent((offered: OperationAffordance | undefined, ended: boolean) => {
    if (ended) {
      controls.withdraw();
    } else if (offered?.task === kind) {
      controls.grantAccess(offered);
    }
  });
  useLayoutEffect(() => {
    if (waits) {
      settle(affordance, withdrawn);
    }
  }, [waits, affordance, withdrawn]);
};

/** One pure state owner; refs contain only effect scheduling and mounted-lifetime controls. */
export const useOperation = (supplied: Options) => {
  const requester = useRequesterContext();
  const journal = useRecoveryJournal();
  const session = useContext(SessionContext);
  const contextEpoch = supplied.contextEpoch ?? session?.state.epoch ?? 0;
  const publish = useContext(OperationFeedbackContext);
  const resolved = resolveOperationOptions(supplied, requester, journal, contextEpoch);
  const options: Options = {
    ...resolved,
    onRecorded: (receipt, operationId) => {
      resolved.onRecorded?.(receipt, operationId);
      publish?.(receipt, operationId);
    },
  };
  const [state, dispatch] = useReducer(operationReducer, options, fresh);
  const ownership = operationOwnership(state, options, contextEpoch);
  const { ownerVerified, ownerChanged } = ownership;
  useSessionDraft(state, dispatch, ownership, options.typed);
  const cache = useEndpointCache();
  // Facts leave the page when a mask begins, also where no other reader of the page renders.
  const [, expireReply] = useReducer((count: number) => count + 1, 0);
  useLayoutEffect(() => cache?.subscribeInvalidation(expireReply), [cache]);
  const target = targetKey(options);
  useLayoutEffect(() => {
    dispatch({
      type: "CONTEXT",
      owner: ownerScope(options.recoveryScope, contextEpoch),
      epoch: contextEpoch,
      credential: options.credential,
      target,
    });
  }, [options.credential, target, contextEpoch, options.recoveryScope]);
  useLayoutEffect(() => {
    if (ownerChanged) {
      dispatch({
        type: "CLEAR_DATE_ENTRIES",
      });
    }
  }, [ownerChanged]);
  useObservedCase(state, dispatch, options, ownerVerified);
  useCreationGrant(state, dispatch, options, ownerVerified, requester);
  const reportRefusal = useRefusals(state, dispatch, cache, ownerVerified);
  const transfer = useEffects(state, dispatch, options, ownership, reportRefusal);
  useLock(state, options.onLockChange, ownerChanged);
  const view = operationView(state);
  const { admits, disclosureCurrent, reviewAdmitted, repliesAdmitted } = admission(
    state,
    cache,
    () => ownerVerified && hasCurrentDisclosure(state, options, contextEpoch),
  );
  const controls = actions(state, dispatch, options, ownership, () =>
    admits(state.disclosed.review?.credential ?? null),
  );
  useReplyRenewal(
    state,
    dispatch,
    options,
    requester,
    { disclosureCurrent, reviewAdmitted, repliesAdmitted },
    expireReply,
  );
  const requestReview = useRequestedReview(state, controls, ownership);
  useEntryControl(state, controls, options, ownership);

  return {
    ...view,
    ...transfer,
    task: operationEntry(state.draft.entry),
    bindingSource: state.draft.binding,
    ...shownDraft(state, options, disclosureCurrent),
    ownerVerified,
    ...controls,
    refreshPrecondition: () => {
      if (!ownerVerified || view.busy || view.priorUncertain) {
        return;
      }
      requestReview();
      controls.revalidateDisclosure();
    },
    captureDateEntry: (
      path: string,
      canonical: string,
      parts: ReadonlyArray<DateEntryPart> | null,
    ) => {
      if (!ownerChanged) {
        dispatch({
          type: "DATE_ENTRY",
          path,
          canonical,
          parts,
          painted: disclosureCurrent,
        });
      }
    },
    disclosureCurrent,
    ...caseDisclosure(state, { disclosureCurrent, repliesAdmitted }),
    revalidating: state.disclosed.read !== null,
    canRevalidateCase: options.subject !== "PEOPLE" && caseOf(options) !== null,
    /** A refusal took the control that the form was opened with, and no answer replaced it. */
    isReleased: state.draft.released !== null,
    /** The form ended, because its entry no longer offers the action. */
    withdrawn: state.draft.withdrawn,
    /** The page keeps the editor's place and what the person entered, without private facts. */
    masked:
      !disclosureCurrent &&
      !ownerChanged &&
      !state.disclosed.refused &&
      state.draft.target === target &&
      personSelected(state, options),
    reviewStep: reviewStep(view.review),
    ...paintedReplies(view, { disclosureCurrent, reviewAdmitted, repliesAdmitted }),
    contextChanged: state.draft.target !== target,
  };
};
export type OperationModel = ReturnType<typeof useOperation>;

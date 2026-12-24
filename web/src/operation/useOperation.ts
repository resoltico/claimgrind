import { isCurrentCase } from "../protocol/types";
import { SessionDraftContext } from "../session/SessionDraft";
import {
  assembleTaskInputs,
  bindTaskSubmission,
  SelectionIssues,
  type TaskSubmission,
} from "./taskForm";
import { useRecoverySubscription } from "../recovery/RecoveryContext";
import { OperationFeedbackContext } from "../hooks/OperationFeedbackContext";
import { initialSubmissionBinding, InvalidAmountEntry } from "./submissionAssembly";
import { apiEndpoints, type CurrentCase, type OperationReceipt } from "../api/service";
import {
  documentActions,
  isOperationAffordance,
  operationActions,
  type OperationAffordance,
} from "./affordances";

import { operationTask } from "../protocol/taskCatalog";
import { createDraft } from "./operationDraft";
import { ownerScope, sameOwnerScope } from "../protocol/ownerScope";
import type { MutationLockChange } from "../hooks/useWorkspaceMutationLock";
import { readClocks, type ClockReading } from "../hooks/displayLease";
import { useEndpointCache, useUnrenewedFacts } from "../hooks/EndpointProvider";
import { operationId as mintOperationId } from "./operationId";
import type { DateEntryPart } from "./dateEntryDraft";
import { runOperationEffect } from "./operationEffects";
import { rebasedOperationBinding } from "./operationConflict";
import { SessionContext } from "../session/SessionContext";
import { useRequesterContext } from "../hooks/useRequesterContext";
import { useRecoveryJournal } from "../recovery/JournalContext";
import {
  type RecoveryScope,
  type RecoveryRecord,
  type RecoveryJournal,
} from "../protocol/recoveryJournal";
import {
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
  canRestoreCreationDraft,
  type OperationState,
  type OperationAction,
  type EffectIdentity,
} from "./operationState";
import type { LocalSource, OperationEffect } from "./operationTypes";
import type { Notice } from "../protocol/notices";
type Options = {
  affordance?: OperationAffordance | undefined;
  affordances?: ReadonlyArray<OperationAffordance>;
  subject: ReturnType<typeof operationTask>["subject"];
  upload?: File | undefined;
  prefill?: FormValues | undefined;
  binding?: OperationBinding | undefined;
  targetIdentity?: string | undefined;
  kind: string;
  current: CurrentCase | null;
  observedCase?: CurrentCase | null | undefined;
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
  onDisclosureRefused?: (notice: Notice) => void;
};
const targetKey = (options: Options): string =>
  JSON.stringify([
    options.subject,
    options.current?.subject.caseId ?? null,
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
const currentAffordance = (state: OperationState, options: Options) => {
  const task = operationEntry(state.draft.entry);
  const supplied = suppliedAffordance(options, task.id);
  const createsCase = task.creates && task.binding?.kind === "CASE" && !task.binding.selectsCase;
  return createsCase ? supplied : (state.draft.affordance ?? supplied);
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
    ),
    disclosed: {
      review: null,
      receipt: null,
      context,
      confirmedContext: context,
      caseObservation: options.current,
      read: null,
      conflict: null,
      refused: false,
      revision: 0,
      readNotice: null,
      ...noFeedback,
      withheld: null,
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
  if (effect.receipt === "WITHHELD") {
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

/**
 * Facts from the operation's own replies. The case itself is renewed by its page's read, and a
 * refusal stays as long as that does.
 */
const holdsReplyFacts = ({ disclosed }: OperationState): boolean =>
  disclosed.review !== null ||
  disclosed.receipt !== null ||
  disclosed.rejection?.kind === "CONFLICT" ||
  (disclosed.conflict !== null &&
    (disclosed.conflict.latest !== null || disclosed.conflict.diagnostic !== null));
const useEffects = (
  state: OperationState,
  dispatch: React.Dispatch<OperationAction>,
  options: Options,
  ownerVerified: boolean,
) => {
  const subscribe = useRecoverySubscription();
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
      return subscribe(state.delivery.phase.source.prepared.input.operationId, (reply, owner) => {
        if (
          owner.credential === options.credential &&
          sameOwnerScope(owner, ownerScope(options.recoveryScope, options.contextEpoch ?? 0))
        ) {
          dispatch({
            type: "CHECK_OPERATION",
            identity: identity(options, state.disclosed.context.generation),
            reply,
          });
        }
      });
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
  const [replySent, setReplySent] = useState<ClockReading | null>(null);
  const holdsReply = holdsReplyFacts(state);
  if (!holdsReply && replySent !== null) {
    setReplySent(null);
  }
  useUnrenewedFacts(holdsReply ? replySent : null);
  const alive = useRef(true);
  const latest = useRef({
    options,
    generation: state.disclosed.context.generation,
    disclosureRevision: state.disclosed.revision,
    ownerVerified,
  });
  const reads = useRef(new Map<string, AbortController>());
  const transfers = useRef(new Map<string, AbortController>());
  const [cancelledTransfer, setCancelledTransfer] = useState<string | null>(null);
  const transfer = transferIdentity(state.delivery.phase, options.upload);
  useLayoutEffect(() => {
    if (
      !sameOwnerScope(
        ownerScope(latest.current.options.recoveryScope, latest.current.options.contextEpoch ?? 0),
        ownerScope(options.recoveryScope, options.contextEpoch ?? 0),
      ) ||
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
    latest.current = {
      options,
      generation: state.disclosed.context.generation,
      disclosureRevision: state.disclosed.revision,
      ownerVerified,
    };
  }, [options, state.disclosed.context.generation, state.disclosed.revision, ownerVerified]);
  const attempts = useRef(new Map<string, RecoveryRecord>());
  useEffect(() => {
    alive.current = true;
    const ownedReads = reads.current;
    const ownedTransfers = transfers.current;
    return () => {
      alive.current = false;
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
      if (started.current.has(scheduled)) {
        continue;
      }
      started.current.add(scheduled);
      dispatch({
        type: "EFFECT_STARTED",
        id: effect.identity.id,
      });
      if (
        !ownerVerified ||
        !effectMatchesOptions(effect.identity, options) ||
        effect.identity.contextGeneration !== latest.current.generation ||
        state.disclosed.revision !== latest.current.disclosureRevision
      ) {
        continue;
      }
      if (effect.kind === "RECORDED") {
        publishRecord(state, effect, options, cache);
      } else if (effect.kind === "DISCLOSURE_REFUSED") {
        options.onDisclosureRefused?.(effect.notice);
      } else {
        const display = cache?.display();
        const displayCurrent = () =>
          display === undefined || cache?.admitsDisplay(display) === true;
        const current = () =>
          displayCurrent() &&
          alive.current &&
          latest.current.ownerVerified &&
          effectMatchesOptions(effect.identity, latest.current.options) &&
          latest.current.disclosureRevision === state.disclosed.revision &&
          latest.current.generation === effect.identity.contextGeneration;
        const sent = readClocks();
        const admit = (action: OperationAction) => {
          // The oldest reply on screen bounds the ones that came after it.
          setReplySent((earlier) => earlier ?? sent);
          dispatch(action);
        };
        const finishTransfer = registerUpload(transfers.current, effect, options.upload);
        void runOperationEffect(effect, {
          journal: options.journal,
          scope: options.recoveryScope,
          attempts: attempts.current,
          reads: reads.current,
          transfers: transfers.current,
          current,
          upload: options.upload,
          handoff: () => {
            dispatch({ type: "HANDOFF", identity: effect.identity });
          },
        }).then((action) => {
          finishTransfer();
          if (effect.kind === "EXECUTE" && alive.current) {
            if (!displayCurrent()) {
              dispatch({ type: "INVALIDATE", refused: true });
            }
            admit(action);
          } else if (current()) {
            admit(action);
          }
        });
      }
    }
  }, [state, dispatch, options, ownerVerified, cache]);
  return {
    uploadPending: ownerVerified && transfer !== null,
    uploadCancelling: transfer !== null && transfer === cancelledTransfer,
    cancelUpload: () => {
      if (ownerVerified && transfer !== null) {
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
  type: "PREVIEW" | "REVIEW_CHANGED_CASE" = "PREVIEW",
): Promise<void> => {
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
  ownerVerified: boolean,
) => {
  const view = operationView(state);
  const blocked =
    !ownerVerified ||
    view.busy ||
    view.priorUncertain ||
    view.phase === "RECORDED" ||
    state.draft.target !== targetKey(options);
  const comparison = blocked ? null : comparisonDraft(state, options);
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
    } else if (options.subject !== "PEOPLE" && options.current !== null) {
      dispatch({
        type: "READ_CASE",
        identity: identity(options, state.disclosed.context.generation),
        caseId: options.current.subject.caseId,
        reference: "",
      });
    }
  };
  return {
    editFields: (values: FormValues, omitted: ReadonlyArray<string> = []) => {
      if (!blocked) {
        dispatch({
          type: "EDIT_FIELDS",
          values,
          omitted,
        });
      }
    },
    edit: (path: string, value: FormValue) => {
      if (!blocked) {
        dispatch({
          type: "EDIT",
          path,
          value: options.captureValue?.(path, value, operationEntry(state.draft.entry)) ?? value,
        });
      }
    },
    returnToEdit: () => {
      if (!blocked) {
        dispatch({
          type: "RETURN",
        });
      }
    },
    confirm: (value: boolean) => {
      if (!blocked) {
        dispatch({
          type: "CONFIRM",
          value,
        });
      }
    },
    comparisonInputs: comparison?.draft?.authored.inputs ?? null,
    reviewLatest: () => reviewLatestDraft(state, dispatch, options, comparison),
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
      if (!view.busy && (!view.priorUncertain || acknowledgedUncertainty)) {
        dispatch({
          type: "RESET",
          state: fresh(
            state.disclosed.caseObservation !== null &&
              state.disclosed.confirmedContext === state.disclosed.context &&
              state.draft.target === targetKey(options)
              ? {
                  ...options,
                  current: state.disclosed.caseObservation,
                }
              : options,
            kind,
            prefill,
            binding ??
              (state.draft.target === targetKey(options) ? state.draft.binding : undefined),
            affordance,
          ),
          abandon: acknowledgedUncertainty,
        });
      }
    },
    preview: () => (blocked ? Promise.resolve() : previewDraft(state, dispatch, options)),
    reviewChangedCase: () =>
      blocked ? Promise.resolve() : previewDraft(state, dispatch, options, "REVIEW_CHANGED_CASE"),
  };
};
const actions = (
  state: OperationState,
  dispatch: Dispatch,
  options: Options,
  ownerVerified: boolean,
) => ({
  ...editing(state, dispatch, options, ownerVerified),
  requestDiscard: (kind: string | null) => {
    dispatch({
      type: "DISCARD",
      kind,
    });
  },
  restoreDisclosure: () => {
    dispatch({
      type: "RESTORE",
    });
  },
  invalidateDisclosure: () => {
    dispatch({
      type: "INVALIDATE",
      refused: true,
    });
  },
  /** Another part of the page was refused, so what a refused command said must not return. */
  refuseAccess: () => {
    dispatch({ type: "INVALIDATE", refused: true });
    dispatch({ type: "ACCESS_REFUSED" });
  },
  checkOperation: () => {
    if (!ownerVerified) {
      return;
    }
    dispatch({
      type: "CHECK_OPERATION",
      identity: identity(options, state.disclosed.context.generation),
    });
  },
  execute: () => {
    if (!ownerVerified) {
      return Promise.resolve();
    }
    dispatch({
      type: "EXECUTE",
      identity: identity(options, state.disclosed.context.generation),
    });
    return Promise.resolve();
  },
});
const hasCurrentDisclosure = (state: OperationState, options: Options, epoch: number): boolean =>
  sameOwnerScope(state.disclosed.context.owner, ownerScope(options.recoveryScope, epoch)) &&
  state.disclosed.confirmedContext === state.disclosed.context &&
  state.disclosed.context.credential === options.credential &&
  state.disclosed.context.epoch === epoch &&
  state.draft.target === targetKey(options) &&
  options.observedCase !== null &&
  !state.disclosed.refused;
/** The first verified requester owns this coordinator; refresh never adopts a different owner. */
const requesterOffersCreation = (requester: ReturnType<typeof useRequesterContext>) =>
  requester?.actions.some(
    (action) =>
      isOperationAffordance(action) &&
      operationTask(action.task).creates &&
      operationTask(action.task).subject === "CASE" &&
      action.blocked === null,
  ) === true;
const useCreationDraftRestore = (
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
    if (canRestoreCreationDraft(state)) {
      dispatch({
        type: "RESTORE_CREATION_DRAFT",
        identity: identity(options, state.disclosed.context.generation),
        editing: state.delivery.phase,
        disclosureRevision: proof.revision,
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
const draftOperationId = (phase: OperationState["delivery"]["phase"]) => {
  switch (phase.kind) {
    case "PREVIEWING":
    case "PREPARING":
    case "SUBMITTING":
      return phase.source.prepared.input.operationId;
    default:
      return undefined;
  }
};

const useSessionDraft = (state: OperationState, dispatch: Dispatch, ownerVerified: boolean) => {
  const store = useContext(SessionDraftContext);
  const restored = useRef<string | null>(null);
  const { draft, delivery } = state;
  const owner = ownerVerified ? draft.owner : null;
  const key = JSON.stringify([location.pathname, draft.target, draft.entry.kind]);
  useLayoutEffect(() => {
    if (store === null || owner === null || draft.affordance === null) {
      return;
    }
    const version = JSON.stringify([key, owner.sessionEpoch]);
    const editable = new Set<string>(draft.affordance.editable);
    if (restored.current !== version) {
      restored.current = version;
      const previous = store.resume(owner, key);
      if (previous !== null) {
        dispatch({
          type: "EDIT_FIELDS",
          values: Object.fromEntries(
            Object.entries(previous.values).filter(([field]) => editable.has(field)),
          ),
          omitted: previous.omitted.filter((field) => editable.has(field)),
        });
        for (const [path, { canonical, parts }] of Object.entries(previous.dates)) {
          if (editable.has(path)) {
            dispatch({ type: "DATE_ENTRY", path, canonical, parts });
          }
        }
        return;
      }
    }
    const accepted = delivery.phase.kind === "RECORDED";
    store.record({
      owner,
      key,
      values: accepted
        ? {}
        : Object.fromEntries(
            Object.entries(draft.values).filter(
              ([field, value]) => value !== draft.baseline[field],
            ),
          ),
      omitted: accepted
        ? []
        : Object.keys(draft.baseline).filter((field) => !Object.hasOwn(draft.values, field)),
      dates: accepted ? {} : draft.dateEntries,
      restorable: delivery.phase.kind === "EDITING" || delivery.phase.kind === "REVIEWING",
      operationId: draftOperationId(delivery.phase),
    });
  }, [delivery.phase, dispatch, draft, key, owner, store]);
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
    if (ownerVerified && observedCase !== null && observedCase !== undefined) {
      observeCase(observedCase);
    }
  }, [observedCase, ownerVerified]);
};

const caseDisclosure = (state: OperationState, disclosureCurrent: boolean) => {
  const { conflict, caseObservation } = state.disclosed;
  const { caseBasis, binding } = state.draft;
  const latest = conflict?.latest?.current;
  let editorCase = caseBasis;
  if (latest !== undefined) {
    editorCase = isCurrentCase(latest) ? latest : null;
  }

  return {
    currentCase: disclosureCurrent ? caseObservation : null,
    editorCase: disclosureCurrent && conflict?.erased !== true ? editorCase : null,
    caseChanged:
      disclosureCurrent &&
      conflict === null &&
      "expectedRevision" in binding &&
      caseChanged(caseBasis, caseObservation),
  };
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
  const { ownerVerified, scopeVerified, ownerChanged } = operationOwnership(
    state,
    options,
    contextEpoch,
  );
  useSessionDraft(state, dispatch, ownerVerified);
  const cache = useEndpointCache();
  const publishingErasedConflict = useRef(false);
  useLayoutEffect(
    () =>
      cache?.subscribeInvalidation(() => {
        if (!publishingErasedConflict.current) {
          dispatch({
            type: "INVALIDATE",
            refused: true,
          });
        }
      }),
    [cache],
  );
  useLayoutEffect(
    () =>
      cache?.subscribeRefusal(() => {
        dispatch({ type: "ACCESS_REFUSED" });
      }),
    [cache],
  );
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
  useCreationDraftRestore(state, dispatch, options, ownerVerified, requester);
  const transfer = useEffects(state, dispatch, options, scopeVerified);
  useLock(state, options.onLockChange, ownerChanged);
  const conflictCase = state.disclosed.conflict?.latest?.current;
  useLayoutEffect(() => {
    if (!ownerVerified || conflictCase?.disclosure !== "ERASED") {
      return;
    }
    // The current conflict already applies the erased disclosure ceiling. Other
    // readers must revalidate, but this admitted observation should stay visible.
    publishingErasedConflict.current = true;
    try {
      cache?.observeCaseErasure(conflictCase);
    } finally {
      publishingErasedConflict.current = false;
    }
  }, [cache, conflictCase, ownerVerified]);
  const view = operationView(state);
  const displayAdmitted = cache === null || cache.admitsDisplay(cache.display());
  const disclosureCurrent = displayAdmitted && hasCurrentDisclosure(state, options, contextEpoch);
  const controls = actions(state, dispatch, options, ownerVerified);
  const requestedReview = useRef<{
    context: typeof state.disclosed.context;
    previous: typeof state.disclosed.caseObservation;
  } | null>(null);
  useEffect(() => {
    const requested = requestedReview.current;
    if (requested === null) {
      return;
    }
    if (!ownerVerified || requested.context !== state.disclosed.context) {
      requestedReview.current = null;
      return;
    }
    const current = state.disclosed.caseObservation;
    if (state.disclosed.read !== null || current === requested.previous) {
      return;
    }
    requestedReview.current = null;
    const offered = operationActions(current === null ? [] : documentActions(current)).find(
      (action) => action.task === state.draft.entry.kind && action.blocked === null,
    );
    if (offered !== undefined) {
      controls.discard(false, state.draft.entry.kind, state.draft.values, offered.binding, offered);
    }
  }, [controls, ownerVerified, state]);

  return {
    ...view,
    ...transfer,
    task: operationEntry(state.draft.entry),
    bindingSource: state.draft.binding,
    affordance: currentAffordance(state, options),
    ownerVerified,
    ...controls,
    refreshPrecondition: () => {
      if (!ownerVerified || view.busy || view.priorUncertain) {
        return;
      }
      requestedReview.current = {
        context: state.disclosed.context,
        previous: state.disclosed.caseObservation,
      };
      controls.revalidateDisclosure();
    },
    preview: () => (ownerVerified ? controls.preview() : Promise.resolve()),
    execute: () => (ownerVerified ? controls.execute() : Promise.resolve()),
    confirm: (value: boolean) => {
      if (ownerVerified && disclosureCurrent) {
        dispatch({
          type: "CONFIRM",
          value,
        });
      }
    },
    captureDateEntry: (
      path: string,
      canonical: string,
      parts: ReadonlyArray<DateEntryPart> | null,
    ) => {
      if (ownerVerified && disclosureCurrent) {
        dispatch({
          type: "DATE_ENTRY",
          path,
          canonical,
          parts,
        });
      }
    },
    disclosureCurrent,
    ...caseDisclosure(state, disclosureCurrent),
    revalidating: state.disclosed.read !== null,
    canRevalidateCase: options.subject !== "PEOPLE" && options.current !== null,
    review: disclosureCurrent ? view.review : null,
    receipt: disclosureCurrent ? view.receipt : null,
    contextChanged: state.draft.target !== target,
  };
};
export type OperationModel = ReturnType<typeof useOperation>;

import { changeConsequence } from "../../protocol/delivery";
import { useEffect, useLayoutEffect, useRef, useState, type Ref, type RefObject } from "react";
import {
  type Affordance,
  type HumanDocument,
  type SessionTerminationScope,
  taskDefinitions,
} from "@contracts/client";
import {
  apiEndpoints,
  resultNotice,
  type ApiResult,
  type ServiceResponse,
} from "../../api/service";
import {
  useAskPrivately,
  useKeptAnswer,
  useViewNotice,
  type AskPrivately,
  type PrivateAnswer,
} from "../../hooks/usePrivateAnswer";
import { accessNotice, isDisclosureRefused } from "../../api/outcomes";
import { useRequesterDocument } from "../../hooks/useRequesterContext";
import { useEndpoint } from "../../hooks/useEndpoint";
import { useEndpointCache } from "../../hooks/EndpointProvider";
import { useSessionContext } from "../../session/SessionContext";
import { usePresentation } from "../../presentation/context";
import { renderCatalogKey } from "../../presentation/messages";
import { NoticeView } from "../../presentation/Message";
import type { Notice, OpenNotice } from "../../protocol/notices";
import { guardedDeparture } from "../../routing/navigation";
import {
  clearTermination,
  couldReclaimTermination,
  expiredAt,
  recoveryFor,
  retainTermination,
  retiredAt,
  terminationScope,
  TerminationCapacityError,
  type TerminationAttempt,
} from "./terminationRecovery";
import { operationId } from "../../operation/operationId";
import { Button } from "../../ui/Button";
import { Dialog } from "../../ui/Dialog";
import { restoreLostFocus } from "../../ui/dialog-focus";
import { ScreenView } from "../../ui/ScreenView";

type SessionAction = Extract<
  Affordance,
  {
    readonly task:
      typeof apiEndpoints.terminateOwnSessions | typeof apiEndpoints.terminatePersonSessions;
  }
>;
/** What a command does to whom. It names no private fact, so an open dialog may keep it. */
type Offer = Readonly<{
  task: SessionAction["task"];
  labelId: string;
  /** The account whose sessions end, or null for the person's own. */
  actorId: string | null;
  available: boolean;
}>;
const sessionOffer = ({ task, labelId, blocked, binding: { request } }: SessionAction): Offer => ({
  task,
  labelId,
  actorId: request.command === apiEndpoints.terminateOwnSessions ? null : request["input:actorId"],
  available: blocked === null,
});
const sessionAction = (action: Affordance): action is SessionAction =>
  action.task === apiEndpoints.terminateOwnSessions ||
  action.task === apiEndpoints.terminatePersonSessions;
const sendTermination = (
  ask: AskPrivately,
  offer: Offer,
  attempt: TerminationAttempt,
  mode: "cut" | "settle" | "retirement",
  signal: AbortSignal,
) => {
  const input = {
    "input:operationId": attempt.id,
    ...(mode === "settle" ? { "input:settleOnly": true } : {}),
    ...(mode === "retirement" ? { "input:confirmRetirement": true } : {}),
  };
  return offer.actorId === null
    ? ask(apiEndpoints.terminateOwnSessions, input, signal, attempt.installationId)
    : ask(
        apiEndpoints.terminatePersonSessions,
        { ...input, "input:actorId": offer.actorId },
        signal,
        attempt.installationId,
      );
};
type Reply = ApiResult<
  ServiceResponse<
    typeof apiEndpoints.terminateOwnSessions | typeof apiEndpoints.terminatePersonSessions
  >
>;
/** The outcome alone. Its document and the server's reason are kept apart, each for its own time. */
type Feedback = { kind: "completed"; self: boolean } | { kind: "unknown" } | { kind: "failed" };
type Phase =
  | { kind: "idle" }
  | {
      kind: "confirming";
      attempt: TerminationAttempt;
      resume: boolean;
      problem?: PreparationProblem;
    }
  | { kind: "pending" }
  | { kind: "answered"; feedback: Feedback; attempt: TerminationAttempt };
const feedbackFor = (result: Reply): Feedback => {
  if (result.kind !== "outcome") {
    return changeConsequence(result).mayHaveRecorded ? { kind: "unknown" } : { kind: "failed" };
  }
  const { outcome } = result.value;
  switch (outcome.kind) {
    case "SUCCEEDED":
      return { kind: "completed", self: outcome.self };
    case "RETIREMENT_CONFIRMED":
    case "OUTCOME_UNKNOWN":
      return { kind: "unknown" };
    case "REJECTED":
    case "FAILED":
      return { kind: "failed" };
  }
};
const feedbackDocument = (result: Reply | null): HumanDocument | null => {
  if (result?.kind !== "outcome") {
    return null;
  }
  const { outcome } = result.value;
  return "document" in outcome ? outcome.document : null;
};
const dialogOpen = (phase: Phase) => {
  switch (phase.kind) {
    case "idle":
      return false;
    case "answered":
      return phase.feedback.kind !== "completed";
    case "confirming":
    case "pending":
      return true;
  }
};
const FeedbackView = ({
  feedback,
  document,
  notice,
}: {
  feedback: Feedback;
  document: HumanDocument | null;
  notice: Notice | null;
}) => {
  const p = usePresentation();
  if (feedback.kind === "failed") {
    return notice === null ? null : (
      <p role="alert">
        <NoticeView value={notice} />
      </p>
    );
  }
  if (document !== null) {
    return <ScreenView view={document.screen} timeZone="UTC" />;
  }
  // Its facts have left the page. What happened may still be said.
  return feedback.kind === "completed" ? (
    <p role="status">{p.text("label.sessionsTerminated")}</p>
  ) : (
    <p role="alert">
      <NoticeView value={{ kind: "client", reason: "sessionTerminationUnconfirmed" }} />
    </p>
  );
};
type Props = {
  /** Null while no answer is shown. An open dialog waits for the next one. */
  actions: ReadonlyArray<Affordance> | null;
  scope?: SessionTerminationScope | undefined;
  disabled?: boolean;
  onDisclosureRefused?: ((notice?: OpenNotice) => void) | undefined;
};
type ActionProps = {
  offer: Offer;
  scope: SessionTerminationScope;
  /** The answer that offers the command is on the page. */
  shown: boolean;
  disabled: boolean;
  onDisclosureRefused: Props["onDisclosureRefused"];
};

type PreparationProblem = "unavailable" | "mismatch" | "expired" | "outsideWindow";
type Observation =
  { kind: "observed"; scope: SessionTerminationScope } | { kind: "unavailable" | "mismatch" };

const targetObserved = async (
  ask: AskPrivately,
  attempt: TerminationAttempt,
  signal: AbortSignal,
): Promise<"match" | "mismatch" | "unavailable"> => {
  if (attempt.target === "self") {
    return "match";
  }
  const answer = await ask(
    apiEndpoints.peopleGrants,
    { actorId: attempt.target, limit: 1 },
    signal,
    attempt.installationId,
  );
  return answer.read((result) => {
    if (result.kind !== "outcome" || result.value.outcome.kind === "FAILED") {
      return "unavailable" as const;
    }
    if (result.value.outcome.kind !== "SUCCEEDED") {
      return "mismatch" as const;
    }
    const { document } = result.value.outcome;
    const matches =
      document.subject.kind === "PERSON" &&
      document.subject.actorId === attempt.target &&
      document.actions.some(
        (action) =>
          action.task === apiEndpoints.terminatePersonSessions &&
          action.blocked === null &&
          action.binding.request["input:actorId"] === attempt.target,
      );
    return matches ? ("match" as const) : ("mismatch" as const);
  });
};

const observeTerminationScope = async (
  ask: AskPrivately,
  attempt: TerminationAttempt,
  signal: AbortSignal,
): Promise<Observation> => {
  const answer = await ask(apiEndpoints.context, {}, signal, attempt.installationId);
  const failure = answer.read((result) => {
    if (result.kind === "outcome" && result.value.outcome.kind === "SUCCEEDED") {
      return null;
    }
    return result.kind === "hostFailure" && result.failure.code === "INSTALLATION_MISMATCH"
      ? ("mismatch" as const)
      : ("unavailable" as const);
  });
  if (failure !== null) {
    return { kind: failure };
  }
  const scope = answer.read((result) =>
    result.kind === "outcome" &&
    result.value.outcome.kind === "SUCCEEDED" &&
    result.value.outcome.document.subject.kind === "REQUESTER"
      ? result.value.outcome.document.subject.terminationScope
      : undefined,
  );
  if (
    scope?.installationId !== attempt.installationId ||
    scope.requesterKey !== attempt.requesterKey
  ) {
    return { kind: "mismatch" };
  }
  const target = await targetObserved(ask, attempt, signal);
  if (target !== "match") {
    return { kind: target };
  }
  return { kind: "observed", scope };
};

const publish = (attempt: TerminationAttempt, cutoff: string | null) => {
  try {
    retainTermination(attempt, cutoff);
    return "ready";
  } catch (error) {
    return error instanceof TerminationCapacityError ? "capacity" : "unavailable";
  }
};

const resumeStatus = (
  attempt: TerminationAttempt,
  scope: SessionTerminationScope,
): PreparationProblem | "ready" => {
  const stored = recoveryFor(attempt, scope.retirementCutoff);
  if (stored.kind === "unavailable") {
    return "unavailable";
  }
  if (!stored.attempts.some((saved) => saved.id === attempt.id)) {
    return "mismatch";
  }
  if (retiredAt(attempt.id, scope.retirementCutoff)) {
    return "expired";
  }
  return expiredAt(attempt.id, scope.observedAt) ? "outsideWindow" : "ready";
};

const reclaimTermination = async (
  attempt: TerminationAttempt,
  scope: SessionTerminationScope,
  observe: () => Promise<Observation>,
  confirmRetirement: () => Promise<boolean>,
) => {
  if (!couldReclaimTermination(attempt, scope.observedAt) || !(await confirmRetirement())) {
    return { status: "unavailable", scope } as const;
  }
  const committed = await observe();
  if (committed.kind !== "observed") {
    return { status: committed.kind, scope } as const;
  }
  const published = publish(attempt, committed.scope.retirementCutoff);
  return {
    status: published === "capacity" ? "unavailable" : published,
    scope: committed.scope,
  } as const;
};

const prepareTermination = async (
  attempt: TerminationAttempt,
  resume: boolean,
  scope: SessionTerminationScope,
  observe: () => Promise<Observation>,
  confirmRetirement: () => Promise<boolean>,
) => {
  if (!resume) {
    const prepared = publish(attempt, scope.retirementCutoff);
    if (prepared !== "capacity") {
      return { status: prepared, scope } as const;
    }
  }
  const observation = await observe();
  if (observation.kind !== "observed") {
    return { status: observation.kind, scope } as const;
  }
  const confirmed = observation.scope;
  if (resume) {
    return { status: resumeStatus(attempt, confirmed), scope: confirmed } as const;
  }

  const prepared = publish(attempt, confirmed.retirementCutoff);
  return prepared === "capacity"
    ? reclaimTermination(attempt, confirmed, observe, confirmRetirement)
    : ({ status: prepared, scope: confirmed } as const);
};

const keepsAttempt = (feedback: Feedback, resume: boolean) =>
  feedback.kind === "unknown" || (resume && feedback.kind === "failed");

const useTerminationRequest = (
  offer: Offer,
  key: string,
  onDisclosureRefused: Props["onDisclosureRefused"],
) => {
  const session = useSessionContext();
  const cache = useEndpointCache();
  const ask = useAskPrivately();
  const credential = session.state.kind === "authenticated" ? session.state.token : "";
  const inFlight = useRef<{ key: string; controller: AbortController } | null>(null);
  const owner = useRef(key);
  useLayoutEffect(() => {
    owner.current = key;
  }, [key]);
  useEffect(
    () => () => {
      if (inFlight.current?.key === key) {
        inFlight.current.controller.abort();
      }
    },
    [key],
  );

  const observeReply = (answer: PrivateAnswer<Reply>, feedback: Feedback, resume: boolean) => {
    if (answer.read(isDisclosureRefused)) {
      cache?.invalidate();
      onDisclosureRefused?.(answer.read((result) => accessNotice(resultNotice(result))));
      if (answer.read((result) => result.kind) === "hostFailure") {
        void session.refresh();
      }
    }
    if (feedback.kind === "completed" && !resume) {
      if (feedback.self) {
        session.refreshAfterTermination(session.state.epoch);
      }
      cache?.invalidate();
    }
  };

  return async (attempt: TerminationAttempt, resume: boolean, scope: SessionTerminationScope) => {
    if (inFlight.current !== null || credential === "") {
      return null;
    }
    const controller = new AbortController();
    inFlight.current = { key, controller };
    const current = () => !controller.signal.aborted && owner.current === key;
    const observe = async (): Promise<Observation> => {
      const observation = await observeTerminationScope(ask, attempt, controller.signal);
      return current() ? observation : { kind: "mismatch" };
    };
    // Retirement uses the same action authority and ordering without issuing a cut.
    const confirmRetirement = async () => {
      const answer = await sendTermination(ask, offer, attempt, "retirement", controller.signal);
      return (
        current() &&
        answer.read(
          (result: Reply) =>
            result.kind === "outcome" && result.value.outcome.kind === "RETIREMENT_CONFIRMED",
        )
      );
    };
    const prepared = await prepareTermination(attempt, resume, scope, observe, confirmRetirement);
    if (!current()) {
      inFlight.current = null;
      return null;
    }
    if (prepared.status !== "ready") {
      inFlight.current = null;
      return {
        kind: "blocked" as const,
        scope: prepared.scope,
        problem: prepared.status,
      };
    }
    const answer: PrivateAnswer<Reply> = await sendTermination(
      ask,
      offer,
      attempt,
      resume ? "settle" : "cut",
      controller.signal,
    );
    inFlight.current = null;
    if (!current()) {
      return null;
    }
    const feedback = answer.read(feedbackFor);
    return {
      kind: "replied" as const,
      scope: prepared.scope,
      feedback,
      answer,
      observe: () => {
        observeReply(answer, feedback, resume);
      },
    };
  };
};

const useTermination = ({ offer, scope, shown, disabled, onDisclosureRefused }: ActionProps) => {
  const { state: session } = useSessionContext();
  const lane = terminationScope(scope, offer.actorId ?? "self");
  const key = `${session.epoch}:${JSON.stringify(lane)}`;
  const [state, setState] = useState<{ key: string; phase: Phase }>({
    key,
    phase: { kind: "idle" },
  });
  const [storageFailed, setStorageFailed] = useState(false);
  const phase: Phase = state.key === key ? state.phase : { kind: "idle" };
  const [observation, setObservation] = useState({ key, base: scope.observedAt, scope });
  const currentScope =
    observation.key === key && observation.base === scope.observedAt ? observation.scope : scope;
  const recovery = recoveryFor(lane, currentScope.retirementCutoff);
  const {
    attempts: recovered,
    other,
    damaged,
  } = recovery.kind === "available" ? recovery : { attempts: [], other: false, damaged: false };
  const expired = (attempt: TerminationAttempt) =>
    retiredAt(attempt.id, currentScope.retirementCutoff);
  const outsideWindow = (attempt: TerminationAttempt) =>
    !expired(attempt) && expiredAt(attempt.id, currentScope.observedAt);
  const busy = phase.kind === "pending";
  const ready = shown && !disabled && !busy && offer.available && recovery.kind === "available";
  const send = useTerminationRequest(offer, key, onDisclosureRefused);
  const kept = useKeptAnswer<Reply>();
  const notice = useViewNotice(shown);
  const change = (next: Phase) => {
    setState({ key, phase: next });
  };
  const close = () => {
    kept.drop();
    notice.drop();
    change({ kind: "idle" });
  };
  const open = (attempt?: TerminationAttempt) => {
    change({
      kind: "confirming",
      attempt: attempt ?? { ...lane, id: operationId() },
      resume: attempt !== undefined,
    });
  };
  const forget = (attempt: TerminationAttempt) => {
    if (expired(attempt)) {
      try {
        clearTermination(attempt);
        close();
      } catch {
        setStorageFailed(true);
      }
    }
  };
  const confirm = async (attempt: TerminationAttempt, resume: boolean) => {
    if (!ready) {
      return;
    }
    kept.drop();
    notice.drop();
    change({ kind: "pending" });
    const result = await send(attempt, resume, currentScope);
    if (result === null) {
      return;
    }
    setObservation({ key, base: scope.observedAt, scope: result.scope });
    if (result.kind === "blocked") {
      change({ kind: "confirming", attempt, resume, problem: result.problem });
      return;
    }
    if (!keepsAttempt(result.feedback, resume)) {
      try {
        clearTermination(attempt);
      } catch {
        setStorageFailed(true);
      }
    }
    kept.keep(result.answer);
    if (result.feedback.kind === "failed") {
      notice.keep(result.answer.derive(resultNotice));
    }
    change({ kind: "answered", feedback: result.feedback, attempt });
    result.observe();
  };
  return {
    shown,
    recovered,
    other,
    expired,
    outsideWindow,
    damaged,
    busy,
    ready,
    phase,
    document: phase.kind === "answered" ? feedbackDocument(kept.value) : null,
    notice: notice.value,
    open,
    close,
    confirm,
    forget,
    unavailable: storageFailed || recovery.kind === "unavailable",
  };
};

type TerminationModel = ReturnType<typeof useTermination>;

const SavedTermination = ({
  model,
  attempt,
}: {
  model: TerminationModel;
  attempt: TerminationAttempt;
}) => {
  const p = usePresentation();
  if (model.expired(attempt)) {
    return (
      <>
        <p role="status">{p.text("ui.terminationRecoveryExpired")}</p>
        <Button
          variant="secondary"
          isDisabled={model.busy}
          onPress={() => {
            model.forget(attempt);
          }}
        >
          {p.text("ui.forgetTermination")}
        </Button>
      </>
    );
  }
  return (
    <>
      {model.outsideWindow(attempt) ? (
        <p role="status">{p.text("ui.terminationOutsideWindow")}</p>
      ) : null}
      <Button
        variant="secondary"
        isDisabled={!model.ready}
        onPress={() => {
          model.open(attempt);
        }}
      >
        {p.text("ui.resumeTermination")}
      </Button>
    </>
  );
};

const SavedTerminations = ({ model }: { model: TerminationModel }) => {
  const [first] = model.recovered;
  if (first === undefined) {
    return null;
  }
  if (model.recovered.length === 1) {
    return <SavedTermination model={model} attempt={first} />;
  }
  return (
    <ul>
      {model.recovered.map((attempt) => (
        <li key={attempt.id}>
          <code>{attempt.id}</code>
          <SavedTermination model={model} attempt={attempt} />
        </li>
      ))}
    </ul>
  );
};

const TerminationChoices = ({
  model,
  label,
  startRef,
}: {
  model: TerminationModel;
  label: string;
  startRef: Ref<HTMLButtonElement>;
}) => {
  const p = usePresentation();
  const { recovered, other, damaged, ready, unavailable, open } = model;
  const startsNew = recovered.length > 0 || other || damaged;
  return (
    <>
      <SavedTerminations model={model} />
      {other && recovered.length === 0 ? (
        <p role="status">{p.text("ui.terminationScopeMismatch")}</p>
      ) : null}
      {damaged ? <p role="status">{p.text("ui.terminationRecoveryDamaged")}</p> : null}
      {unavailable ? <p role="alert">{p.text("ui.recoveryListingUnavailable")}</p> : null}
      <Button
        ref={startRef}
        variant="secondary"
        isDisabled={!ready}
        onPress={() => {
          open();
        }}
      >
        {startsNew ? p.text("ui.newTermination") : label}
      </Button>
    </>
  );
};

const confirmationFor = (phase: Phase) => {
  switch (phase.kind) {
    case "confirming":
      return phase;
    case "answered":
      return phase.feedback.kind === "unknown" ? { attempt: phase.attempt, resume: true } : null;
    default:
      return null;
  }
};

const preparationMessage = (phase: Phase) => {
  if (phase.kind !== "confirming") {
    return undefined;
  }
  switch (phase.problem) {
    case "expired":
      return "ui.terminationRecoveryExpired";
    case "outsideWindow":
      return "ui.terminationOutsideWindow";
    case "mismatch":
      return "ui.terminationScopeMismatch";
    case "unavailable":
      return "ui.recoveryListingUnavailable";
    default:
      return undefined;
  }
};

const PreparationNotice = ({ phase }: { phase: Phase }) => {
  const p = usePresentation();
  const problem = preparationMessage(phase);
  return problem === undefined ? null : <p role="alert">{p.text(problem)}</p>;
};

const TerminationMeaning = ({
  model,
  meaningId,
}: {
  model: TerminationModel;
  meaningId: string;
}) => {
  const p = usePresentation();
  const confirmation = confirmationFor(model.phase);
  return (
    <>
      <p>
        {confirmation?.resume === true
          ? p.text("ui.resumeTerminationDescription")
          : renderCatalogKey(p, meaningId)}
      </p>
      {confirmation?.resume === false && model.recovered.length > 0 ? (
        <p>{p.text("ui.newTerminationDescription")}</p>
      ) : null}
      <PreparationNotice phase={model.phase} />
      {model.shown ? null : <p role="status">{p.text("ui.loading")}</p>}
    </>
  );
};

const TerminationDialog = ({
  model,
  label,
  meaningId,
  startRef,
}: {
  model: TerminationModel;
  label: string;
  meaningId: string;
  startRef: RefObject<HTMLButtonElement | null>;
}) => {
  const p = usePresentation();
  const heading = useRef<HTMLElement | null>(null);
  const { shown, phase, busy, expired, ready, close, confirm } = model;
  const feedback = phase.kind === "answered" ? phase.feedback : null;
  const confirmation = confirmationFor(phase);
  const settlement = confirmation?.resume === true;
  const enabled = ready && confirmation !== null && !(settlement && expired(confirmation.attempt));
  const commit = () => {
    if (confirmation !== null) {
      guardedDeparture(() => {
        // The confirmation button is disabled during dispatch. Keep keyboard focus in the dialog.
        heading.current?.focus();
        void confirm(confirmation.attempt, confirmation.resume);
      });
    }
  };
  const onOpenChange = (open: boolean) => {
    if (!open && !busy) {
      close();
      restoreLostFocus(() => startRef.current);
    }
  };

  return (
    <Dialog
      title={label}
      headingRef={(element) => {
        heading.current = element;
      }}
      closeLabel={p.text("ui.close")}
      isOpen={dialogOpen(phase)}
      isDismissable={!busy}
      onOpenChange={onOpenChange}
      footer={
        <Button isDisabled={shown && !enabled} isWaiting={!shown} onPress={commit}>
          {settlement ? p.text("ui.resumeTermination") : label}
        </Button>
      }
    >
      <TerminationMeaning model={model} meaningId={meaningId} />
      {feedback === null ? null : (
        <FeedbackView feedback={feedback} document={model.document} notice={model.notice} />
      )}
    </Dialog>
  );
};

const TerminationAction = (props: ActionProps) => {
  const model = useTermination(props);
  const p = usePresentation();
  const start = useRef<HTMLButtonElement>(null);
  const definition = taskDefinitions.find((value) => value.id === props.offer.task)!;
  const label = renderCatalogKey(p, props.offer.labelId);
  return (
    <>
      {props.shown ? <TerminationChoices model={model} label={label} startRef={start} /> : null}
      {model.phase.kind === "answered" && model.phase.feedback.kind === "completed" ? (
        <FeedbackView
          feedback={model.phase.feedback}
          document={model.document}
          notice={model.notice}
        />
      ) : null}
      <TerminationDialog
        model={model}
        label={label}
        meaningId={definition.meaningId}
        startRef={start}
      />
    </>
  );
};

export const BrowserSessionCommands = ({
  actions,
  scope,
  disabled = false,
  onDisclosureRefused,
}: Props) => {
  const requester = useRequesterDocument();
  const admitted = scope ?? requester?.subject.terminationScope;
  const current =
    actions === null || admitted === undefined
      ? null
      : { scope: admitted, offers: actions.filter(sessionAction).map(sessionOffer) };
  const [kept, setKept] = useState(current);
  if (current !== null && JSON.stringify(current) !== JSON.stringify(kept)) {
    setKept(current);
  }
  const offered = current ?? kept;
  return offered?.offers.map((offer) => (
    <TerminationAction
      key={offer.task}
      offer={offer}
      scope={offered.scope}
      shown={current !== null}
      disabled={disabled}
      onDisclosureRefused={onDisclosureRefused}
    />
  ));
};
export const OwnBrowserSessions = () => {
  const supplied = useRequesterDocument();
  const context = useEndpoint(apiEndpoints.context, {}, supplied === null);
  const outcome = context.value?.outcome;
  const document = supplied ?? (outcome?.kind === "SUCCEEDED" ? outcome.document : null);
  return (
    <BrowserSessionCommands
      actions={document?.actions ?? null}
      scope={document?.subject.kind === "REQUESTER" ? document.subject.terminationScope : undefined}
    />
  );
};

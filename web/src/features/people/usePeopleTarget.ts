import { objectIdentity } from "../../utils/objectIdentity";
import { principalCreationTask } from "../../operation/metadata";
import { grantFields } from "../../operation/grantTargetDraft";
import { useEndpointCache } from "../../hooks/EndpointProvider";
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { useKeptAnswer, type PrivateAnswer } from "../../hooks/usePrivateAnswer";
import { taskDefinitions, type Principal } from "@contracts/client";
import type { PersonDocument } from "../../protocol/types";

import {
  allActions,
  documentActions,
  initialAffordanceValues,
  operationActions,
  type OperationAffordance,
} from "../../operation/affordances";
import { useCredential, useSessionContext } from "../../session/SessionContext";
import { useContentRoute } from "../../hooks/SettingsDetourContext";
import type { OperationModel } from "../../operation/useOperation";

type Snapshot = {
  key: string;
  document: PersonDocument;
  actions: ReadonlyArray<OperationAffordance>;
};
/** The chosen task alone. Its control is looked up in the current answer when it is used. */
type Intent = { epoch: string; actorId: string; task: string };
const retained = (model: OperationModel) => model.protectsIntent;
export const boundActor = (model: OperationModel) =>
  "actorId" in model.bindingSource ? model.bindingSource.actorId : undefined;
/** The person that the address selects, once an answer may show them. */
export const useActorDisclosure = (revision: number, available: boolean) => {
  const credential = useCredential();
  const { epoch: sessionEpoch } = useSessionContext().state;
  const route = useContentRoute();
  const actorId = route.screen === "people" && route.actorId !== "" ? route.actorId : null;
  const epoch = `${sessionEpoch}:${credential}:${revision}`;
  const key = `${epoch}:${actorId ?? ""}`;
  const current = useRef({ key, available });
  useLayoutEffect(() => {
    current.current = { key, available };
  }, [key, available]);
  const { value: document, answer, keep, drop } = useKeptAnswer<PersonDocument>();
  const [observedKey, setObservedKey] = useState(key);
  const observed = available && observedKey === key ? document : null;
  useLayoutEffect(() => {
    if (answer !== null && observed === null) {
      drop();
    }
  }, [answer, observed, drop]);
  const source = useMemo<Snapshot | null>(
    () =>
      observed === null
        ? null
        : { key, document: observed, actions: operationActions(allActions(observed)) },
    [key, observed],
  );
  const observe = useCallback(
    (person: PrivateAnswer<PersonDocument>) => {
      if (
        current.current.key === key &&
        current.current.available &&
        person.read(({ subject }) => subject.actorId) === actorId
      ) {
        setObservedKey(key);
        keep(person);
      }
    },
    [key, actorId, keep],
  );
  return { source, epoch, actorId, observe, selectionCurrent: actorId === null || source !== null };
};
const admissionIsBound = (model: OperationModel, principal: Principal | null) =>
  principal !== null &&
  model.task.creates &&
  model.values["input:principal.kind"] === principal.kind &&
  model.values["input:principal.issuer"] === principal.issuer &&
  model.values["input:principal.subject"] === principal.subject;
const needsAccount = (kind: string) => {
  const task = taskDefinitions.find((candidate) => candidate.id === kind);
  return task?.kind === "OPERATION" && task.subject === "PEOPLE" && !task.creates;
};
const targetMode = (actorId: string | null, fixed: boolean, model: OperationModel) => {
  if (actorId === null) {
    return "list" as const;
  }
  if (fixed) {
    return "bound" as const;
  }
  return retained(model) ? ("retained" as const) : ("unbound" as const);
};
const discardAction = (
  model: OperationModel,
  action: OperationAffordance,
  acknowledged = false,
  values = initialAffordanceValues(action),
  binding = action.binding,
) => {
  model.discard(acknowledged, action.task, values, binding, action);
};
const adopt = (model: OperationModel, action: OperationAffordance) => {
  model.discard(false, action.task, initialAffordanceValues(action), action.binding, action);
};
const matchesFixedInputs = (
  selected: OperationAffordance | undefined,
  candidate: OperationAffordance,
  values: Parameters<typeof grantFields>[0],
) => {
  const authored = grantFields(values);
  const seeds = initialAffordanceValues(candidate);
  const editable = new Set<string>(candidate.editable);
  const fixed =
    selected === undefined
      ? []
      : Object.keys(initialAffordanceValues(selected)).filter(
          (key) => !new Set<string>(selected.editable).has(key),
        );
  return (
    fixed.every(
      (key) => !editable.has(key) && Object.hasOwn(seeds, key) && seeds[key] === authored[key],
    ) && Object.entries(seeds).every(([key, value]) => editable.has(key) || authored[key] === value)
  );
};
const preparedId = (model: OperationModel) => model.prepared?.input.operationId ?? null;
const sameFreshTarget = (
  model: OperationModel,
  request: { actorId: string; task: string; preparedId: string | null },
) =>
  !model.priorUncertain &&
  boundActor(model) === request.actorId &&
  model.entry.kind === request.task &&
  preparedId(model) === request.preparedId;
/**
 * A refusal took the control that an account's form was opened with. The page's next answer about
 * that account supplies the same action again, and the form goes on with what the person entered.
 */
const useReleasedAccountForm = (
  model: OperationModel,
  { source, actorId }: { source: Snapshot | null; actorId: string | null },
  available: boolean,
  onWithdrawn: () => void,
) => {
  useEffect(() => {
    const bound = boundActor(model);
    if (!model.isReleased || bound === undefined || model.busy || model.priorUncertain) {
      return;
    }
    if (actorId !== bound) {
      model.discard(false, principalCreationTask().id, {});
      return;
    }
    if (source === null || !available) {
      return;
    }
    const action = source.actions.find(
      (candidate) =>
        candidate.task === model.entry.kind &&
        candidate.blocked === null &&
        matchesFixedInputs(undefined, candidate, model.values),
    );
    if (action === undefined) {
      model.discard(false, principalCreationTask().id, {});
      onWithdrawn();
    } else {
      model.grantAccess(action);
    }
  }, [model, source, actorId, available, onWithdrawn]);
};
/**
 * The person chooses an action together with its account. The page's current answer about that very
 * account supplies the control. Without one nothing starts.
 */
const useChosenAction = (model: OperationModel, source: Snapshot | null, epoch: string) => {
  const [intent, setIntent] = useState<Intent | null>(null);
  /** Where the question left because the account stopped offering what the person chose. */
  const [lapsedOn, setLapsedOn] = useState<string | null>(null);
  const { pendingDiscard: next, requestDiscard } = model;
  const shown = source?.document.subject.actorId;
  const action = (task: string) => {
    const asked = intent?.epoch === epoch && intent.task === task ? intent.actorId : undefined;
    const actorId = intent === null ? boundActor(model) : asked;
    return actorId === undefined || actorId !== shown
      ? undefined
      : source?.actions.find((candidate) => candidate.task === task);
  };
  const choose = (actorId: string | undefined, task: string) => {
    setLapsedOn(null);
    setIntent(actorId === undefined ? null : { epoch, actorId, task });
    requestDiscard(task);
  };
  const canStart = next === null || !needsAccount(next) || action(next) !== undefined;
  // The account no longer offers what the person chose, so there is nothing left to confirm.
  const lapsed = !canStart && shown === intent?.actorId ? shown : undefined;
  if (lapsed !== undefined && lapsedOn !== lapsed) {
    setLapsedOn(lapsed);
  }
  useEffect(() => {
    if (lapsed !== undefined) {
      requestDiscard(null);
    }
  }, [lapsed, requestDiscard]);
  return {
    action,
    canStart,
    choose,
    lapsed: lapsedOn !== null && lapsedOn === shown,
    forget: () => {
      setIntent(null);
    },
    request: (kind: string | null) => {
      if (kind !== null && needsAccount(kind)) {
        choose(boundActor(model), kind);
      } else {
        setIntent(null);
        requestDiscard(kind);
      }
    },
  };
};
export const usePeopleTarget = (
  model: OperationModel,
  { source, epoch, actorId, observe, selectionCurrent }: ReturnType<typeof useActorDisclosure>,
  available: boolean,
  admissionPrincipal: Principal | null,
  onWithdrawn: () => void,
) => {
  useReleasedAccountForm(model, { source, actorId }, available, onWithdrawn);
  const cache = useEndpointCache();
  const freshReview = useRef<{
    epoch: string;
    actorId: string;
    answer: number;
    task: string;
    preparedId: string | null;
  } | null>(null);
  useEffect(() => {
    const request = freshReview.current;
    if (request === null) {
      return;
    }
    if (request.epoch !== epoch || actorId !== request.actorId) {
      freshReview.current = null;
      return;
    }
    if (!available || model.masked) {
      return;
    }
    if (!sameFreshTarget(model, request)) {
      freshReview.current = null;
      return;
    }
    if (source === null || objectIdentity(source.document) === request.answer) {
      return;
    }
    freshReview.current = null;
    const action = source.actions.find(
      (candidate) =>
        candidate.task === model.entry.kind &&
        candidate.blocked === null &&
        matchesFixedInputs(model.affordance, candidate, model.values),
    );
    if (action === undefined) {
      model.discard(false, principalCreationTask().id, {});
      onWithdrawn();
    } else {
      model.discard(false, action.task, model.values, action.binding, action);
    }
  }, [available, epoch, actorId, model, source, onWithdrawn]);
  const chosen = useChosenAction(model, source, epoch);
  const admissionBound = admissionIsBound(model, admissionPrincipal);
  const actorBound =
    source !== null && boundActor(model) === source.document.subject.actorId && !model.task.creates;
  const fixed = admissionBound || actorBound;
  const seeded = useRef<string | null>(null);
  const recommended =
    source === null
      ? undefined
      : operationActions(
          source.document.screen.regions
            .filter((region) => region.role === "RECOMMENDATION")
            .flatMap((region) => region.actions ?? []),
        ).find((action) => action.blocked === null);
  useEffect(() => {
    if (retained(model) || model.busy || model.masked || fixed) {
      return;
    }
    if (source !== null && recommended !== undefined) {
      seeded.current = source.key;
      adopt(model, recommended);
    } else if (source === null && seeded.current !== null && model.phase !== "RECORDED") {
      seeded.current = null;
      if (boundActor(model) !== undefined) {
        model.discard(false, principalCreationTask().id, {});
      }
    }
  }, [model, source, recommended, fixed]);
  const begin = (action: OperationAffordance) => {
    if (source === null || !source.actions.includes(action) || model.busy) {
      return;
    }
    if (retained(model)) {
      chosen.choose(source.document.subject.actorId, action.task);
    } else {
      adopt(model, action);
    }
  };
  const discard: OperationModel["discard"] = (acknowledged, kind, values, binding, explicit) => {
    const action = explicit ?? (kind === undefined ? recommended : chosen.action(kind));
    if (action !== undefined) {
      discardAction(model, action, acknowledged, values, binding);
    } else if (kind === undefined || !needsAccount(kind)) {
      model.discard(acknowledged, kind, values, binding);
    }
    chosen.forget();
  };
  return {
    model: {
      ...model,
      discard,
      requestDiscard: chosen.request,
      refreshPrecondition: () => {
        if (source !== null && actorBound && available && !model.busy && !model.priorUncertain) {
          freshReview.current = {
            epoch,
            actorId: source.document.subject.actorId,
            answer: objectIdentity(source.document),
            task: model.entry.kind,
            preparedId: preparedId(model),
          };
          cache?.invalidate();
        }
      },
    },
    canStartNext: chosen.canStart,
    /** The account shown stopped offering what the person was asked about. */
    lapsed: chosen.lapsed,
    begin,
    admissionBound,
    selectionCurrent,
    observe,
    offered: source?.actions.map((action) => action.task) ?? [],
    /** Null while no answer about the account is shown. */
    actions: source === null ? null : documentActions(source.document),
    person: actorBound ? source.document : null,
    mode: targetMode(actorId, fixed, model),
  };
};
export type PeopleTarget = ReturnType<typeof usePeopleTarget>;

import { replyKinds } from "@contracts/client";
import type { HumanDocument } from "@contracts/client";
import {
  apiEndpoints,
  requestEndpoint,
  resultNotice,
  type ApiResult,
  type EndpointOutcome,
} from "../api/service";
import { localNotice } from "../protocol/notices";
import { allActions, operationActions, type OperationAffordance } from "./affordances";
import { sameChild } from "./operationConflict";
import { hasDocumentSubject } from "../protocol/types";

import { isDisclosureRefused } from "../api/outcomes";
import type { Renewal, OperationEffect, ConflictObservation } from "./operationTypes";
type Effect = Pick<
  Extract<OperationEffect, { kind: "READ_CONFLICT" }>,
  "identity" | "conflictId" | "source" | "target" | "minimumRevision"
>;
type Failed = { kind: "failed"; reply: ApiResult<EndpointOutcome> };
type Result = { kind: "observed"; value: ConflictObservation } | Failed;
const incomplete: Failed = {
  kind: "failed",
  reply: { kind: "deliveryFailure", notice: localNotice("incomplete") },
};

const matchingAction = (effect: Effect, document: HumanDocument) => {
  const { task, binding } = effect.source.prepared.input;
  return operationActions(allActions(document)).find(
    (action) =>
      action.task === task &&
      action.blocked === null &&
      action.binding.kind === binding.kind &&
      "target" in action.binding &&
      action.binding.target.kind === "ID" &&
      action.binding.target.caseId === effect.target.caseId &&
      sameChild(binding, action.binding),
  );
};

const reminderAction = async (
  effect: Effect,
  reminderId: string,
  signal: AbortSignal,
): Promise<OperationAffordance | undefined | Failed> => {
  const result = await requestEndpoint(
    apiEndpoints.reminderGet,
    effect.identity.credential,
    { target: effect.target, reminderId },
    signal,
  );
  if (result.kind !== "outcome" || result.value.outcome.kind !== replyKinds.SUCCEEDED) {
    return { kind: "failed", reply: result };
  }
  return matchingAction(effect, result.value.outcome.document);
};

const latestAction = (
  effect: Effect,
  current: ConflictObservation["current"],
  signal: AbortSignal,
) => {
  const { binding } = effect.source.prepared.input;
  if ("reminderId" in binding) {
    return reminderAction(effect, binding.reminderId, signal);
  }
  return matchingAction(effect, current);
};

const observe = async (
  effect: Effect,
  current: ConflictObservation["current"],
  signal: AbortSignal,
): Promise<Result> => {
  if (current.disclosure === "ERASED") {
    return { kind: "observed", value: { current, revision: null, latestSeeds: null } };
  }
  if (current.disclosure !== "CURRENT") {
    return incomplete;
  }
  const action = await latestAction(effect, current, signal);
  if (action !== undefined && "kind" in action) {
    return action;
  }
  const revision =
    action !== undefined && "expectedRevision" in action.binding
      ? action.binding.expectedRevision
      : null;
  return revision !== null && revision < effect.minimumRevision
    ? incomplete
    : { kind: "observed", value: { current, revision, latestSeeds: action?.seeds ?? null } };
};
const read = async (effect: Effect, signal: AbortSignal): Promise<Result> => {
  const result = await requestEndpoint(
    apiEndpoints.caseGet,
    effect.identity.credential,
    { target: effect.target },
    signal,
  );
  if (result.kind !== "outcome" || result.value.outcome.kind !== replyKinds.SUCCEEDED) {
    return { kind: "failed", reply: result };
  }
  const { document } = result.value.outcome;
  return hasDocumentSubject(document, "CASE") && document.subject.caseId === effect.target.caseId
    ? observe(effect, document, signal)
    : incomplete;
};
/** The latest state of a conflict's case. */
export const readConflict = async (effect: Effect, signal: AbortSignal): Promise<Renewal> => {
  const observation = await read(effect, signal);
  const common = { identity: effect.identity, conflictId: effect.conflictId };
  if (observation.kind === "observed") {
    return {
      answer: { type: "CONFLICT_OBSERVED", ...common, value: observation.value },
      failure: null,
    };
  }
  const { reply } = observation;
  const refused = isDisclosureRefused(reply);
  return {
    answer: { type: "CONFLICT_READ_FAILED", ...common, notice: resultNotice(reply), refused },
    failure: refused ? null : reply,
  };
};

import { replyKinds } from "@contracts/client";
import type { HumanDocument } from "@contracts/client";
import { apiEndpoints, requestEndpoint, resultNotice } from "../api/service";
import { allActions, operationActions, type OperationAffordance } from "./affordances";
import { sameChild } from "./operationConflict";
import { hasDocumentSubject } from "../protocol/types";

import { isDisclosureRefused } from "../api/outcomes";
import type {
  DirectAction,
  OperationAction,
  OperationEffect,
  ConflictObservation,
} from "./operationTypes";
type Effect = Extract<OperationEffect, { kind: "READ_CONFLICT" }>;
type Result =
  | { kind: "observed"; value: ConflictObservation }
  | {
      kind: "failed";
      notice: Extract<OperationAction, { type: "CONFLICT_READ_FAILED" }>["notice"];
      refused: boolean;
    };
type Failed = Extract<Result, { kind: "failed" }>;
const incomplete: Failed = {
  kind: "failed",
  notice: { kind: "local", reason: "incomplete" },
  refused: false,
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
    return { kind: "failed", notice: resultNotice(result), refused: isDisclosureRefused(result) };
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
export const readConflict = async (
  effect: Effect,
  reads: Map<string, AbortController>,
): Promise<DirectAction> => {
  const controller = new AbortController();
  reads.set(effect.identity.id, controller);
  const common = { identity: effect.identity, conflictId: effect.conflictId };
  try {
    const result = await requestEndpoint(
      apiEndpoints.caseGet,
      effect.identity.credential,
      { target: effect.target },
      controller.signal,
    );
    if (result.kind !== "outcome" || result.value.outcome.kind !== replyKinds.SUCCEEDED) {
      return {
        type: "CONFLICT_READ_FAILED",
        ...common,
        notice: resultNotice(result),
        refused: isDisclosureRefused(result),
      };
    }
    const { document } = result.value.outcome;
    if (!hasDocumentSubject(document, "CASE") || document.subject.caseId !== effect.target.caseId) {
      return {
        type: "CONFLICT_READ_FAILED",
        ...common,
        notice: { kind: "local", reason: "incomplete" },
        refused: false,
      };
    }
    const observation = await observe(effect, document, controller.signal);
    return observation.kind === "observed"
      ? { type: "CONFLICT_OBSERVED", ...common, value: observation.value }
      : {
          type: "CONFLICT_READ_FAILED",
          ...common,
          notice: observation.notice,
          refused: observation.refused,
        };
  } finally {
    reads.delete(effect.identity.id);
  }
};

import { entryIdentities } from "./entryControls";
import { caseLinkTarget } from "../routing/coreLinks";
import { allActions, isOperationAffordance, type OperationAffordance } from "./affordances";
import type { CurrentCase } from "../protocol/types";
import {
  type CaseSelector,
  type OperationSubmission,
  type OperationTaskDefinition,
  type OperationBinding,
  type Affordance,
} from "@contracts/client";

import type {
  ConflictSource,
  LocalSource,
  OperationAction,
  RevisionConflictSnapshot,
} from "./operationTypes";
const caseBound = (source: LocalSource): source is ConflictSource =>
  "target" in source.prepared.input.binding;
const stableConflictTarget = (
  diagnostic: NonNullable<RevisionConflictSnapshot["diagnostic"]>,
  previous: CaseSelector,
  knownCaseId: string | undefined,
): RevisionConflictSnapshot["target"] | null => {
  const offered = diagnostic.document.links.filter(({ rel }) => rel === "OPEN_CASE");
  const target = offered.length === 1 ? caseLinkTarget(offered[0]!.link) : undefined;
  if (
    target?.kind !== "ID" ||
    (previous.kind === "ID" && previous.caseId !== target.caseId) ||
    (knownCaseId !== undefined && knownCaseId !== target.caseId)
  ) {
    return null;
  }
  return target;
};
export const conflictFromCaseChange = (
  source: LocalSource,
  identity: RevisionConflictSnapshot["identity"],
  caseId: string,
): RevisionConflictSnapshot | null => {
  if (!caseBound(source)) {
    return null;
  }
  const { binding } = source.prepared.input;
  if (
    !("expectedRevision" in binding) ||
    (binding.target.kind === "ID" && binding.target.caseId !== caseId)
  ) {
    return null;
  }
  return {
    identity,
    source,
    target: { kind: "ID", caseId },
    minimumRevision: binding.expectedRevision,
    erased: false,
    diagnostic: null,
    latest: null,
    refused: false,
  };
};
export const conflictFromRefusal = (
  action: Extract<OperationAction, { type: "REFUSE" }>,
  source: LocalSource | null,
  entry: OperationTaskDefinition,
  uncertain: boolean,
  knownCaseId: string | undefined,
): RevisionConflictSnapshot | null => {
  if (
    uncertain ||
    action.identity === undefined ||
    source === null ||
    !caseBound(source) ||
    action.rejection?.kind !== "CONFLICT" ||
    !entry.inputs.some((input) => input.source === "EXPECTED_REVISION")
  ) {
    return null;
  }
  const target = stableConflictTarget(
    action.rejection,
    source.prepared.input.binding.target,
    knownCaseId,
  );
  if (target === null) {
    return null;
  }
  return {
    identity: action.identity,
    target,
    source,
    minimumRevision: action.rejection.actualRevision,
    erased: false,
    diagnostic: action.rejection,
    latest: null,
    refused: false,
  };
};
export const rebasedOperationBinding = (
  input: OperationSubmission,
  target: RevisionConflictSnapshot["target"],
  revision: number,
  currentActions: ReadonlyArray<Affordance>,
): OperationBinding => {
  const { binding } = input;
  if ("erasureReviewToken" in binding) {
    const current = currentActions.find(
      (action) => action.task === input.task && action.blocked === null,
    );
    if (
      current === undefined ||
      !isOperationAffordance(current) ||
      current.task !== input.task ||
      current.binding.kind !== "CASE" ||
      !("erasureReviewToken" in current.binding)
    ) {
      throw new Error("A fresh reviewed action is required.");
    }
    return {
      ...binding,
      target,
      expectedRevision: current.binding.expectedRevision,
      erasureReviewToken: current.binding.erasureReviewToken,
    };
  }
  return "target" in binding && "expectedRevision" in binding
    ? { ...binding, target, expectedRevision: revision }
    : binding;
};
/** A binding without an entry of its own matches every binding of its kind. */
export const sameChild = (left: OperationBinding, right: OperationBinding): boolean => {
  const selected: Readonly<Record<string, unknown>> = left;
  const other: Readonly<Record<string, unknown>> = right;
  return entryIdentities.every(
    (identity) => selected[identity] === undefined || selected[identity] === other[identity],
  );
};
export const sameCaseAction = (
  selected: Readonly<{ task: string; binding: OperationBinding }>,
  action: Affordance,
): action is OperationAffordance =>
  action.task === selected.task &&
  isOperationAffordance(action) &&
  action.binding.kind === selected.binding.kind &&
  sameChild(selected.binding, action.binding);

/** An action acquired separately may be outside the parent case's bounded list. */
export const hasCaseAction = (current: CurrentCase, selected: OperationAffordance) =>
  allActions(current).some((action) => sameCaseAction(selected, action));

/** Fresh review uses the admitted revision of the same selected entity and task. */
export const matchesConflictReview = (
  before: OperationSubmission,
  after: OperationSubmission,
  target: RevisionConflictSnapshot["target"],
  revision: number,
): boolean => {
  const left = before.binding;
  const right = after.binding;
  if (
    !("target" in left) ||
    !("target" in right) ||
    left.kind !== right.kind ||
    before.task !== after.task ||
    right.target.kind !== "ID" ||
    right.target.caseId !== target.caseId
  ) {
    return false;
  }
  return (
    "expectedRevision" in right && right.expectedRevision === revision && sameChild(left, right)
  );
};

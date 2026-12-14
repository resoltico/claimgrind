import {
  submissionSelection,
  type OperationBinding,
  type OperationTaskDefinition,
} from "@contracts/client";
import { operationTask, taskScalar } from "../protocol/taskCatalog";
import type { FormValues } from "../protocol/forms";

export class InvalidAmountEntry extends Error {
  readonly field: string;
  constructor(field: string) {
    super("Invalid localized amount.");
    this.field = field;
  }
}

type BindingBasis = Readonly<{
  selection?: Extract<OperationBinding, { kind: "WORK" }>["target"];
  values: Readonly<Record<string, string | number | undefined>>;
}>;
type RevisionDeclaration = NonNullable<NonNullable<OperationTaskDefinition["binding"]>["revision"]>;
const bindingRevision = (field: RevisionDeclaration, basis: BindingBasis): number => {
  const value = Object.hasOwn(basis.values, field.input)
    ? basis.values[field.input]
    : field.initial;
  if (
    typeof value !== "number" ||
    !Number.isSafeInteger(value) ||
    value < field.minimum ||
    value > field.maximum
  ) {
    throw new Error("A declared revision basis is required.");
  }
  return value;
};
/** Interpret the closed owner plan using only explicitly supplied observed facts. */
export const initialSubmissionBinding = (
  task: OperationTaskDefinition["id"],
  basis: BindingBasis,
): OperationBinding => {
  const plan = operationTask(task).binding;
  if (plan === null) {
    throw new Error("An operation binding declaration is required.");
  }
  const binding: Record<string, unknown> = { kind: plan.kind };
  if (plan.selectsCase) {
    if (basis.selection === undefined) {
      throw new Error("A current case selection is required.");
    }
    binding["target"] = basis.selection;
  }
  if (plan.revision !== null) {
    binding["expectedRevision"] = bindingRevision(plan.revision, basis);
  }
  if (plan.erasureReview !== null) {
    const token = basis.values[plan.erasureReview];
    if (typeof token !== "string") {
      throw new Error("A current erasure review is required.");
    }
    binding["erasureReviewToken"] = token;
  }
  if (plan.identity !== null) {
    const value = basis.values[plan.identity.input];
    if (typeof value !== "string") {
      throw new Error("A declared identity is required.");
    }
    binding[plan.identity.memberName] = value;
  }
  // oxlint-disable-next-line typescript/no-unsafe-type-assertion -- Closed generated binding plans supply exactly the members of their published binding grammar.
  return binding as OperationBinding;
};

/** An empty draft has no scope. A case selector supplies case scope. */
export const submissionScopeSelection = (values: FormValues) => {
  const scope = Object.hasOwn(values, submissionSelection.scopeInput)
    ? values[submissionSelection.scopeInput]
    : null;
  const rule = submissionSelection.rules.find(
    (candidate) =>
      candidate.hasScope === Object.hasOwn(values, submissionSelection.scopeInput) &&
      candidate.scope === scope &&
      candidate.hasId === Object.hasOwn(values, submissionSelection.caseIdInput) &&
      candidate.hasReference === Object.hasOwn(values, submissionSelection.referenceInput),
  );
  const hasSelector =
    Object.hasOwn(values, submissionSelection.caseIdInput) ||
    Object.hasOwn(values, submissionSelection.referenceInput);
  if (
    rule === undefined &&
    (hasSelector ||
      (scope !== null && scope !== submissionSelection.caseScope) ||
      (scope === null && Object.hasOwn(values, submissionSelection.scopeInput)))
  ) {
    throw new Error("Invalid grant selection.");
  }
  return rule;
};

export const submissionDefaults = (
  declaration: Readonly<{ inputs: ReadonlyArray<{ readonly id: string }>; defaults: FormValues }>,
  values: FormValues,
): FormValues => {
  let result = values;
  if (declaration.inputs.some((input) => input.id === submissionSelection.scopeInput)) {
    const rule = submissionScopeSelection(values);
    if (rule !== undefined) {
      result = {
        ...values,
        [submissionSelection.scopeInput]:
          rule.input === null
            ? submissionSelection.installationScope
            : submissionSelection.caseScope,
      };
    }
  }
  return { ...declaration.defaults, ...result };
};

const comparisonValue = (
  input: OperationTaskDefinition["inputs"][number],
  value: FormValues[string] | undefined,
) => {
  if (typeof value !== "string") {
    return value ?? null;
  }
  return taskScalar(input.id)?.scalar.kind === "AMOUNT"
    ? value.replace(/(\.[0-9]*?)0+$/u, "$1").replace(/\.$/u, "")
    : value;
};

const authoredInput = (
  input: OperationTaskDefinition["inputs"][number],
  values: FormValues,
  seeds: FormValues,
  editable: boolean,
) => {
  const saved = seeds[input.id];
  if (!editable) {
    return input.fixedSeed ? saved : undefined;
  }
  if (!Object.hasOwn(values, input.id)) {
    return undefined;
  }
  const authored = values[input.id];
  const value = input.clearable && authored === "" ? null : authored;
  return input.mode === "UPDATE" && comparisonValue(input, value) === comparisonValue(input, saved)
    ? undefined
    : value;
};

const restorePairedSeed = (
  merged: Record<string, FormValues[string]>,
  allowed: ReadonlySet<string>,
  seeds: FormValues,
  authored: string,
  peer: string,
) => {
  const saved = seeds[peer];
  if (
    allowed.has(authored) &&
    allowed.has(peer) &&
    Object.hasOwn(merged, authored) &&
    !Object.hasOwn(merged, peer) &&
    saved !== null &&
    saved !== undefined
  ) {
    merged[peer] = saved;
  }
};

/** Each update carries only differences from its observed seed. Required pairs remain atomic. */
export const mergeSubmissionInputs = (
  declaration: OperationTaskDefinition,
  values: FormValues,
  editable: ReadonlyArray<string>,
  seeds: FormValues,
): FormValues => {
  const allowed = new Set(editable);
  const merged: Record<string, FormValues[string]> = Object.fromEntries(
    declaration.collections.flatMap((collection) =>
      allowed.has(collection.input) && Object.hasOwn(values, collection.id)
        ? [[collection.id, values[collection.id]!]]
        : [],
    ),
  );
  for (const input of declaration.inputs) {
    const value = authoredInput(input, values, seeds, allowed.has(input.id));
    if (value !== undefined) {
      merged[input.id] = value;
    }
  }
  for (const { id, pairedWith } of declaration.inputs) {
    if (pairedWith !== null) {
      restorePairedSeed(merged, allowed, seeds, id, pairedWith);
      restorePairedSeed(merged, allowed, seeds, pairedWith, id);
    }
  }
  return merged;
};

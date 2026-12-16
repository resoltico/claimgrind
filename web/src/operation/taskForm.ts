import { mergeSubmissionInputs, submissionDefaults } from "./submissionAssembly";
import type { OperationAffordance } from "./affordances";
import {
  type CaseSelector,
  type HumanInputIssue,
  type TaskInputId,
  type OperationBinding,
  type OperationSubmission,
  type OperationTaskId,
  type OperationTaskDefinition,
} from "@contracts/client";
import { diagnosticMessageKeys } from "@contracts/messages";
import { usableSelectionId } from "../routing/routes";
import { grantFields, grantTarget } from "./grantTargetDraft";

import { operationTask, taskScalar } from "../protocol/taskCatalog";
import { isFormCollection, relatedCaseDraft, type FormValues } from "../protocol/forms";

type CollectionId = OperationTaskDefinition["collections"][number]["id"];

export type TaskSubmission = {
  readonly command: OperationSubmission;
  readonly submittedRows: Readonly<Partial<Record<CollectionId, ReadonlyArray<string>>>>;
};

type SelectionInput = Extract<
  TaskInputId,
  "input:scope" | "input:relatedCase" | "input:caseId" | "field:caseReference"
>;
type SelectionMessage =
  | (typeof diagnosticMessageKeys)["CHOICE_REQUIRED" | "RELATED_CASE_REQUIRED" | "CASE_ID_REQUIRED"]
  | "diagnostic.REFERENCE_FORMAT.gui";

export class SelectionIssues extends Error {
  readonly issues: ReadonlyArray<HumanInputIssue>;
  readonly submittedRows: TaskSubmission["submittedRows"];

  constructor(
    issues: ReadonlyArray<HumanInputIssue>,
    submittedRows: TaskSubmission["submittedRows"],
  ) {
    super("Invalid case selections.");
    this.issues = issues;
    this.submittedRows = submittedRows;
  }
}

const recordSelectionIssue = (
  issues: HumanInputIssue[],
  input: SelectionInput,
  messageId: SelectionMessage,
  row: number | null,
): void => {
  issues.push({ input, row, message: { messageId, arguments: [] } });
};

const referenceScalar = taskScalar("field:caseReference")?.scalar;
const referenceGrammar = referenceScalar?.kind === "TEXT" ? referenceScalar.format.grammar : null;

const admitCaseSelection = (
  issues: HumanInputIssue[],
  mode: "ID" | "REFERENCE",
  text: string,
  related: boolean,
  row: number | null = null,
): CaseSelector | undefined => {
  const fields = { ID: "input:caseId", REFERENCE: "field:caseReference" } as const;
  const input = related ? "input:relatedCase" : fields[mode];
  if (related && text.trim() === "") {
    recordSelectionIssue(issues, input, diagnosticMessageKeys.RELATED_CASE_REQUIRED, row);
    return undefined;
  }
  if (mode === "ID") {
    const caseId = text.toLowerCase();
    if (!usableSelectionId(caseId)) {
      recordSelectionIssue(issues, input, diagnosticMessageKeys.CASE_ID_REQUIRED, row);
      return undefined;
    }
    return { kind: "ID", caseId };
  }
  if (
    referenceGrammar !== null &&
    !new RegExp(`^(?:${referenceGrammar})(?![\\s\\S])`, "u").test(text)
  ) {
    recordSelectionIssue(issues, input, "diagnostic.REFERENCE_FORMAT.gui", row);
    return undefined;
  }
  return { kind: "REFERENCE", caseReference: text };
};

const wireFields = (
  declaration: Readonly<{ inputs: ReadonlyArray<{ readonly id: string }> }>,
  values: FormValues,
  issues: HumanInputIssue[],
  row: number | null = null,
) => {
  if (declaration.inputs.some(({ id }) => id === "input:scope")) {
    const { selection } = grantTarget(values);
    const {
      "input:scope": _scope,
      "field:caseReference": _reference,
      "input:caseId": _id,
      ...rest
    } = values;
    switch (selection.kind) {
      case "INSTALLATION":
        return { ...rest, "input:scope": { kind: "INSTALLATION" } };
      case "REFERENCE":
      case "ID": {
        const target = admitCaseSelection(issues, selection.kind, selection.text, false, row);
        return target === undefined
          ? undefined
          : { ...rest, "input:scope": { kind: "CASE", target } };
      }
      case "UNSELECTED":
        recordSelectionIssue(issues, "input:scope", diagnosticMessageKeys.CHOICE_REQUIRED, row);
        return undefined;
    }
  }
  if (declaration.inputs.some(({ id }) => id === "input:relatedCase")) {
    const { mode, text } = relatedCaseDraft(values["input:relatedCase"]);
    const target = admitCaseSelection(issues, mode, text, true);
    return target === undefined ? undefined : { ...values, "input:relatedCase": target };
  }
  return values;
};

const authoredScalars = (
  declaration: OperationTaskDefinition,
  values: FormValues,
  issues: HumanInputIssue[],
) => {
  values = grantFields(values);
  const inputs: Record<string, FormValues[string]> = {};
  for (const input of declaration.inputs) {
    if (input.source === "AUTHORED" && Object.hasOwn(values, input.id)) {
      inputs[input.id] = values[input.id]!;
    }
  }
  return wireFields(declaration, submissionDefaults(declaration, inputs), issues);
};
const authoredCollections = (
  declaration: OperationTaskDefinition,
  values: FormValues,
  issues: HumanInputIssue[],
) => {
  const inputs: Record<string, unknown> = {};
  const submittedRows: Partial<Record<CollectionId, ReadonlyArray<string>>> = {};
  for (const collection of declaration.collections) {
    const value = values[collection.id];
    if (isFormCollection(value)) {
      if (new Set(value.rows.map((row) => row.key)).size !== value.rows.length) {
        throw new Error("Collection row keys must be unique.");
      }
      submittedRows[collection.id] = Object.freeze(value.rows.map((row) => row.key));
      inputs[collection.input] = value.rows.map((row, ordinal) => {
        const fields = submissionDefaults(collection, grantFields(row.values));
        return wireFields(
          collection,
          Object.fromEntries(
            collection.inputs
              .filter((input) => Object.hasOwn(fields, input.id))
              .map((input) => [input.id, fields[input.id]!]),
          ),
          issues,
          ordinal,
        );
      });
    }
  }
  return { inputs, submittedRows: Object.freeze(submittedRows) };
};
/** Preserve declared tokens and nulls; collection row keys remain local correlation metadata. */
export const assembleTaskInputs = (
  task: OperationTaskId,
  values: FormValues,
  control?: OperationAffordance,
) => {
  const declaration = operationTask(task);
  if (control !== undefined) {
    if (control.task !== task) {
      throw new Error("The selected task does not match its Core control.");
    }
    values = mergeSubmissionInputs(
      declaration,
      grantFields(values),
      control.editable,
      control.seeds,
    );
  }
  const issues: HumanInputIssue[] = [];
  const scalars = authoredScalars(declaration, values, issues);
  const collection = authoredCollections(declaration, values, issues);
  if (issues.length > 0) {
    throw new SelectionIssues(issues, collection.submittedRows);
  }
  return { inputs: { ...scalars, ...collection.inputs }, submittedRows: collection.submittedRows };
};

export const bindTaskSubmission = (
  task: OperationTaskId,
  binding: OperationBinding,
  operationId: string,
  { inputs, submittedRows }: ReturnType<typeof assembleTaskInputs>,
): TaskSubmission => {
  // Acquisition builds a declared envelope; Core performs closed admission and business validation.
  // oxlint-disable-next-line typescript/no-unsafe-type-assertion -- Generic declaration acquisition preserves tokens; Core owns admission of the envelope.
  const command = { operationId, task, binding, inputs } as OperationSubmission;
  return { command, submittedRows };
};

export const assembleTask = (
  task: OperationTaskId,
  values: FormValues,
  binding: OperationBinding,
  operationId: string,
  control?: OperationAffordance,
): TaskSubmission =>
  bindTaskSubmission(task, binding, operationId, assembleTaskInputs(task, values, control));

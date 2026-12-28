import { submissionSelection } from "@contracts/client";
import { grantFields, grantTarget, withGrantTarget, isGrantTarget } from "./grantTargetDraft";
import { initialAffordanceValues, type OperationAffordance } from "./affordances";
import { sameDateEntryDraft, withoutDateEntries } from "./dateEntryDraft";
import { inputChoiceAllowed } from "./inputChoices";
import { operationEntry, type OperationSelection } from "../protocol/operationCatalog";
import type { OperationAction, OperationDraft } from "./operationTypes";

import { isFormCollection, type FormValue, type FormValues } from "../protocol/forms";
import { taskRowInputKey } from "./taskIssues";
import type { OwnerScope } from "../protocol/ownerScope";
import type { OperationBinding } from "@contracts/client";
import type { CurrentCase } from "../protocol/types";

/** Selecting installation scope removes the case selection from the authored grant. */
export const editGrantInput = (values: FormValues, input: string, value: FormValue): FormValues => {
  if (input === submissionSelection.scopeInput) {
    if (isGrantTarget(value)) {
      return withGrantTarget(values, value);
    }
    if (value === "INSTALLATION" || value === "CASE") {
      return withGrantTarget(values, grantTarget({ [submissionSelection.scopeInput]: value }));
    }
  }
  if ((input === "input:caseId" || input === "field:caseReference") && typeof value === "string") {
    return withGrantTarget(values, {
      kind: "GRANT_TARGET",
      selection: { kind: input === "input:caseId" ? "ID" : "REFERENCE", text: value },
    });
  }
  return { ...values, [input]: value };
};

export const revisionsOf = ({
  subject: { caseId, revision, workRevision },
}: CurrentCase): NonNullable<OperationDraft["openedAt"]> => ({ caseId, revision, workRevision });

export const createDraft = (
  entry: OperationSelection,
  target: string,
  binding: OperationBinding,
  authored: FormValues,
  owner: OwnerScope | null,
  affordance: OperationAffordance | null,
  caseBasis: OperationDraft["caseBasis"] = null,
  typed: FormValues = {},
): OperationDraft => {
  const values = operationEntry(entry).inputs.some(
    (input) => input.id === submissionSelection.scopeInput,
  )
    ? withGrantTarget(authored, grantTarget(authored))
    : { ...authored };
  return {
    owner,
    affordance,
    caseBasis,
    openedAt: caseBasis === null ? null : revisionsOf(caseBasis),
    released: null,
    withdrawn: false,
    entry,
    target,
    binding,
    values,
    baseline: values,
    entered: new Set(Object.keys(typed)),
    dateEntries: {},
    generation: 0,
    pendingDiscard: null,
  };
};

/** The key that holds what an input of the form shows. */
const holderOf = (draft: OperationDraft, input: string): string => {
  const { subject, inputs, collections } = operationEntry(draft.entry);
  if (
    subject === "PEOPLE" &&
    inputs.some(({ id }) => id === submissionSelection.scopeInput) &&
    [submissionSelection.caseIdInput, submissionSelection.referenceInput].some((id) => id === input)
  ) {
    return submissionSelection.scopeInput;
  }
  const collection = collections.find(({ id }) => {
    const value = draft.values[id];
    return (
      isFormCollection(value) &&
      value.rows.some(({ key }) => input.startsWith(taskRowInputKey(id, key, "")))
    );
  });
  return collection?.id ?? input;
};
/** What a form starts with by its declaration, so that it says nothing about a case or person. */
const declared = (draft: OperationDraft, key: string, value: FormValue): boolean => {
  const entry = operationEntry(draft.entry);
  const defaults: FormValues = entry.defaults;
  if (key === submissionSelection.scopeInput && isGrantTarget(value)) {
    return JSON.stringify(value) === JSON.stringify(grantTarget(defaults));
  }
  const collection = entry.collections.find(({ id }) => id === key);
  if (collection !== undefined && isFormCollection(value)) {
    return value.rows.every(
      ({ values }) => JSON.stringify(values) === JSON.stringify(collection.defaults),
    );
  }
  return Object.hasOwn(defaults, key) && value === defaults[key];
};
/**
 * The keys that show a private fact and nothing that the person entered. A key is the person's
 * draft from the first edit or composition on, also when its value is the original one again.
 */
export const privateInputs = (draft: OperationDraft): ReadonlySet<string> => {
  const seeds: Readonly<Record<string, FormValue | null | undefined>> = {
    ...draft.affordance?.seeds,
  };
  const opened = [...new Set([...Object.keys(seeds), ...Object.keys(draft.baseline)])];
  return new Set(
    opened.filter((key) => {
      const start = draft.baseline[key] ?? seeds[key];
      return (
        start !== undefined &&
        start !== null &&
        start !== "" &&
        !declared(draft, key, start) &&
        !draft.entered.has(key) &&
        !Object.hasOwn(draft.dateEntries, key) &&
        draft.values[key] === draft.baseline[key]
      );
    }),
  );
};
export const isPrivateInput = (draft: OperationDraft, input: string) =>
  privateInputs(draft).has(holderOf(draft, input));
/** What a form may show while access is checked: only what the person entered. */
export const enteredDraft = (draft: OperationDraft) => {
  const hidden = privateInputs(draft);
  return {
    hidden,
    values: Object.fromEntries(Object.entries(draft.values).filter(([key]) => !hidden.has(key))),
  };
};
const declaredStart = (draft: OperationDraft): FormValues =>
  Object.fromEntries(
    Object.entries(enteredDraft(draft).values).filter(
      ([key, value]) => !draft.entered.has(key) && value === draft.baseline[key],
    ),
  );
/**
 * After a refusal, or for another requester or session, what the form was opened with must not stay,
 * not even in memory. What the person entered does, and so do names and revisions. A value that the
 * form starts with by its declaration stays its start, so it never passes for the person's work.
 */
export const withoutOpening = (draft: OperationDraft): OperationDraft => ({
  ...draft,
  values: enteredDraft(draft).values,
  baseline: declaredStart(draft),
  caseBasis: null,
  affordance: null,
  released: draft.released ?? Object.keys(draft.values),
});
/** The form ends for good, and what the person entered in it goes too. */
export const withdrawnDraft = (draft: OperationDraft): OperationDraft => ({
  ...withoutOpening(draft),
  values: {},
  baseline: {},
  entered: new Set(),
  dateEntries: {},
  withdrawn: true,
});
/**
 * Opens a released form again from what is offered now, with what the person entered. The binding
 * keeps its revision, so a case that changed in between is noticed and never overwritten.
 */
export const reopenedDraft = (
  draft: OperationDraft,
  affordance: OperationAffordance | undefined,
  current: OperationDraft["caseBasis"],
): OperationDraft => {
  if (draft.released === null || draft.withdrawn || affordance === undefined) {
    return draft;
  }
  const opened = createDraft(
    draft.entry,
    draft.target,
    draft.binding,
    initialAffordanceValues(affordance),
    draft.owner,
    affordance,
    current,
  );
  const seeds: Readonly<Record<string, FormValue | undefined>> = affordance.seeds;
  const baseline: Record<string, FormValue> = { ...opened.values };
  for (const input of draft.released) {
    baseline[input] ??= seeds[input] ?? "";
  }
  const values: Record<string, FormValue> = { ...baseline };
  for (const input of draft.entered) {
    const entered = draft.values[input];
    if (entered === undefined) {
      delete values[input];
    } else {
      values[input] = entered;
    }
  }
  return {
    ...opened,
    openedAt: draft.openedAt,
    values,
    baseline,
    entered: draft.entered,
    dateEntries: draft.dateEntries,
    generation: draft.generation + 1,
    pendingDiscard: draft.pendingDiscard,
  };
};
/** What the person entered stays theirs when the form starts again from a newer case. */
export const carriedEntries = (from: OperationDraft, to: OperationDraft): ReadonlySet<string> =>
  new Set(
    from.target === to.target
      ? [...from.entered].filter(
          (key) => Object.hasOwn(to.values, key) && to.values[key] === from.values[key],
        )
      : [],
  );
/** From here on the input is the person's draft, with the value it has now. */
export const beginEntry = (draft: OperationDraft, input: string): OperationDraft => {
  const key = holderOf(draft, input);
  if (draft.entered.has(key)) {
    return draft;
  }
  const seeds: Readonly<Record<string, FormValue | null | undefined>> = {
    ...draft.affordance?.seeds,
  };
  const seed = seeds[key];
  return {
    ...draft,
    entered: new Set([...draft.entered, key]),
    values:
      Object.hasOwn(draft.values, key) || seed === undefined || seed === null
        ? draft.values
        : { ...draft.values, [key]: seed },
  };
};
type Edit = Extract<OperationAction, { type: "EDIT" }>;
const markEntered = (draft: OperationDraft, inputs: ReadonlyArray<string>): OperationDraft => {
  const added = inputs
    .map((input) => holderOf(draft, input))
    .filter((key) => !draft.entered.has(key));
  return added.length === 0 ? draft : { ...draft, entered: new Set([...draft.entered, ...added]) };
};
const invalidatedChoices = (draft: OperationDraft, action: Edit): FormValues => {
  const values = grantFields(editGrantInput(draft.values, action.path, action.value));
  return Object.fromEntries(
    operationEntry(draft.entry).inputs.flatMap((input) => {
      const selected = values[input.id];
      return typeof selected === "string" &&
        input.choicesWhen.some((rule) => rule.input === action.path) &&
        !inputChoiceAllowed(input, selected, values)
        ? [[input.id, ""]]
        : [];
    }),
  );
};
export const editDraft = (opened: OperationDraft, action: Edit): OperationDraft => {
  const draft = markEntered(opened, [action.path]);
  const dateEntries = withoutDateEntries(draft.dateEntries, [action.path]);
  if (draft.values[action.path] === action.value) {
    return dateEntries === draft.dateEntries ? draft : { ...draft, dateEntries };
  }
  return {
    ...draft,
    dateEntries,
    generation: draft.generation + 1,
    values: {
      ...(draft.entry.subject === "PEOPLE"
        ? editGrantInput(draft.values, action.path, action.value)
        : { ...draft.values, [action.path]: action.value }),
      ...invalidatedChoices(draft, action),
    },
  };
};
export const editDraftFields = (
  opened: OperationDraft,
  action: Extract<OperationAction, { type: "EDIT_FIELDS" }>,
): OperationDraft => {
  const draft = markEntered(opened, [...Object.keys(action.values), ...action.omitted]);
  const values = { ...draft.values, ...action.values };
  for (const path of action.omitted) {
    delete values[path];
  }
  const changed =
    action.omitted.some((path) => Object.hasOwn(draft.values, path)) ||
    Object.entries(action.values).some(([path, value]) => draft.values[path] !== value);
  const dateEntries = withoutDateEntries(draft.dateEntries, [
    ...Object.keys(action.values),
    ...action.omitted,
  ]);
  if (changed) {
    return { ...draft, values, dateEntries, generation: draft.generation + 1 };
  }
  return dateEntries === draft.dateEntries ? draft : { ...draft, dateEntries };
};
export const captureDraftDate = (
  draft: OperationDraft,
  action: Extract<OperationAction, { type: "DATE_ENTRY" }>,
): OperationDraft => {
  if (action.parts === null || action.parts.length === 0) {
    const dateEntries = withoutDateEntries(draft.dateEntries, [action.path]);
    return dateEntries === draft.dateEntries ? draft : { ...draft, dateEntries };
  }
  const next =
    action.canonical === ""
      ? draft
      : editDraft(draft, {
          type: "EDIT",
          path: action.path,
          value: "",
          painted: action.painted,
        });
  const entry = { canonical: "", parts: action.parts };
  return sameDateEntryDraft(next.dateEntries[action.path], entry)
    ? next
    : { ...next, dateEntries: { ...next.dateEntries, [action.path]: entry } };
};
export const clearDraftDates = (draft: OperationDraft): OperationDraft =>
  Object.keys(draft.dateEntries).length === 0 ? draft : { ...draft, dateEntries: {} };

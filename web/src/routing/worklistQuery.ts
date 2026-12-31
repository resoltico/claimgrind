import {
  limits,
  caseSelectionDateFields,
  taskInputDefinitions,
  caseSelectionDateRanges,
  caseSelectionMember,
  caseSelectionTextConstraints,
  isCaseListSelection,
  isCaseSummarySelection,
  isResponseStructure,
  isRepresentable,
  type CaseListRequest,
  type CaseListSelection,
  type CaseSummarySelection,
  type ResponseSchema,
} from "@contracts/client";

export type WorklistQuery = CaseListSelection;
const inputNames: Readonly<Record<string, string>> = { q: "text", view: "caseView" };
export const worklistSelectionInput = (member: string) => {
  const key = inputNames[member] ?? member;
  return taskInputDefinitions.find(({ id }) => id === `input:${key}`);
};
export const reportDateFields = caseSelectionDateFields;
export const invalidCaseDateEnd = (selection: WorklistQuery) =>
  caseSelectionDateRanges.find(([lower, upper]) => {
    const first = selection[lower];
    const last = selection[upper];
    return first !== undefined && last !== undefined && first > last;
  })?.[1];

type SelectionFragment = {
  position: number;
  raw: string;
  key: string | undefined;
  value: string | undefined;
};
export type SelectionIssue = {
  fragments: ReadonlyArray<SelectionFragment>;
  key?: string;
  upper?: (typeof reportDateFields)[number];
  duplicateScalar?: true;
};
export type WorklistAdmission<T = WorklistQuery> =
  | { kind: "valid"; selection: T }
  | { kind: "invalid"; fragments: ReadonlyArray<SelectionFragment>; issues: SelectionIssue[] };

const source = (query: string) => query.replace(/^\?/u, "");
const decodePart = (value: string) => {
  try {
    return decodeURIComponent(value.replace(/\+/gu, " "));
  } catch {
    return undefined;
  }
};
const parseFragment = (raw: string, position: number): SelectionFragment => {
  const separator = raw.indexOf("=");
  const key = decodePart(separator < 0 ? raw : raw.slice(0, separator));
  const value = decodePart(separator < 0 ? "" : raw.slice(separator + 1));
  return { raw, key, value, position };
};

export const worklistSearchMaximum = caseSelectionTextConstraints.maximumCharacters;

export const worklistSearchIssue = (value: string) => {
  if (value === "") {
    return undefined;
  }
  if (!isRepresentable(value)) {
    return "diagnostic.MALFORMED_UNICODE";
  }
  const constraints = caseSelectionTextConstraints;
  if (new TextEncoder().encode(value).length > constraints.maximumBytes) {
    return "diagnostic.TOO_LONG";
  }
  if (/^\p{White_Space}+$/u.test(value)) {
    return "diagnostic.TEXT_REQUIRED";
  }
  if (/^\p{White_Space}|\p{White_Space}$/u.test(value)) {
    return "diagnostic.SURROUNDING_WHITESPACE";
  }
  const scalars = Array.from(value);
  if (scalars.length > constraints.maximumCharacters) {
    return "diagnostic.TOO_LONG";
  }
  if (/\p{Cc}/u.test(value)) {
    return "diagnostic.CONTROL_CHARACTERS";
  }
  const formatting = scalars.some((character) => {
    const point = character.codePointAt(0) ?? 0;
    return constraints.formattingRanges.some(([first, last]) => point >= first && point <= last);
  });
  return formatting ? "diagnostic.FORMATTING_CHARACTER" : undefined;
};

const groupFragments = (fragments: ReadonlyArray<SelectionFragment>, issues: SelectionIssue[]) => {
  const groups = new Map<string, SelectionFragment[]>();
  for (const fragment of fragments) {
    if (fragment.key === undefined) {
      issues.push({ fragments: [fragment] });
    } else {
      const group = groups.get(fragment.key) ?? [];
      group.push(fragment);
      groups.set(fragment.key, group);
    }
  }
  return groups;
};

const memberValue = (shape: ResponseSchema, group: ReadonlyArray<SelectionFragment>) => {
  const values = group.map((fragment) => fragment.value);
  if (!values.every((value) => value !== undefined)) {
    return undefined;
  }
  if (shape[0] === "array") {
    return values;
  }
  return values[0];
};

const wireMember = (key: string) => (key === "q" ? "text" : key);
const urlMemberShape = (key: string, report: boolean) =>
  key === "text" ? undefined : caseSelectionMember(wireMember(key), report);

const admitsMember = (key: string, shape: ResponseSchema, value: string | string[]) =>
  isResponseStructure(shape, value) &&
  (key !== "q" || (typeof value === "string" && worklistSearchIssue(value) === undefined));

export const admitsWorklistScalar = (key: string, value: string, report = false): boolean => {
  const shape = urlMemberShape(key, report);
  return shape !== undefined && shape[0] !== "array" && admitsMember(key, shape, value);
};

const admitMembers = (
  groups: ReadonlyMap<string, SelectionFragment[]>,
  issues: SelectionIssue[],
  report: boolean,
): CaseSummarySelection => {
  const fields: [string, string | string[]][] = [];
  for (const [key, group] of groups) {
    const shape = urlMemberShape(key, report);
    if (shape === undefined) {
      issues.push({ fragments: group });
      continue;
    }
    if (shape[0] !== "array" && group.length > 1) {
      issues.push({ fragments: group, key, duplicateScalar: true });
      continue;
    }
    const value = memberValue(shape, group);
    if (value === undefined || !admitsMember(key, shape, value)) {
      issues.push({ fragments: group, key });
    } else if (key !== "q" || value !== "") {
      fields.push([wireMember(key), value]);
    }
  }

  const selection: unknown = Object.fromEntries(fields);
  const isSelection: (value: unknown) => value is CaseSummarySelection = report
    ? isCaseSummarySelection
    : isCaseListSelection;
  if (!isSelection(selection)) {
    throw new Error("Cases URL members must form the declared selection.");
  }
  return selection;
};

const checkRanges = (
  selection: WorklistQuery,
  groups: ReadonlyMap<string, SelectionFragment[]>,
  issues: SelectionIssue[],
) => {
  for (const [lower, upper] of caseSelectionDateRanges) {
    const first = selection[lower];
    const last = selection[upper];
    const group = groups.get(upper);
    if (first !== undefined && last !== undefined && first > last && group !== undefined) {
      issues.push({ fragments: group, key: upper, upper });
    }
  }
};

const normalize = (selection: CaseSummarySelection): CaseSummarySelection => ({
  ...selection,
  ...(selection.lifecycle === undefined ? {} : { lifecycle: [...new Set(selection.lifecycle)] }),
  ...(selection.status === undefined ? {} : { status: [...new Set(selection.status)] }),
  ...(selection.progress === undefined ? {} : { progress: [...new Set(selection.progress)] }),
});

const parseSelection = (
  query: string,
  report: boolean,
): WorklistAdmission<CaseSummarySelection> => {
  const raw = source(query);
  const fragments = raw === "" ? [] : raw.split("&").map(parseFragment);
  const issues: SelectionIssue[] = [];
  const groups = groupFragments(fragments, issues);
  const selection = admitMembers(groups, issues, report);
  checkRanges(selection, groups, issues);
  return issues.length === 0
    ? { kind: "valid", selection: normalize(selection) }
    : { kind: "invalid", fragments, issues };
};

export const parseWorklistQuery = (query: string): WorklistAdmission =>
  parseSelection(query, false);
export const parseReportQuery = (query: string) => parseSelection(query, true);

export const repairWorklistQuery = (
  fragments: ReadonlyArray<SelectionFragment>,
  issue: SelectionIssue,
  values: ReadonlyArray<string>,
  path = "/cases",
): string => {
  const remaining = fragments
    .filter((fragment) => !issue.fragments.includes(fragment))
    .map((fragment) => fragment.raw);
  const { key } = issue;
  if (key !== undefined && values.length > 0) {
    const replacement = new URLSearchParams();
    for (const value of values) {
      replacement.append(key, value);
    }
    remaining.push(replacement.toString());
  }
  return remaining.length === 0 ? path : `${path}?${remaining.join("&")}`;
};

export const worklistPath = (query: WorklistQuery, path = "/cases"): string => {
  const params = new URLSearchParams();
  if (query.view !== undefined) {
    params.set("view", query.view);
  }
  for (const name of ["status", "progress", "lifecycle"] as const) {
    for (const value of query[name] ?? []) {
      params.append(name, value);
    }
  }
  if (query.text !== undefined && query.text !== "") {
    params.set("q", query.text);
  }
  const scalarFields = [
    "order",
    "assignment",
    "responsibleActor",
    "nextReminderTiming",
    ...reportDateFields,
  ] as const;
  for (const field of scalarFields) {
    const value = query[field];
    if (value !== undefined) {
      params.set(field, value);
    }
  }
  const suffix = params.toString();
  return suffix === "" ? path : `${path}?${suffix}`;
};
export const reportPath = ({ groupBy, ...filters }: CaseSummarySelection): string => {
  const path = worklistPath(filters, "/cases/report");
  if (groupBy === undefined) {
    return path;
  }
  const group = new URLSearchParams({ groupBy });
  return `${path}${path.includes("?") ? "&" : "?"}${group}`;
};

export const listRequest = (query: WorklistQuery, cursor: string | null): CaseListRequest => ({
  ...query,
  traversal: "KEEP_POSITION",
  limit: limits.maximumPageSize,
  ...(cursor === null ? {} : { cursor }),
});

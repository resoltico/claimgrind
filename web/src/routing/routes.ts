import { parseReminderPageQuery } from "./reminderQuery";
import { isCaseAct } from "../operation/metadata";
import { operationTask } from "../protocol/taskCatalog";
import type { CaseSelector } from "@contracts/client";
export type Route =
  | { screen: "cases"; query: string }
  | { screen: "caseReport"; query: string }
  | { screen: "home" }
  | { screen: "reminders"; query: string; invalidSelection?: true }
  | { screen: "settings" }
  | { screen: "newCase" }
  | { screen: "case"; target: CaseSelector; reminderId?: string }
  | {
      screen: "caseAct";
      target: CaseSelector;
      act: string;
      selection?: { kind: "selected"; id: string } | { kind: "invalid" };
    }
  | { screen: "recovery"; operationId: string }
  | { screen: "people"; actorId: string }
  | { screen: "peopleHistory"; actorId: string }
  | { screen: "disclosureTrail" }
  | { screen: "missing" };

const opaque = (value: string): string =>
  btoa(Array.from(new TextEncoder().encode(value), (byte) => String.fromCharCode(byte)).join(""))
    .replaceAll("+", "-")
    .replaceAll("/", "_")
    .replace(/=+$/u, "");

const referenceSegment = (reference: string): string =>
  [".", ".."].includes(reference) || reference.startsWith("~")
    ? `~${opaque(reference)}`
    : encodeURIComponent(reference);

const referenceFrom = (segment: string): string => {
  if (!segment.startsWith("~")) {
    return decodeURIComponent(segment);
  }
  const bytes = atob(segment.slice(1).replaceAll("-", "+").replaceAll("_", "/"));
  const reference = new TextDecoder("utf-8", { fatal: true }).decode(
    Uint8Array.from(bytes, (value) => value.charCodeAt(0)),
  );
  if (referenceSegment(reference) !== segment) {
    throw new Error("Noncanonical reference path.");
  }
  return reference;
};

export const peopleHistoryPath = (actorId: string): string =>
  actorId === "" ? "/people-history" : `/people-history?actorId=${encodeURIComponent(actorId)}`;
export const casePath = (caseId: string): string => `/cases/id/${encodeURIComponent(caseId)}`;
export const referencePath = (reference: string): string =>
  `/cases/reference/${referenceSegment(reference)}`;
const selectionBinding = (act: string) => (isCaseAct(act) ? operationTask(act).binding : null);

export const usableSelectionId = (value: unknown): value is string =>
  typeof value === "string" &&
  /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/u.test(value) &&
  value !== "00000000-0000-0000-0000-000000000000";

/** Only a declared row identity belongs in the route. Reviewed facts come from current controls. */
export const actPath = (
  target: CaseSelector,
  act: string,
  binding?: Readonly<Record<string, unknown>>,
): string => {
  const path = `${target.kind === "ID" ? casePath(target.caseId) : referencePath(target.caseReference)}/acts/${encodeURIComponent(act)}`;
  const declaration = selectionBinding(act);
  if (binding === undefined || declaration === null || declaration.identity === null) {
    return path;
  }
  const key = declaration.identity.memberName;
  const id = binding[key];
  const value = binding["kind"] === declaration.kind && usableSelectionId(id) ? id : "";
  return `${path}?${new URLSearchParams({ [key]: value })}`;
};

const readSelection = (
  act: string,
  query: string,
): Extract<Route, { screen: "caseAct" }>["selection"] => {
  const fields = [...new URLSearchParams(query)];
  if (fields.length === 0) {
    return undefined;
  }
  const [key, id] = fields[0]!;
  const identity = selectionBinding(act)?.identity;
  return fields.length === 1 && key === identity?.memberName && usableSelectionId(id)
    ? { kind: "selected", id }
    : { kind: "invalid" };
};

const caseActRoute = (target: CaseSelector, segment: string, query: string): Route => {
  const act = decodeURIComponent(segment);
  const selection = readSelection(act, query);
  return { screen: "caseAct", target, act, ...(selection === undefined ? {} : { selection }) };
};
const caseRoute = (segments: string[], query: string): Route => {
  if (segments.length === 2 && segments[1] === "new") {
    return { screen: "newCase" };
  }
  if (segments.length !== 3 && segments.length !== 5) {
    return { screen: "missing" };
  }
  const target =
    segments[1] === "id"
      ? { kind: "ID" as const, caseId: decodeURIComponent(segments[2]!) }
      : { kind: "REFERENCE" as const, caseReference: referenceFrom(segments[2]!) };
  if (!["id", "reference"].includes(segments[1]!)) {
    return { screen: "missing" };
  }
  if (segments.length === 3) {
    return { screen: "case", target };
  }
  if (segments[3] === "reminders" && segments[4] !== "") {
    return { screen: "case", target, reminderId: decodeURIComponent(segments[4]!) };
  }
  if (segments[3] !== "acts") {
    return { screen: "missing" };
  }
  return caseActRoute(target, segments[4]!, query);
};
const unqualifiedRoutes = new Map<string, Route>([
  ["settings", { screen: "settings" }],
  ["disclosure-trail", { screen: "disclosureTrail" }],
]);

const singleRoute = (segments: ReadonlyArray<string>, query: string): Route | null => {
  if (segments.length === 0) {
    return { screen: "home" };
  }
  if (segments.length !== 1) {
    return null;
  }
  const unqualified = unqualifiedRoutes.get(segments[0]!);
  if (unqualified !== undefined) {
    return unqualified;
  }
  if (segments[0] === "cases") {
    return { screen: "cases", query };
  }
  if (segments[0] === "people-history") {
    const actors = new URLSearchParams(query).getAll("actorId");
    const actorId = actors[0] ?? "";
    if (actors.length > 1 || (actors.length === 1 && actorId === "")) {
      return { screen: "missing" };
    }
    return { screen: "peopleHistory", actorId };
  }
  if (segments[0] === "reminders") {
    try {
      parseReminderPageQuery(query);
      return { screen: "reminders", query };
    } catch {
      return { screen: "reminders", query, invalidSelection: true };
    }
  }
  return null;
};
const actorPath = (actorId: string): Route => {
  try {
    return { screen: "people", actorId: decodeURIComponent(actorId) };
  } catch {
    return { screen: "people", actorId };
  }
};
export const parseRoute = (location: Pick<Location, "pathname" | "search">): Route => {
  const segments = location.pathname.split("/").filter(Boolean);
  const [family, subject = ""] = segments;
  if (family === "people" && segments.length <= 2) {
    return actorPath(subject);
  }
  try {
    const simple = singleRoute(segments, location.search);
    if (simple !== null) {
      return simple;
    }
    if (segments.join("/") === "cases/report") {
      return { screen: "caseReport", query: location.search };
    }
    if (segments[0] === "cases") {
      return caseRoute(segments, location.search);
    }
    if (segments[0] === "recovery" && segments.length <= 2) {
      return { screen: "recovery", operationId: decodeURIComponent(segments[1] ?? "") };
    }
  } catch {
    return { screen: "missing" };
  }
  return { screen: "missing" };
};

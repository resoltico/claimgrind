import type { HumanReview } from "@contracts/client";
import type { ConflictObservation } from "./operationTypes";

const isRecord = (value: unknown): value is Readonly<Record<string, unknown>> =>
  typeof value === "object" && value !== null;
/**
 * Every field counts, also one that a later contract adds. Only `observedAt`, the path of the time
 * at which the server looked, differs between two replies that say the same.
 */
const sameReply = (observedAt: string, left: unknown, right: unknown, path = ""): boolean => {
  if (path === observedAt || Object.is(left, right)) {
    return true;
  }
  if (!isRecord(left) || !isRecord(right) || Array.isArray(left) !== Array.isArray(right)) {
    return false;
  }
  const fields = new Set([...Object.keys(left), ...Object.keys(right)]);
  return [...fields].every((field) =>
    sameReply(observedAt, left[field], right[field], path === "" ? field : `${path}.${field}`),
  );
};
export const sameReview = (left: HumanReview, right: HumanReview): boolean =>
  sameReply("document.basis.observation.observedAt", left, right);
export const sameObservation = (
  left: ConflictObservation | null,
  right: ConflictObservation,
): boolean => sameReply("current.basis.observation.observedAt", left, right);

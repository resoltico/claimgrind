import type { HumanReview } from "@contracts/client";

/**
 * Differs between two replies that say the same, so it can't tell whether a review changed. Every
 * other field counts, also one that a later contract adds.
 */
const observationTime = "document.basis.observation.observedAt";

const isRecord = (value: unknown): value is Readonly<Record<string, unknown>> =>
  typeof value === "object" && value !== null;
const sameValue = (left: unknown, right: unknown, path: string): boolean => {
  if (path === observationTime || Object.is(left, right)) {
    return true;
  }
  if (!isRecord(left) || !isRecord(right) || Array.isArray(left) !== Array.isArray(right)) {
    return false;
  }
  const fields = new Set([...Object.keys(left), ...Object.keys(right)]);
  return [...fields].every((field) =>
    sameValue(left[field], right[field], path === "" ? field : `${path}.${field}`),
  );
};
export const sameReview = (left: HumanReview, right: HumanReview): boolean =>
  sameValue(left, right, "");

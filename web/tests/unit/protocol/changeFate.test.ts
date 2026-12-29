import { expect, it } from "vitest";
import { changeFate } from "../../../src/protocol/delivery";

const outcome = <K extends string>(kind: K) => ({
  kind: "outcome" as const,
  value: { outcome: { kind } },
});
const host = (phase: "NOT_STARTED" | "STARTED_UNCONFIRMED" | null) => ({
  kind: "hostFailure" as const,
  status: 401,
  failure: { code: "SESSION_REJECTED", phase },
  retryAfterMs: null,
});

it.each([
  [outcome("ACCEPTED"), "RECORDED", "RECORDED"],
  [outcome("NOT_ACCEPTED"), "NOT_RECORDED", "NOT_RECORDED"],
  [outcome("REJECTED"), "NOT_RECORDED", null],
  [outcome("PENDING"), null, null],
  [outcome("OUTCOME_UNKNOWN"), null, null],
  [outcome("COMMITTED_UNANCHORED"), null, null],
  [host("NOT_STARTED"), "NOT_RECORDED", null],
  [host("STARTED_UNCONFIRMED"), null, null],
  [host(null), null, null],
] as const)(
  "reads %j as %s after the first sending and %s after another",
  (reply, first, later) => {
    const answered = reply as Parameters<typeof changeFate>[0];
    expect(changeFate(answered, "first")).toBe(first);
    expect(changeFate(answered, "repeated")).toBe(later);
    expect(changeFate(answered)).toBe(later);
  },
);

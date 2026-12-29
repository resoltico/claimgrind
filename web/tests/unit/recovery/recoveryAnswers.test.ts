import { expect, it } from "vitest";
import {
  isSettled,
  withKnownFailures,
  withReply,
  type RecoveryAnswers,
} from "../../../src/recovery/recoveryAnswers";
import type { Notice } from "../../../src/protocol/notices";
import type { Screen } from "@contracts/client";
import { recoveryRecord } from "../../support/recovery.fixtures";

type Reply = Parameters<typeof withReply>[2];
const record = recoveryRecord();
const { attemptId } = record;
const nothing: RecoveryAnswers = { finals: {}, presentations: {}, failures: {} };
const unreachable: Notice = { kind: "local", reason: "unreachable" };
const facts = (): Screen => ({ regions: [] });
const at = (monotonic: number) => ({
  generation: 1,
  sent: { monotonic, wall: monotonic },
  disclosed: true,
  refused: false,
});
const pending = (asked: number, view = facts()): Reply => ({
  ...at(asked),
  feedback: { kind: "pending", view },
});
const recorded = (asked: number, view = facts()): Reply => ({
  ...at(asked),
  feedback: {
    kind: "final",
    renews: true,
    outcome: { kind: "RECORDED", view, timeZone: "Etc/UTC", caseId: null },
  },
});
const failed = (asked: number): Reply => ({
  ...at(asked),
  feedback: { kind: "notice", notice: unreachable },
});
const refused = (asked: number): Reply => ({ ...failed(asked), disclosed: false, refused: true });
const after = (...replies: ReadonlyArray<Reply>) =>
  replies.reduce((known, reply) => withReply(known, record, reply), nothing);

it.each([
  { order: "earlier", asked: 1 },
  { order: "later", asked: 3 },
])("a final answer stays when one asked for $order is pending or fails", ({ asked }) => {
  const settled = after(recorded(2));
  expect(withReply(settled, record, pending(asked))).toBe(settled);
  expect(withReply(settled, record, failed(asked))).toBe(settled);
});

it("takes the facts of two final answers from the one asked for later", () => {
  const older = recorded(1);
  const newer = recorded(2);
  for (const known of [after(older, newer), after(newer, older)]) {
    expect(known.finals[attemptId]?.sent).toBe(newer.sent);
  }
});

it("takes the one asked for later of two pending answers, and ignores an earlier failure", () => {
  const older = pending(1);
  const newer = pending(2);
  for (const known of [after(older, newer), after(newer, older), after(newer, failed(1))]) {
    expect(known.presentations[attemptId]?.sent).toBe(newer.sent);
    expect(known.failures).toEqual({});
  }
  const unanswered = after(newer, failed(3));
  expect(unanswered.presentations).toEqual({});
  expect(unanswered.failures[attemptId]?.notice).toBe(unreachable);
});

it.each([
  { order: "earlier", asked: 1 },
  { order: "later", asked: 3 },
])("a refusal of a question asked $order removes the facts", ({ asked }) => {
  const known = after(recorded(2), refused(asked));
  expect(known.finals[attemptId]).toMatchObject({
    sent: null,
    renews: false,
    outcome: { kind: "RECORDED", view: null },
  });
  expect(after(pending(2), refused(asked)).presentations).toEqual({});
});

it("an answer from before a refusal does not bring the facts back", () => {
  const withheld = after(recorded(2), refused(3));
  expect(withReply(withheld, record, { ...recorded(1), disclosed: false }).finals).toEqual(
    withheld.finals,
  );
  const known = after(pending(2), refused(3), { ...recorded(1), disclosed: false });
  expect(known.finals[attemptId]).toMatchObject({ sent: null, outcome: { view: null } });
});

it("shows the failure of a question the person asked again after a refusal", () => {
  const known = after(recorded(1), refused(2), failed(3));
  expect(known.failures[attemptId]?.notice).toBe(unreachable);
  expect(isSettled(known.finals[attemptId])).toBe(false);
});

it("an answer that was asked for before a failure does not hide it", () => {
  const known = after(failed(2), pending(1));
  expect(known.failures[attemptId]?.notice).toBe(unreachable);
  expect(known.presentations).toEqual({});
  expect(after(failed(2), pending(3)).failures).toEqual({});
  expect(after(failed(2), recorded(1)).failures).toEqual({});
});

it("the reason of a refusal stays until a later answer", () => {
  const withheld = after(recorded(1), refused(3));
  const late = withReply(withheld, record, { ...recorded(2), disclosed: false });
  expect(late.failures[attemptId]?.notice).toBe(unreachable);
  expect(withReply(late, record, recorded(4)).failures).toEqual({});
});

const other = { ...record, attemptId: "10000000-0000-4000-8000-000000000003" };
it.each([
  { kind: "a pending answer", reply: pending(3) },
  { kind: "a final answer", reply: recorded(3) },
  { kind: "a failure", reply: failed(3) },
  { kind: "a refusal", reply: refused(3) },
])("$kind about one change keeps what is known about another", ({ reply }) => {
  const known = withReply(after(recorded(1), refused(2)), other, pending(1));
  expect(known.failures[attemptId]?.notice).toBe(unreachable);
  const next = withReply(known, other, reply);
  expect(next.failures[attemptId]).toBe(known.failures[attemptId]);
  expect(next.finals[attemptId]).toBe(known.finals[attemptId]);
  const both = withReply(known, record, reply);
  expect(both.presentations[other.attemptId]).toBe(known.presentations[other.attemptId]);
});

it("a failure leaves with its attempt", () => {
  const known = withReply(after(failed(1)), other, failed(1));
  expect(Object.keys(withKnownFailures(known, [other]).failures)).toEqual([other.attemptId]);
  const settled = after(recorded(1), refused(2));
  expect(Object.keys(withKnownFailures(settled, []).failures)).toEqual([attemptId]);
});

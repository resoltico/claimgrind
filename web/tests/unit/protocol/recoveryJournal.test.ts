import { replyConsequences } from "@contracts/client";
import settlements from "../../../../tests/fixtures/operation-settlement.json" with { type: "json" };
import { expect, it, vi } from "vitest";
import {
  journalBeforeSend,
  recoveryTask,
  isRecoveryRecord,
  type JournalPublication,
  type RecoveryJournal,
  type RecoveryRecord,
} from "../../../src/protocol/recoveryJournal";
const record: RecoveryRecord = {
  format: 1,
  serviceOrigin: "https://service.example",
  installationId: "10000000-0000-4000-8000-000000000001",
  actorId: "10000000-0000-4000-8000-000000000002",
  attemptId: "10000000-0000-4000-8000-000000000003",
  operationId: "10000000-0000-4000-8000-000000000004",
  subject: "CASE",
  act: "case.open",
};
it("awaits journal commit before handoff and retains only the explicit identity fields", async () => {
  let commit!: () => void;
  const journal: RecoveryJournal = {
    put: () =>
      new Promise<JournalPublication>((resolve) => {
        commit = () => {
          resolve("inserted");
        };
      }),
    remove: vi.fn(() => Promise.resolve()),
    list: vi.fn(() => Promise.resolve([])),
  };
  const send = vi.fn(() => Promise.resolve("accepted"));
  const pending = journalBeforeSend(journal, record, () => true, send);
  await Promise.resolve();
  expect(send).not.toHaveBeenCalled();
  commit();
  expect(await pending).toEqual({ kind: "sent", publication: "inserted", value: "accepted" });
  expect(send).toHaveBeenCalledTimes(1);
  expect(isRecoveryRecord(record)).toBe(true);
  expect(isRecoveryRecord({ ...record, caseReference: "private" })).toBe(false);
});
it("refuses storage failure and stale completion without a transport call", async () => {
  const send = vi.fn(() => Promise.resolve("accepted"));
  const refused: RecoveryJournal = {
    put: vi.fn(() => Promise.reject(new Error("denied"))),
    remove: vi.fn(() => Promise.resolve()),
    list: vi.fn(() => Promise.resolve([])),
  };
  expect(await journalBeforeSend(refused, record, () => true, send)).toEqual({
    kind: "notSent",
    reason: "storage",
  });
  let current = true;
  const changed: RecoveryJournal = {
    ...refused,
    put: vi.fn(() => {
      current = false;
      return Promise.resolve<JournalPublication>("inserted");
    }),
  };
  expect(await journalBeforeSend(changed, record, () => current, send)).toEqual({
    kind: "notSent",
    reason: "stale",
  });
  expect(changed.remove).not.toHaveBeenCalled();
  expect(send).not.toHaveBeenCalled();
});

it("admits recovers identity independently of current task captions", () => {
  expect(isRecoveryRecord({ ...record, subject: "WORK", act: "work.update" })).toBe(true);
  expect(
    isRecoveryRecord({ ...record, subject: "REMINDER", act: "reminder.completeAndPlanNext" }),
  ).toBe(true);
  expect(isRecoveryRecord({ ...record, format: 3 })).toBe(false);
  expect(recoveryTask({ ...record, subject: "WORK" })).toBeUndefined();
  expect(isRecoveryRecord({ ...record, act: "case.retired" })).toBe(true);
  for (const privateValue of [
    { action: "private" },
    { dueDate: "2026-11-10" },
    { handlingSummary: "private" },
    { incidentDescription: "private" },
    { body: "private" },
  ]) {
    expect(isRecoveryRecord({ ...record, ...privateValue })).toBe(false);
  }
});

it("admits the authored shared operation settlement cases", () => {
  expect(settlements).toHaveLength(Object.keys(replyConsequences).length);
  for (const {
    observation,
    settlement,
    final,
    mayHaveRecorded,
    canResendExact,
    keepFreshRecovery,
    keepPriorRecovery,
  } of settlements) {
    expect(replyConsequences[observation as keyof typeof replyConsequences]).toEqual({
      settlement,
      settlesRecovery: final,
      mayHaveRecorded,
      canResendExact,
      keepFreshRecovery,
      keepPriorRecovery,
    });
  }
});

it.each(["inserted", "existing"] as const)(
  "cancelling before handoff retires only an unsent marker that was %s",
  async (publication) => {
    const committed = Promise.withResolvers<JournalPublication>();
    const controller = new AbortController();
    const send = vi.fn(() => Promise.resolve("accepted"));
    const put = vi.fn(() => committed.promise);
    const remove = vi.fn(() => Promise.resolve());
    const journal: RecoveryJournal = { put, remove, list: () => Promise.resolve([]) };
    const pending = journalBeforeSend(
      journal,
      record,
      () => !controller.signal.aborted,
      send,
      () => controller.signal.aborted,
    );
    expect(put).toHaveBeenCalledWith(record);
    controller.abort();
    committed.resolve(publication);
    expect(await pending).toEqual({ kind: "notSent", reason: "stale" });
    expect(send).not.toHaveBeenCalled();
    expect(remove.mock.calls).toEqual(publication === "inserted" ? [[record]] : []);
  },
);

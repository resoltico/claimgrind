import { expect, it } from "vitest";
import { keptText, SessionDraft } from "../../../src/session/SessionDraft";

const owner = {
  serviceOrigin: "https://claims.example",
  installationId: "synthetic-installation",
  actorId: "synthetic-account",
  sessionEpoch: 5,
};
const authored = {
  owner,
  key: "case edit",
  values: { "field:policyNumber": "Authored policy" },
  omitted: [],
  dates: {},
};

const operationId = "01a23608-6b05-7222-a694-8e789726821f";
const attempt = { ...authored, operationId };
const later = { ...owner, sessionEpoch: 6 };

it("retains only the ended draft and restores it after the same account signs in", () => {
  const draft = new SessionDraft();
  draft.record(authored);
  expect(keptText(draft.keptDrafts(), owner)).toEqual([]);
  expect(draft.resume({ ...owner, sessionEpoch: 6 }, authored.key)).toBeNull();
  draft.suspend(5);
  expect(keptText(draft.keptDrafts(), owner)).toEqual(["Authored policy"]);
  expect(draft.resume({ ...owner, sessionEpoch: 6 }, authored.key)).toEqual(authored);
});

it.each([{ actorId: "different account" }, { installationId: "different installation" }])(
  "clears content whenever a different verified scope arrives %o",
  (change) => {
    const draft = new SessionDraft();
    draft.record(authored);
    draft.suspend(5);
    expect(draft.resume({ ...owner, ...change, sessionEpoch: 6 }, authored.key)).toBeNull();
    expect(keptText(draft.keptDrafts(), owner)).toEqual([]);
    expect(draft.resume({ ...owner, sessionEpoch: 7 }, authored.key)).toBeNull();
  },
);

it("keeps ambiguous authoring readable without resuming it as a new submission", () => {
  const draft = new SessionDraft();
  draft.record(attempt);
  draft.learn(operationId, "SENT");
  draft.suspend(5);
  expect(keptText(draft.keptDrafts(), owner)).toEqual(["Authored policy"]);
  expect(draft.resume({ ...owner, sessionEpoch: 6 }, authored.key)).toBeNull();
});

it.each(["before", "after"])(
  "restores only the exact change that the server refused, learnt %s the session ended",
  (order) => {
    const draft = new SessionDraft();
    draft.record(attempt);
    draft.learn(operationId, "SENT");
    draft.learn("unrelated operation", "NOT_RECORDED");
    if (order === "before") {
      draft.learn(operationId, "NOT_RECORDED");
      // The form may state the same attempt once more before the session ends.
      draft.record({ ...attempt });
    }
    draft.suspend(5);
    if (order === "after") {
      expect(draft.resume(later, authored.key)).toBeNull();
      draft.learn(operationId, "NOT_RECORDED");
    }
    expect(draft.resume(later, authored.key)).toEqual(attempt);
    expect(draft.resume({ ...later, actorId: "different account" }, authored.key)).toBeNull();
  },
);

it("restores two refused changes, each to its own form", () => {
  const draft = new SessionDraft();
  draft.record(attempt);
  draft.learn(operationId, "SENT");
  draft.learn("another", "SENT");
  draft.suspend(5);
  const other = { ...attempt, owner: later, key: "another form", operationId: "another" };
  draft.record(other);
  draft.learn("another", "NOT_RECORDED");
  draft.learn(operationId, "NOT_RECORDED");
  draft.suspend(6);
  const last = { ...owner, sessionEpoch: 7 };
  expect(draft.resume(last, authored.key)).toMatchObject({ operationId });
  expect(draft.resume(last, other.key)).toMatchObject({ operationId: "another" });
});

it("offers no text of a refused change that was sent again", () => {
  const draft = new SessionDraft();
  draft.record(attempt);
  draft.learn(operationId, "NOT_RECORDED");
  draft.learn(operationId, "SENT");
  draft.suspend(5);
  expect(draft.resume(later, authored.key)).toBeNull();
  expect(keptText(draft.keptDrafts(), owner)).toEqual(["Authored policy"]);
});

it("keeps the text of a late refusal although its form is already open and empty", () => {
  const draft = new SessionDraft();
  draft.record(attempt);
  draft.learn(operationId, "SENT");
  draft.suspend(5);
  expect(draft.resume(later, authored.key)).toBeNull();
  draft.learn(operationId, "NOT_RECORDED");
  draft.record({ ...authored, owner: later, values: { a: "Typed since" } });
  expect(keptText(draft.keptDrafts(), owner)).toEqual(["Authored policy"]);
  draft.suspend(6);
  expect(keptText(draft.keptDrafts(), owner)).toEqual(["Authored policy", "Typed since"]);
});

it("keeps the text of every open form, and of none that the person left", () => {
  const draft = new SessionDraft();
  draft.record(authored);
  draft.record({ ...authored, key: "note", values: { a: "A note" } });
  draft.record({ ...authored, key: "left", values: { a: "Left behind" } });
  draft.release("left");
  draft.suspend(5);
  expect(draft.resume(later, "note")?.values).toEqual({ a: "A note" });
  expect(draft.resume(later, authored.key)).toEqual(authored);
  expect(draft.resume(later, "left")).toBeNull();
});

it.each([
  { fate: "NOT_RECORDED", texts: ["Authored policy", "Typed since"] },
  { fate: "RECORDED", texts: ["Typed since"] },
] as const)("lets a change that is $fate after its form closed decide about its text", (row) => {
  const draft = new SessionDraft();
  draft.record(attempt);
  draft.learn(operationId, "SENT");
  draft.release(attempt.key);
  // The same form may be open again by then.
  draft.record({ ...authored, values: { a: "Typed since" } });
  draft.learn(operationId, row.fate);
  draft.suspend(5);
  expect(keptText(draft.keptDrafts(), owner)).toEqual(row.texts);
});

it.each(["before", "after"])("keeps no text recorded %s the session ended", (order) => {
  const draft = new SessionDraft();
  draft.record(attempt);
  draft.learn(operationId, "SENT");
  if (order === "before") {
    draft.learn(operationId, "RECORDED");
    draft.suspend(5);
  } else {
    draft.suspend(5);
    expect(keptText(draft.keptDrafts(), owner)).toEqual(["Authored policy"]);
    draft.learn(operationId, "RECORDED");
  }
  expect(draft.keptDrafts()).toEqual([]);
});

it("restores text whose change was still being prepared", () => {
  const draft = new SessionDraft();
  draft.record(attempt);
  draft.suspend(5);
  expect(draft.resume(later, authored.key)).toEqual(attempt);
});

it("shows kept text to the person who wrote it and to nobody else", () => {
  const draft = new SessionDraft();
  draft.record(authored);
  draft.suspend(5);
  expect(keptText(draft.keptDrafts(), owner)).toEqual(["Authored policy"]);
  expect(keptText(draft.keptDrafts(), { ...owner, actorId: "different account" })).toEqual([]);
  expect(keptText(draft.keptDrafts(), { ...owner, installationId: "another" })).toEqual([]);
});

it("keeps the text until its own form takes it back, whatever is typed elsewhere", () => {
  const draft = new SessionDraft();
  draft.record(authored);
  draft.suspend(5);
  draft.record({ ...authored, owner: later, key: "another form", values: { a: "Other text" } });
  expect(keptText(draft.keptDrafts(), owner)).toEqual(["Authored policy"]);
  draft.suspend(6);
  expect(keptText(draft.keptDrafts(), owner)).toEqual(["Authored policy", "Other text"]);
  const last = { ...owner, sessionEpoch: 7 };
  expect(draft.resume(last, authored.key)).toEqual(authored);
  draft.record({ ...authored, owner: last });
  expect(keptText(draft.keptDrafts(), owner)).toEqual(["Other text"]);
  draft.discardKept();
  expect(draft.keptDrafts()).toEqual([]);
});

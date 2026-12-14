import { expect, it } from "vitest";
import { SessionDraft } from "../../../src/session/SessionDraft";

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
  restorable: true,
};

it("retains only the ended draft and restores it after the same account signs in", () => {
  const draft = new SessionDraft();
  draft.record(authored);
  expect(draft.text()).toEqual([]);
  expect(draft.resume({ ...owner, sessionEpoch: 6 }, authored.key)).toBeNull();
  draft.suspend(5);
  expect(draft.text()).toEqual(["Authored policy"]);
  expect(draft.resume({ ...owner, sessionEpoch: 6 }, authored.key)).toEqual(authored);
});

it.each([{ actorId: "different account" }, { installationId: "different installation" }])(
  "clears content whenever a different verified scope arrives %o",
  (change) => {
    const draft = new SessionDraft();
    draft.record(authored);
    draft.suspend(5);
    expect(draft.resume({ ...owner, ...change, sessionEpoch: 6 }, authored.key)).toBeNull();
    expect(draft.text()).toEqual([]);
    expect(draft.resume({ ...owner, sessionEpoch: 7 }, authored.key)).toBeNull();
  },
);

it("keeps ambiguous authoring readable without resuming it as a new submission", () => {
  const draft = new SessionDraft();
  draft.record({ ...authored, restorable: false });
  draft.suspend(5);
  expect(draft.text()).toEqual(["Authored policy"]);
  expect(draft.resume({ ...owner, sessionEpoch: 6 }, authored.key)).toBeNull();
});

it("restores only the exact attempt refused by the host before invocation", () => {
  const operationId = "01a23608-6b05-7222-a694-8e789726821f";
  const draft = new SessionDraft();
  const attempt = { ...authored, operationId, restorable: false };
  draft.record(attempt);
  draft.suspend(5, "unrelated operation");
  expect(draft.resume({ ...owner, sessionEpoch: 6 }, authored.key)).toBeNull();

  draft.suspend(5, operationId);
  expect(draft.resume({ ...owner, sessionEpoch: 6 }, authored.key)).toEqual({
    ...attempt,
    restorable: true,
  });
});

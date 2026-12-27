import { operationAffordance } from "../../support/affordances.fixtures";
import { expect, it } from "vitest";
import { operationReducer, operationView } from "../../../src/operation/operationState";
import { rebasedOperationBinding, sameCaseAction } from "../../../src/operation/operationConflict";
import { prepareRequest } from "../../../src/protocol/preparedRequest";
import { begin, effect, reviewed, secondId } from "../../support/operation-identity.fixtures";
import { current } from "../../support/operation-form.fixtures";
import type { HumanRejection_CONFLICT, OperationBinding } from "@contracts/client";
const stableTarget = { kind: "ID", caseId: current.subject.caseId } as const;
const diagnostic: HumanRejection_CONFLICT = {
  kind: "CONFLICT",
  actualRevision: 5,
  advice: {
    message: {
      messageId: "diagnostic.REVISION_CONFLICT",
      arguments: [],
    },
    action: "REVIEW_LATEST",
  },
  document: {
    screen: {
      regions: [],
    },
    subject: { kind: "LIST" },
    actions: [],
    links: [
      {
        rel: "OPEN_CASE",
        labelId: "field.caseReference.label",
        link: { endpoint: "case.get", input: { target: stableTarget } },
      },
    ],
    history: null,
    nextCursor: null,
    basis: current.basis,
    disclosure: "WITHHELD",
  },
};
const conflicted = () =>
  operationReducer(begin(), {
    type: "REFUSE",
    identity: effect(),
    notice: {
      kind: "human",
      advice: diagnostic.advice,
    },
    rejection: diagnostic,
    target: null,
    uncertain: false,
    disclosure: false,
  });
it("rebinds the declared revision without putting executable identity or authoring values in the binding", () => {
  const command = prepareRequest("operation.execute", {
    operationId: secondId,
    task: "case.amendRegistration",
    binding: {
      kind: "CASE",
      target: {
        kind: "REFERENCE",
        caseReference: "CC-3PBY-1JRP-Z70W-2VXH-71",
      },
      expectedRevision: 4,
    },
    inputs: { "field:claimedAmount": "1234.56", "field:claimedCurrency": "EUR" },
  });
  const { bytes } = command;
  const binding = rebasedOperationBinding(command.input, stableTarget, 8, []);
  expect(binding).toEqual({
    kind: "CASE",
    target: stableTarget,
    expectedRevision: 8,
  });
  expect(command.bytes).toBe(bytes);
  expect(command.input).toMatchObject({
    binding: { expectedRevision: 4 },
    inputs: { "field:claimedAmount": "1234.56", "field:claimedCurrency": "EUR" },
  });
});
it("does not rebase an uncertain request when its exact retry returns a revision conflict", () => {
  let state = operationReducer(reviewed(), {
    type: "EXECUTE",
    operationId: "20000000-0000-7000-8000-000000000002",
    painted: true,
    identity: effect("send"),
  });
  state = operationReducer(state, {
    type: "HANDOFF",
    identity: effect("send"),
  });
  state = operationReducer(state, {
    type: "REFUSE",
    identity: effect("send"),
    notice: {
      kind: "local",
      reason: "outcomeUnknown",
    },
    target: null,
    uncertain: true,
    disclosure: false,
  });
  const { bytes } = operationView(state).prepared!;
  state = operationReducer(state, {
    type: "EXECUTE",
    operationId: "20000000-0000-7000-8000-000000000002",
    painted: true,
    identity: effect("retry"),
  });
  state = operationReducer(state, {
    type: "REFUSE",
    identity: effect("retry"),
    notice: {
      kind: "human",
      advice: diagnostic.advice,
    },
    rejection: diagnostic,
    target: null,
    uncertain: false,
    disclosure: false,
  });
  expect(state.disclosed.conflict).toBeNull();
  expect(operationView(state).phase).toBe("UNRESOLVED");
  expect(operationView(state).prepared!.bytes).toBe(bytes);
  expect(state.outbox.some((entry) => entry.kind === "READ_CONFLICT")).toBe(false);
});
it("fences refreshed conflict observations by correlation identity and session", () => {
  const state = conflicted();
  expect(state.disclosed.conflict).not.toBeNull();
  const snapshot = state.disclosed.conflict!;
  const value = {
    current: {
      ...current,
      subject: { ...current.subject, revision: 8 },
    },
    revision: 8,
    latestSeeds: {},
  };
  expect(
    operationReducer(state, {
      type: "CONFLICT_OBSERVED",
      identity: effect(),
      conflictId: "different-conflict",
      value,
    }),
  ).toBe(state);
  const replacement = operationReducer(state, {
    type: "CONTEXT",
    epoch: 1,
    credential: "different-session",
    target: state.draft.target,
    owner: {
      ...effect().owner,
      sessionEpoch: 1,
    },
  });
  expect(replacement.disclosed.conflict).toBeNull();
  expect(
    operationReducer(replacement, {
      type: "CONFLICT_OBSERVED",
      identity: effect(),
      conflictId: snapshot.identity.id,
      value,
    }),
  ).toBe(replacement);
});
it.each([
  {
    reason: "a different target",
    target: { kind: "REFERENCE", caseReference: "CC-6990-QC0Q-HE04-SVXM-94" },
    expectedRevision: 8,
  },
  { reason: "an older revision than the comparison", target: stableTarget, expectedRevision: 7 },
] as const)(
  "refuses implicit preview and re-preparation for $reason",
  ({ target, expectedRevision }) => {
    const state = conflicted();
    const snapshot = state.disclosed.conflict!;
    const observed = operationReducer(state, {
      type: "CONFLICT_OBSERVED",
      identity: effect(),
      conflictId: snapshot.identity.id,
      value: {
        current: {
          ...current,
          subject: { ...current.subject, revision: 8 },
        },
        revision: 8,
        latestSeeds: {},
      },
    });
    const prepared = prepareRequest("operation.execute", {
      operationId: secondId,
      task: "case.close",
      binding: {
        kind: "CASE",
        target,
        expectedRevision,
      },
      inputs: { "field:outcome": "OTHER" },
    });
    expect(
      operationReducer(observed, {
        type: "REVIEW_CONFLICT",
        painted: true,
        identity: effect("new-review"),
        conflictId: snapshot.identity.id,
        generation: observed.draft.generation,
        values: observed.draft.values,
        source: {
          prepared,
          submittedRows: {},
        },
      }),
    ).toBe(observed);
    expect(
      operationReducer(observed, {
        type: "PREVIEW",
        painted: true,
        identity: effect("implicit"),
        generation: observed.draft.generation,
        source: {
          prepared,
          submittedRows: {},
        },
      }),
    ).toBe(observed);
  },
);

it("refreshes both erasure preconditions from the supplied current action after a root revision conflict", () => {
  const target = { kind: "REFERENCE" as const, caseReference: "CC-3PBY-1JRP-Z70W-2VXH-71" };
  const old = prepareRequest("operation.execute", {
    operationId: secondId,
    task: "case.erase",
    binding: {
      kind: "CASE",
      target,
      expectedRevision: 4,
      erasureReviewToken: "synthetic-review-12",
    },
    inputs: {},
  });
  const fresh = operationAffordance(
    "case.erase",
    { kind: "CASE", target, expectedRevision: 8, erasureReviewToken: "synthetic-review-25" },
    {},
    [],
  );
  expect(rebasedOperationBinding(old.input, stableTarget, 8, [fresh])).toEqual({
    kind: "CASE",
    target: stableTarget,
    expectedRevision: 8,
    erasureReviewToken: "synthetic-review-25",
  });
  expect(old.input.binding).toMatchObject({
    expectedRevision: 4,
    erasureReviewToken: "synthetic-review-12",
  });
  expect(() => {
    rebasedOperationBinding(old.input, stableTarget, 8, []);
  }).toThrow("A fresh reviewed action is required.");
});

it.each([
  ["PARTY", "party.update", "partyId"],
  ["REMINDER", "reminder.update", "reminderId"],
  ["LINK", "link.remove", "linkId"],
  ["NOTE", "note.remove", "noteId"],
  ["PAYMENT", "case.correctPayment", "paymentId"],
  ["ATTACHMENT", "attachment.withdraw", "attachmentId"],
] as const)("tells the %s entries of a case apart", (kind, task, identity) => {
  const bound = (id: string) =>
    ({
      kind,
      target: { kind: "ID", caseId: "00000000-0000-4000-8000-000000000002" },
      [identity]: id,
      expectedRevision: 1,
    }) as unknown as OperationBinding;
  const offered = operationAffordance(task, bound("10000000-0000-4000-8000-000000000001"));
  expect(sameCaseAction({ task, binding: offered.binding }, offered)).toBe(true);
  const other = bound("10000000-0000-4000-8000-000000000002");
  expect(sameCaseAction({ task, binding: other }, offered)).toBe(false);
});

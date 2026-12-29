import type { HumanAdvice } from "@contracts/client";
import { describe, expect, it } from "vitest";
import {
  operationReducer,
  operationView,
  type OperationAction,
  type OperationState,
} from "../../../src/operation/operationState";
import {
  initial,
  begin,
  refused,
  reviewed,
  effect,
} from "../../support/operation-identity.fixtures";
import { createDraft, revisionsOf } from "../../../src/operation/operationDraft";
import { principalCreationTask } from "../../../src/operation/metadata";
import { initialAffordanceValues, operationActions } from "../../../src/operation/affordances";
import { installationActions } from "../../support/human-requester.fixtures";
import { preparedFor } from "../../support/operation-form.fixtures";
import { closeReview, closeReceipt } from "../../support/operation-documents.fixtures";
const submitted = (state = reviewed(), id = "execute") =>
  operationReducer(
    operationReducer(state, {
      type: "EXECUTE",
      operationId: "20000000-0000-7000-8000-000000000002",
      painted: true,
      identity: effect(id),
    }),
    {
      type: "HANDOFF",
      identity: effect(id),
    },
  );
it("protects authored or frozen intent without discarding refused preparation", () => {
  const rejected = refused();
  expect(operationView(rejected).prepared).not.toBeNull();
  expect(operationView(rejected).protectsIntent).toBe(false);
  const change = (state: OperationState, value: string) =>
    operationReducer(state, { type: "EDIT", path: "field:reason", value, painted: true });
  const edited = change(rejected, "B");
  expect(operationView(edited).protectsIntent).toBe(true);
  const restored = operationReducer(edited, {
    type: "EDIT_FIELDS",
    values: {},
    omitted: ["field:reason"],
    painted: true,
  });
  expect(operationView(restored).protectsIntent).toBe(false);
  const frozen = reviewed();
  expect(operationView(frozen).protectsIntent).toBe(true);
  expect(operationView(operationReducer(frozen, { type: "RETURN" })).protectsIntent).toBe(false);
});
it("takes nothing for the person's work after a refusal but what the person entered", () => {
  const opened = initial();
  const entry = { subject: "PEOPLE", kind: principalCreationTask().id } as const;
  const [admission] = operationActions(installationActions([entry.kind]));
  if (admission === undefined) {
    throw new Error("The offer to admit a person is missing.");
  }
  const { target, owner } = opened.draft;
  const untouched = {
    ...opened,
    draft: createDraft(
      entry,
      target,
      admission.binding,
      initialAffordanceValues(admission),
      owner,
      admission,
    ),
  };
  const enter = (state: OperationState) =>
    operationReducer(state, {
      type: "EDIT",
      path: "input:principal.subject",
      value: "synthetic-person",
      painted: true,
    });
  const refuse = (state: OperationState) => operationReducer(state, { type: "ACCESS_REFUSED" });
  // The form starts with an empty role, which stays on the page.
  expect(refuse(untouched).draft.values).toHaveProperty("peopleGrants");
  expect(operationView(refuse(untouched)).protectsIntent).toBe(false);
  expect(operationView(refuse(enter(untouched))).protectsIntent).toBe(true);
  expect(operationView(enter(refuse(untouched))).protectsIntent).toBe(true);
});
it("edits invalidate exposed preparation without putting executable identity in authored values", () => {
  const untouched = initial();
  const changed = operationReducer(refused(), {
    type: "EDIT",
    path: "field:reason",
    value: "B",
    painted: true,
  });
  expect(changed.draft.values).toEqual({
    "field:reason": "B",
  });
  expect(changed.draft.binding).toEqual(untouched.draft.binding);
  expect(changed.draft.generation).toBe(untouched.draft.generation + 1);
  expect(operationView(changed).prepared).toBeNull();
  expect(
    operationReducer(changed, {
      type: "EDIT",
      path: "field:reason",
      value: "B",
      painted: true,
    }),
  ).toBe(changed);
});
it("uncertainty survives later definite failures and blocks edits while allowing exact retry", () => {
  const submitting = submitted();
  const unknown = operationReducer(submitting, {
    type: "REFUSE",
    notice: {
      kind: "local",
      reason: "outcomeUnknown",
    },
    target: null,
    uncertain: true,
    disclosure: false,
  });
  const rejected = refused(unknown);
  expect(operationView(rejected).priorUncertain).toBe(true);
  expect(operationView(rejected).protectsIntent).toBe(true);
  expect(operationView(rejected).prepared).toBe(operationView(submitting).prepared);
  expect(
    operationReducer(rejected, {
      type: "EDIT",
      path: "field:caseReference",
      value: "OTHER",
      painted: true,
    }),
  ).toBe(rejected);
  expect(
    operationView(
      operationReducer(rejected, {
        type: "EXECUTE",
        operationId: "20000000-0000-7000-8000-000000000002",
        painted: true,
        identity: effect("execute"),
      }),
    ).phase,
  ).toBe("UNRESOLVED");
});
it("requires an exact review and consent and blocks edits while an attempt is pending", () => {
  expect(
    operationReducer(initial(), {
      type: "EXECUTE",
      operationId: "20000000-0000-7000-8000-000000000002",
      painted: true,
      identity: effect("execute"),
    }),
  ).toEqual(initial());
  expect(
    operationView(
      operationReducer(begin(), {
        type: "CONFIRM",
        value: true,
        painted: true,
      }),
    ).confirmed,
  ).toBe(false);
  const original = reviewed();
  const pending = operationReducer(original, {
    type: "EXECUTE",
    operationId: "20000000-0000-7000-8000-000000000002",
    painted: true,
    identity: effect("execute"),
  });
  expect(operationView(pending).prepared).toBe(operationView(original).prepared);
  expect(
    operationReducer(pending, {
      type: "EDIT",
      path: "field:caseReference",
      value: "OTHER",
      painted: true,
    }),
  ).toBe(pending);
});
const unknown = () =>
  operationReducer(submitted(), {
    type: "REFUSE",
    identity: effect("execute"),
    notice: {
      kind: "local",
      reason: "outcomeUnknown",
    },
    target: null,
    uncertain: true,
    disclosure: false,
  });
it("settles original acceptance after epoch or target change while keeping disclosure masked", () => {
  const submitting = submitted();
  for (const context of [
    {
      credential: "new-epoch",
      target: submitting.draft.target,
    },
    {
      credential: "token",
      target: "CASE:OTHER",
    },
  ]) {
    const invalidated = operationReducer(submitting, {
      type: "CONTEXT",
      epoch: 0,
      ...context,
      owner: {
        ...effect().owner,
        sessionEpoch: 0,
      },
    });
    expect(invalidated.delivery.phase.kind).toBe("SUBMITTING");
    expect(
      operationReducer(invalidated, {
        type: "EDIT",
        path: "field:reason",
        value: "changed",
        painted: true,
      }),
    ).toBe(invalidated);
    const late = operationReducer(invalidated, {
      type: "RECORD",
      receipt: closeReceipt,
      identity: effect("execute"),
    });
    expect(late.delivery.phase.kind).toBe("RECORDED");
    expect(late.outbox).toBe(invalidated.outbox);
    expect(operationView(late).prepared).toBe(operationView(submitting).prepared);
    expect(operationView(late).receipt).toBeNull();
  }
});
it("disclosure invalidation removes a submitting review and its late completion cannot restore it", () => {
  const pending = submitted();
  expect(operationView(pending).review).not.toBeNull();
  const invalid = operationReducer(pending, {
    type: "ACCESS_REFUSED",
  });
  expect(operationView(invalid).review).toBeNull();
  expect(operationView(invalid).phase).toBe("SUBMITTING");
  expect(
    operationReducer(invalid, {
      type: "EDIT",
      path: "field:reason",
      value: "changed",
      painted: true,
    }),
  ).toBe(invalid);
  const late = operationReducer(invalid, {
    type: "RECORD",
    identity: effect("execute"),
    receipt: closeReceipt,
  });
  expect(late.delivery.phase.kind).toBe("RECORDED");
  expect(operationView(late).receipt).toBeNull();
  expect(operationView(late).review).toBeNull();
});
const controlEvents = (state: OperationState): OperationAction[] => [
  {
    type: "EDIT",
    path: "field:caseReference",
    value: "OTHER",
    painted: true,
  },
  {
    type: "RETURN",
  },
  {
    type: "CONFIRM",
    value: true,
    painted: true,
  },
  {
    type: "REFUSE",
    notice: {
      kind: "local",
      reason: "incomplete",
    },
    target: null,
    uncertain: false,
    disclosure: false,
  },
  {
    type: "ACCESS_REFUSED",
  },
  {
    type: "RESET",
    state: initial(),
    abandon: false,
  },
  {
    type: "CONTEXT",
    epoch: 0,
    credential: state.disclosed.context.credential,
    target: state.disclosed.context.target,
    owner: {
      ...effect().owner,
      sessionEpoch: 0,
    },
  },
];
it("200 deterministic event sequences preserve prior uncertainty and cannot schedule cleanup", () => {
  for (let seed = 1; seed <= 200; seed += 1) {
    let state = unknown();
    const { prepared } = operationView(state);
    const { outbox: effects } = state;
    let cursor = seed;
    for (let step = 0; step < 20; step += 1) {
      cursor = (Math.imul(cursor, 1664525) + 1013904223) >>> 0;
      const events = controlEvents(state);
      state = operationReducer(state, events[cursor % events.length]!);
      expect(operationView(state).priorUncertain).toBe(true);
      expect(operationView(state).prepared).toBe(prepared);
      expect(state.outbox.every((value) => effects.includes(value))).toBe(true);
    }
  }
});
it("duplicate execute events emit one ledger effect and mismatched effect IDs cannot complete it", () => {
  const first = operationReducer(reviewed(), {
    type: "EXECUTE",
    operationId: "20000000-0000-7000-8000-000000000002",
    painted: true,
    identity: effect("first"),
  });
  const duplicate = operationReducer(first, {
    type: "EXECUTE",
    operationId: "20000000-0000-7000-8000-000000000002",
    painted: true,
    identity: effect("second"),
  });
  expect(duplicate).toBe(first);
  expect(first.outbox.filter((value) => value.kind === "EXECUTE")).toHaveLength(1);
  expect(
    operationReducer(first, {
      type: "REFUSE",
      identity: effect("second"),
      notice: {
        kind: "local",
        reason: "incomplete",
      },
      target: null,
      uncertain: false,
      disclosure: false,
    }),
  ).toBe(first);
});
/** A command that met a newer case, and has that case as its source. */
const conflicted = () =>
  operationReducer(begin(), {
    type: "REFUSE",
    identity: effect(),
    notice: {
      kind: "local",
      reason: "incomplete",
    },
    rejection: {
      kind: "CONFLICT",
      advice: {
        message: {
          messageId: "diagnostic.REVISION_CONFLICT",
          arguments: [],
        },
        action: "REVIEW_LATEST",
      },
      actualRevision: 5,
      document: {
        ...closeReview.document,
        links: [
          {
            rel: "OPEN_CASE",
            labelId: "field.caseReference.label",
            link: {
              endpoint: "case.get",
              input: {
                target: { kind: "ID", caseId: initial().disclosed.caseObservation!.subject.caseId },
              },
            },
          },
        ],
      },
    },
    uncertain: false,
    disclosure: false,
    target: null,
  });
it("keeps refused disclosure masked after transient read and conflict failures until a positive read", () => {
  const identity = effect("reread");
  const state = {
    ...initial(),
    disclosed: {
      ...initial().disclosed,
      refused: true,
      read: {
        resource: "case.get" as const,
        identity,
        query: {
          target: {
            kind: "ID" as const,
            caseId: initial().disclosed.caseObservation!.subject.caseId,
          },
        },
      },
    },
  };
  const failed = operationReducer(state, {
    type: "DISCLOSURE_READ_FAILED",
    identity,
    notice: {
      kind: "local",
      reason: "unreachable",
    },
    refused: false,
  });
  expect(failed.disclosed.refused).toBe(true);
  expect(failed.disclosed.revision).toBe(state.disclosed.revision + 1);
  const restored = operationReducer(
    {
      ...failed,
      disclosed: {
        ...failed.disclosed,
        read: {
          resource: "case.get" as const,
          identity,
          query: {
            target: {
              kind: "ID" as const,
              caseId: initial().disclosed.caseObservation!.subject.caseId,
            },
          },
        },
      },
    },
    {
      type: "DISCLOSED",
      identity,
      value: initial().disclosed.caseObservation!,
    },
  );
  expect(restored.disclosed.refused).toBe(false);
  const conflict = conflicted();
  expect(conflict.disclosed.conflict).not.toBeNull();
  const conflictFailed = operationReducer(
    {
      ...conflict,
      disclosed: {
        ...conflict.disclosed,
        refused: true,
        read: {
          resource: "conflict" as const,
          identity,
          query: conflict.disclosed.conflict!.source,
        },
      },
    },
    {
      type: "CONFLICT_READ_FAILED",
      identity,
      conflictId: conflict.disclosed.conflict!.identity.id,
      notice: {
        kind: "local",
        reason: "unreachable",
      },
      refused: false,
    },
  );
  expect(conflictFailed.disclosed.refused).toBe(true);
  expect(conflictFailed.disclosed.revision).toBe(conflict.disclosed.revision + 1);
});
it("discarding authored intent cannot restore a refused disclosure without a positive observation", () => {
  const initialState = initial();
  const refusedState = {
    ...initialState,
    disclosed: {
      ...initialState.disclosed,
      refused: true,
    },
  };
  const resetState = operationReducer(refusedState, {
    type: "RESET",
    state: initial(),
    abandon: false,
  });
  expect(resetState.disclosed.refused).toBe(true);
  expect(resetState.disclosed.revision).toBe(refusedState.disclosed.revision + 1);
  const identity = effect("explicit-current-read");
  const restored = operationReducer(
    {
      ...resetState,
      disclosed: {
        ...resetState.disclosed,
        read: {
          resource: "case.get" as const,
          identity,
          query: {
            target: {
              kind: "ID" as const,
              caseId: initial().disclosed.caseObservation!.subject.caseId,
            },
          },
        },
      },
    },
    {
      type: "DISCLOSED",
      identity,
      value: initialState.disclosed.caseObservation!,
    },
  );
  expect(restored.disclosed.refused).toBe(false);
});
const creationRefresh = (): OperationState => {
  const state = initial();
  const prior = {
    ...state.disclosed.context,
    credential: "token",
    epoch: 0,
    target: "CASE:verified-owner:NEW",
  };
  return {
    ...state,
    draft: {
      ...state.draft,
      entry: {
        subject: "CASE",
        kind: "case.open",
      },
      target: prior.target,
      binding: {
        kind: "CASE",
        target: { kind: "REFERENCE", caseReference: "" },
        expectedRevision: 0,
      },
      dateEntries: {
        "field:incidentDate": {
          canonical: "",
          parts: [
            {
              type: "day",
              value: 12,
            },
          ],
        },
      },
    },
    disclosed: {
      ...state.disclosed,
      context: {
        ...prior,
        credential: "token",
        epoch: 0,
        generation: 1,
      },
      refused: true,
      caseObservation: null,
    },
  };
};
it("grants a refused creation draft again without a review or case facts", () => {
  const state = creationRefresh();
  const granted = operationReducer(state, {
    type: "GRANTED",
    disclosureRevision: state.disclosed.revision,
    offered: undefined,
  });
  expect(granted.disclosed.refused).toBe(false);
  expect(granted.draft.values).toBe(state.draft.values);
  expect(granted.draft.dateEntries).toBe(state.draft.dateEntries);
  expect(granted.disclosed.caseObservation).toBeNull();
  expect(operationView(granted).review).toBeNull();
  expect(granted.outbox).toEqual([]);
});
it("does not grant with an answer from before a further refusal", () => {
  const state = creationRefresh();
  const refusedAgain = operationReducer(state, { type: "ACCESS_REFUSED" });
  const late = operationReducer(refusedAgain, {
    type: "GRANTED",
    disclosureRevision: state.disclosed.revision,
    offered: undefined,
  });
  expect(late).toBe(refusedAgain);
  expect(late.disclosed.refused).toBe(true);
});
it("keeps date entry ownership through unrelated edits and clears only omitted or reset UI state", () => {
  const state = {
    ...initial(),
    draft: {
      ...initial().draft,
      dateEntries: {
        "field:incidentDate": {
          canonical: "",
          parts: [
            {
              type: "day" as const,
              value: 12,
            },
          ],
        },
        "field:receivedDate": {
          canonical: "",
          parts: [
            {
              type: "month" as const,
              value: 10,
            },
          ],
        },
      },
    },
  };
  const edited = operationReducer(state, {
    type: "EDIT",
    path: "field:policyNumber",
    value: "Authored name",
    painted: true,
  });
  expect(edited.draft.dateEntries).toBe(state.draft.dateEntries);
  const omitted = operationReducer(edited, {
    type: "EDIT_FIELDS",
    values: {},
    omitted: ["field:incidentDate"],
    painted: true,
  });
  expect(omitted.draft.dateEntries).toEqual({
    "field:receivedDate": {
      canonical: "",
      parts: [
        {
          type: "month",
          value: 10,
        },
      ],
    },
  });
  expect(
    operationReducer(omitted, {
      type: "RESET",
      state: initial(),
      abandon: false,
    }).draft.dateEntries,
  ).toEqual({});
  expect(
    operationReducer(state, {
      type: "CLEAR_DATE_ENTRIES",
    }).draft.dateEntries,
  ).toEqual({});
});
it("a partial date replaces a stale canonical value without adding network effects and is fenced after disclosure loss", () => {
  const path = "field:incidentDate";
  const state = {
    ...initial(),
    draft: {
      ...initial().draft,
      values: {
        ...initial().draft.values,
        [path]: "2024-02-29",
      },
    },
  };
  const action = {
    type: "DATE_ENTRY",
    path,
    canonical: "2024-02-29",
    parts: [
      {
        type: "month",
        value: 2,
      },
      {
        type: "day",
        value: 29,
      },
    ],
    painted: true,
  } satisfies OperationAction;
  const partial = operationReducer(state, action);
  expect(partial.draft.values[path]).toBe("");
  expect(partial.draft.dateEntries[path]).toEqual({
    canonical: "",
    parts: [
      {
        type: "month",
        value: 2,
      },
      {
        type: "day",
        value: 29,
      },
    ],
  });
  expect(partial.outbox).toBe(state.outbox);
  expect(
    operationReducer(
      {
        ...state,
        disclosed: {
          ...state.disclosed,
          refused: true,
        },
      },
      action,
    ).draft.dateEntries,
  ).toEqual({});
  expect(
    operationReducer(state, {
      ...action,
      canonical: "stale-value",
    }),
  ).toBe(state);
});
it("acceptance clears transient segment buffers without adding them to its frozen request", () => {
  const active = submitted();
  const state = {
    ...active,
    draft: {
      ...active.draft,
      dateEntries: {
        "inactive-date-field": {
          canonical: "",
          parts: [
            {
              type: "day" as const,
              value: 12,
            },
          ],
        },
      },
    },
  };
  const recorded = operationReducer(state, {
    type: "RECORD",
    identity: effect("execute"),
    receipt: closeReceipt,
  });
  expect(operationView(recorded).phase).toBe("RECORDED");
  expect(recorded.draft.dateEntries).toEqual({});
  expect(operationView(recorded).prepared).toBe(operationView(active).prepared);
  expect(operationView(recorded).prepared!.bytes).not.toContain("inactive-date-field");
});
it.each(["read-failed", "reset"] as const)(
  "rejects a successful context proof superseded by %s even if the current editing phase is supplied",
  (kind) => {
    const state = creationRefresh();
    const observedRevision = state.disclosed.revision;
    const identity = {
      ...effect("context-read"),
      contextGeneration: state.disclosed.context.generation,
      target: state.disclosed.context.target,
    };
    const after =
      kind === "reset"
        ? operationReducer(state, {
            type: "RESET",
            state,
            abandon: false,
          })
        : operationReducer(
            {
              ...state,
              disclosed: {
                ...state.disclosed,
                read: {
                  resource: "case.get" as const,
                  identity,
                  query: {
                    target: {
                      kind: "ID" as const,
                      caseId: initial().disclosed.caseObservation!.subject.caseId,
                    },
                  },
                },
              },
            },
            {
              type: "DISCLOSURE_READ_FAILED",
              identity,
              notice: {
                kind: "local",
                reason: "unreachable",
              },
              refused: false,
            },
          );
    expect(after.disclosed.revision).toBe(observedRevision + 1);
    expect(
      operationReducer(after, {
        type: "GRANTED",
        disclosureRevision: observedRevision,
        offered: undefined,
      }),
    ).toBe(after);
  },
);

it.each(["serviceOrigin", "installationId", "actorId", "sessionEpoch"] as const)(
  "fences %s independently of resource identity and settles only the original delivery",
  (field) => {
    const pending = submitted();
    const identity = effect("execute");
    const owner = { ...identity.owner, [field]: field === "sessionEpoch" ? 1 : "different" };
    const changed = operationReducer(pending, {
      type: "CONTEXT",
      owner,
      epoch: owner.sessionEpoch,
      credential: identity.credential,
      target: identity.target,
    });
    expect(changed.delivery.owner).toEqual(identity.owner);
    expect(changed.draft.owner).toEqual(identity.owner);
    expect(changed.draft.values).toEqual(pending.draft.values);
    expect(changed.disclosed.review).toBeNull();
    expect(changed.disclosed.receipt).toBeNull();
    expect(
      operationReducer(changed, {
        type: "RECORD",
        identity: { ...identity, owner },
        receipt: closeReceipt,
      }),
    ).toBe(changed);
    const late = operationReducer(changed, { type: "RECORD", identity, receipt: closeReceipt });
    expect(late.delivery.phase.kind).toBe("RECORDED");
    expect(late.disclosed.receipt).toBeNull();
    expect(late.outbox).toHaveLength(0);
  },
);
it("rejects a current read whose document belongs to another case", () => {
  const state = initial();
  const identity = effect("case-read");
  const reading = operationReducer(state, {
    type: "READ_CASE",
    identity,
    caseId: "requested-case",
    reference: "CC-55KW-SSJ4-8HMS-G1BH-73",
  });
  expect(reading.disclosed.read).toEqual({
    resource: "case.get",
    identity,
    query: { target: { kind: "ID", caseId: "requested-case" } },
  });
  const wrong = operationReducer(reading, {
    type: "DISCLOSED",
    identity,
    value: state.disclosed.caseObservation!,
  });
  expect(wrong.disclosed.caseObservation).toBe(state.disclosed.caseObservation);
  expect(wrong.disclosed.revision).toBe(state.disclosed.revision + 1);
  expect(wrong.disclosed.readNotice).toEqual({ kind: "local", reason: "incomplete" });
});

describe("what a command was refused for", () => {
  const caseBasis = { ...initial().disclosed.caseObservation! };
  const advice: HumanAdvice = {
    message: { messageId: "diagnostic.NOT_OFFERED", arguments: [] },
    action: "REVIEW_LATEST",
  };
  const notOffered = {
    type: "REFUSE",
    identity: effect(),
    notice: { kind: "human", advice },
    rejection: { kind: "REFUSED", advice },
    uncertain: false,
    disclosure: false,
    target: null,
  } as const satisfies OperationAction;
  const renew = (state: OperationState) =>
    operationReducer(state, {
      type: "CASE_REFRESHED",
      identity: effect("renewal"),
      value: caseBasis,
    });
  const editing = () => {
    const state = begin();
    return { ...state, draft: { ...state.draft, caseBasis, openedAt: revisionsOf(caseBasis) } };
  };

  /** What a refusal takes: the form's facts and control, and the page is told once. */
  const expectReleased = (state: OperationState) => {
    expect(state.disclosed.refused).toBe(true);
    expect(state.outbox.map(({ kind }) => kind)).toEqual(["DISCLOSURE_REFUSED"]);
    expect(state.draft).toMatchObject({ caseBasis: null, affordance: null, baseline: {} });
    expect(state.draft.released).not.toBeNull();
  };
  it("releases what the form was opened with when its own request is refused for access", () => {
    const sent = { ...editing(), outbox: [] };
    const denied = operationReducer(sent, { ...notOffered, disclosure: true });
    expectReleased(denied);
    expect(operationView(denied).notice).toEqual(notOffered.notice);
  });

  it("releases it as well when the renewal of its review is refused", () => {
    const base = editing();
    const { phase } = base.delivery;
    if (phase.kind !== "PREVIEWING") {
      throw new Error("The form asked for its review.");
    }
    const credential = { sent: { monotonic: 0, wall: 0 }, display: 0 };
    const shown = operationReducer(base, {
      type: "ANSWERED",
      credential,
      answer: { type: "REVIEW", identity: effect(), review: {} as never },
    });
    expect(shown.delivery.phase.kind).toBe("REVIEWING");
    const denied = operationReducer(
      { ...shown, outbox: [] },
      {
        type: "RENEWED",
        shown: effect(),
        credential,
        answer: { ...notOffered, identity: effect("again"), disclosure: true },
      },
    );
    expectReleased(denied);
  });

  it("asks no more for a review that differs after the person confirmed it", () => {
    const credential = { sent: { monotonic: 0, wall: 0 }, display: 0 };
    const act = (state: OperationState, action: OperationAction) => operationReducer(state, action);
    const review = (text: string) => ({ text }) as never;
    const answered = act(editing(), {
      type: "ANSWERED",
      credential,
      answer: { type: "REVIEW", identity: effect(), review: review("confirmed") },
    });
    const confirmed = act(answered, { type: "CONFIRM", value: true, painted: true });
    const waiting = act(confirmed, {
      type: "EXECUTE",
      identity: effect("execute"),
      painted: true,
      operationId: "10000000-0000-7000-8000-000000000009",
    });
    expect(waiting.delivery.phase.kind).toBe("PREPARING");
    const renewal = (text: string) =>
      act(waiting, {
        type: "RENEWED",
        shown: effect(),
        credential,
        answer: { type: "REVIEW", identity: effect("again"), review: review(text) },
      });
    expect(renewal("confirmed").disclosed.review?.final).toBe(false);
    const differs = renewal("changed");
    expect(differs.disclosed.review).toMatchObject({ value: review("confirmed"), final: true });
    expect(differs.delivery).toBe(waiting.delivery);
  });

  it("gives a comparison no more time when its renewal fails", () => {
    const base = conflicted();
    const state = { ...base, outbox: [], disclosed: { ...base.disclosed, read: null } };
    const shown = state.disclosed.conflict!.identity;
    const failed = operationReducer(state, {
      type: "RENEWED",
      shown,
      credential: { sent: { monotonic: 0, wall: 0 }, display: 0 },
      answer: {
        type: "CONFLICT_READ_FAILED",
        identity: effect("again"),
        conflictId: shown.id,
        notice: { kind: "local", reason: "unreachable" },
        refused: false,
      },
    });
    expect(failed).toBe(state);
  });

  it("releases it as well when that refusal comes after the person went back to editing", () => {
    const denied = operationReducer(
      { ...initial(), outbox: [] },
      {
        type: "RENEWED",
        shown: effect(),
        credential: { sent: { monotonic: 0, wall: 0 }, display: 0 },
        answer: { ...notOffered, identity: effect("again"), disclosure: true },
      },
    );
    expectReleased(denied);
  });

  it("releases it as well when its own read of the case is refused", () => {
    const state = { ...initial(), outbox: [] };
    const reading = operationReducer(
      { ...state, draft: { ...state.draft, caseBasis, openedAt: revisionsOf(caseBasis) } },
      {
        type: "READ_CASE",
        identity: effect("read"),
        caseId: caseBasis.subject.caseId,
        reference: "",
      },
    );
    const denied = operationReducer(
      { ...reading, outbox: [] },
      {
        type: "DISCLOSURE_READ_FAILED",
        identity: effect("read"),
        notice: notOffered.notice,
        refused: true,
      },
    );
    expectReleased(denied);
  });

  it("releases it as well when the read of a conflict is refused, and tells the page only once", () => {
    const conflict = { ...conflicted(), outbox: [] };
    const refuseRead = (state: OperationState) => {
      const { source, identity: conflictIdentity } = state.disclosed.conflict!;
      const identity = effect("conflict-read");
      return operationReducer(
        {
          ...state,
          outbox: [],
          disclosed: {
            ...state.disclosed,
            read: { resource: "conflict", identity, query: source },
          },
        },
        {
          type: "CONFLICT_READ_FAILED",
          identity,
          conflictId: conflictIdentity.id,
          notice: notOffered.notice,
          refused: true,
        },
      );
    };
    const denied = refuseRead(conflict);
    expectReleased(denied);
    // Each answer about the case has the conflict read again. Told each time, the page never rests.
    const again = refuseRead(denied);
    expect(again.outbox).toHaveLength(0);
    expect(again.disclosed.refused).toBe(true);
  });

  it("takes no control back before the page dropped the answers that offered it", () => {
    const base = editing();
    const { affordance } = base.draft;
    const denied = operationReducer({ ...base, outbox: [] }, { ...notOffered, disclosure: true });
    const granted = (state: OperationState, disclosureRevision: number) =>
      operationReducer(state, {
        type: "GRANTED",
        disclosureRevision,
        offered: affordance ?? undefined,
      });
    const { revision } = denied.disclosed;
    expect(granted(denied, revision)).toBe(denied);
    const [report] = denied.outbox;
    const reported = operationReducer(denied, { type: "EFFECT_STARTED", id: report!.identity.id });
    // Offered by an answer of before the report, and by one of after it.
    expect(granted(reported, revision)).toBe(reported);
    expect(granted(reported, reported.disclosed.revision).disclosed.refused).toBe(false);
  });

  it("stays through a mask, which hides who the requester is", () => {
    const shown = operationReducer(editing(), notOffered);
    const { context } = shown.disclosed;
    const masked = operationReducer(shown, { type: "CONTEXT", ...context, owner: null });
    expect(masked).toBe(shown);
    expect(operationView(renew(masked)).notice).toEqual(notOffered.notice);
  });

  it("does not return after a refused read, an erasure or for another requester", () => {
    const shown = operationReducer(editing(), notOffered);
    const refusedAccess = operationReducer(shown, { type: "ACCESS_REFUSED" });
    expect(operationView(refusedAccess).notice).toBeNull();
    expect(operationView(renew(refusedAccess)).notice).toBeNull();
    const granted = operationReducer(refusedAccess, {
      type: "GRANTED",
      disclosureRevision: refusedAccess.disclosed.revision,
      offered: undefined,
    });
    expect(granted.disclosed.refused).toBe(false);
    expect(operationView(granted).notice).toBeNull();
    const { context } = shown.disclosed;
    const another = operationReducer(shown, {
      type: "CONTEXT",
      ...context,
      owner: { ...context.owner!, actorId: "another-person" },
    });
    expect(operationView(another).notice).toBeNull();
    expect(another.disclosed.refused).toBe(true);
  });

  it("gives way to a failed read of the case and comes back after a good one", () => {
    const shown = operationReducer(editing(), notOffered);
    const reading = operationReducer(shown, {
      type: "READ_CASE",
      identity: effect("read"),
      caseId: caseBasis.subject.caseId,
      reference: "",
    });
    const unreachable = { kind: "local", reason: "unreachable" } as const;
    const failed = operationReducer(reading, {
      type: "DISCLOSURE_READ_FAILED",
      identity: effect("read"),
      notice: unreachable,
      refused: false,
    });
    expect(operationView(failed).notice).toEqual(unreachable);
    expect(operationView(renew(failed)).notice).toEqual(notOffered.notice);
  });
});

describe("while the page hides its private facts", () => {
  const opened = (): OperationState => {
    const state = initial();
    const values = { ...state.draft.values, "field:reason": "Opening reason" };
    return { ...state, draft: { ...state.draft, values, baseline: values } };
  };
  const unpainted: ReadonlyArray<{
    name: string;
    state: () => OperationState;
    action: OperationAction;
  }> = [
    {
      name: "a review request",
      state: opened,
      action: {
        type: "PREVIEW",
        painted: false,
        source: { prepared: preparedFor(), submittedRows: {} },
        identity: effect("hidden"),
        generation: 0,
      },
    },
    {
      name: "an execution",
      state: reviewed,
      action: {
        type: "EXECUTE",
        operationId: "20000000-0000-7000-8000-000000000002",
        painted: false,
        identity: effect("hidden"),
      },
    },
    {
      name: "a confirmation",
      state: reviewed,
      action: { type: "CONFIRM", value: false, painted: false },
    },
    {
      name: "an edit of a hidden value",
      state: opened,
      action: { type: "EDIT", path: "field:reason", value: "over it", painted: false },
    },
    {
      name: "the removal of a hidden value",
      state: opened,
      action: { type: "EDIT_FIELDS", values: {}, omitted: ["field:reason"], painted: false },
    },
    {
      name: "a composition in a hidden value",
      state: opened,
      action: { type: "COMPOSE", path: "field:reason", painted: false },
    },
  ];
  it.each(unpainted)("refuses $name and accepts it when they are shown", ({ state, action }) => {
    const before = state();
    expect(operationReducer(before, action)).toBe(before);
    expect(operationReducer(before, { ...action, painted: true } as OperationAction)).not.toBe(
      before,
    );
  });
  it("forgets what the form was opened with once another requester takes over", () => {
    const state = opened();
    const own = operationReducer(state, {
      type: "EDIT",
      path: "field:closingNote",
      value: "Own words",
      painted: true,
    });
    const { context } = own.disclosed;
    const { draft } = operationReducer(own, {
      type: "CONTEXT",
      ...context,
      owner: { ...context.owner!, actorId: "another-person" },
    });
    expect(draft.values).toEqual({ "field:closingNote": "Own words" });
    expect([draft.baseline, draft.caseBasis, draft.affordance]).toEqual([{}, null, null]);
  });
  it("goes on with an edit of what the person entered", () => {
    const edit = (state: OperationState, value: string, painted: boolean) =>
      operationReducer(state, { type: "EDIT", path: "field:reason", value, painted });
    const entered = edit(edit(opened(), "Own", true), "Opening reason", true);
    expect(edit(entered, "Own again", false).draft.values["field:reason"]).toBe("Own again");
    const composing = operationReducer(opened(), {
      type: "COMPOSE",
      path: "field:reason",
      painted: true,
    });
    expect(composing.draft.values["field:reason"]).toBe("Opening reason");
    expect(edit(composing, "Composed", false).draft.values["field:reason"]).toBe("Composed");
  });
});

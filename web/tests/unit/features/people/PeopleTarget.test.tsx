import { PrivateAnswer } from "../../../../src/hooks/usePrivateAnswer";
import { readClocks } from "../../../../src/hooks/displayLease";
import { withReviewContext } from "../../../support/review-context.fixtures";
import { allActions } from "../../../../src/operation/affordances";
import {
  withRecommendation,
  operationAffordance,
  requireOperationAffordance,
} from "../../../support/affordances.fixtures";

import type { RequestByEndpoint, HumanReview } from "@contracts/client";
import { requestText } from "../../../support/transport-response.fixtures";
import { afterEach, expect, it, vi } from "vitest";
import { act, waitFor } from "@testing-library/react";
import { render } from "../../../support/presentation-test-support";
import {
  useActorDisclosure,
  usePeopleTarget,
  type PeopleTarget,
} from "../../../../src/features/people/usePeopleTarget";
import { useOperation } from "../../../../src/operation/useOperation";
import { navigate } from "../../../../src/routing/navigation";
import type { PersonDocument } from "../../../../src/protocol/types";
/** As the directory reports it: the document with the time and mask of its request. */
const answered = (document: PersonDocument) => new PrivateAnswer(document, readClocks(), 0);
const firstId = "00000000-0000-4000-8000-000000000001";
const secondId = "00000000-0000-4000-8000-000000000002";
const person = (actorId: string, _subject: string): PersonDocument =>
  withRecommendation(
    {
      screen: {
        regions: [],
      },
      subject: { kind: "PERSON", actorId },
      actions: [
        operationAffordance(
          "people.enable",
          { kind: "PEOPLE", actorId, expectedRevision: 1 },
          {},
          undefined,
          {},
        ),
      ],
      links: [],
      history: null,
      nextCursor: null,
      basis: {
        kind: "SNAPSHOT",
        observation: {
          observedAt: "2026-11-09T12:00:00.000000Z",
          businessDate: "2026-11-09",
          timeZone: "Etc/UTC",
        },
      },
      disclosure: "CURRENT",
    },
    "people.enable",
  );
const first = person(firstId, "person-a");
const second = person(secondId, "person-b");
const fixture = () => {
  const bodies: string[] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof fetch>().mockImplementation((_url, options) =>
      Promise.try(() => {
        const input: unknown = JSON.parse(requestText(options?.body));
        bodies.push(requestText(options?.body));
        const operationExecuteRequest = input as RequestByEndpoint["operation.execute"];
        const review: HumanReview = {
          presentation: {
            changes: [],
          },
          document: {
            screen: {
              regions: [],
            },
            subject: {
              kind: "REVIEW",
              confirmation: { kind: "ACKNOWLEDGEMENT" },
              consequence: "ROUTINE",
            },
            actions: [
              operationAffordance(
                "people.enable",
                { kind: "PEOPLE", expectedRevision: 1, actorId: firstId },
                {},
                [],
              ),
            ],
            links: [],
            history: null,
            nextCursor: null,
            basis:
              first.basis.kind === "SNAPSHOT"
                ? first.basis
                : (() => {
                    throw new Error("Snapshot required");
                  })(),
            disclosure: "CURRENT",
          },
        };
        return new Response(
          JSON.stringify({
            representation: "HUMAN",
            operationId: operationExecuteRequest.operationId,
            outcome: {
              kind: "REVIEWED",
              review: withReviewContext(review),
            },
          }),
          {
            status: 200,
            headers: {
              "Content-Type": "application/json",
            },
          },
        );
      }),
    ),
  );
  let current: PeopleTarget | undefined;
  const Harness = ({ available = true }: { available?: boolean }) => {
    const actor = useActorDisclosure(0, available);
    const model = useOperation({
      selectedPerson:
        actor.actorId === null ? null : { actorId: actor.actorId, observed: actor.source !== null },
      subject: "PEOPLE",
      kind: "people.admit",
      current: null,
      observedCase: null,
      credential: "token",
      onLockChange: vi.fn(),
    });
    current = usePeopleTarget(model, actor, available, null, vi.fn());
    return null;
  };
  navigate(`/people/${firstId}`, true);
  const view = render(<Harness />);
  const target = () => {
    if (current === undefined) {
      throw new Error("No target");
    }
    return current;
  };
  return {
    target,
    availability: (available: boolean) => {
      view.rerender(<Harness available={available} />);
    },
    bodies,
  };
};
afterEach(() => vi.unstubAllGlobals());
it("keeps a retained request on person A until explicit discard consent binds the selected person B", async () => {
  const f = fixture();
  await act(() =>
    Promise.try(() => {
      f.target().observe(answered(first));
    }),
  );
  await waitFor(() => {
    expect(f.target().mode).toBe("bound");
  });
  await act(() => f.target().model.preview());
  await waitFor(() => {
    expect(f.target().model.phase).toBe("REVIEWING");
  });
  const original = f.target().model.prepared;
  await act(() => navigate(`/people/${secondId}`, true));
  await act(() =>
    Promise.try(() => {
      f.target().observe(answered(second));
    }),
  );
  expect(f.target().mode).toBe("retained");
  expect(f.target().person).toBeNull();
  expect(f.target().model.bindingSource).toEqual({
    kind: "PEOPLE",
    expectedRevision: 1,
    actorId: firstId,
  });
  await act(() =>
    Promise.try(() => {
      f.target().begin(
        requireOperationAffordance(
          allActions(second).find((action) => action.task === "people.enable"),
        ),
      );
    }),
  );
  expect(f.target().model.pendingDiscard).toBe("people.enable");
  expect(f.target().model.prepared).toBe(original);
  expect(f.bodies).toHaveLength(1);
  await act(() =>
    Promise.try(() => {
      f.target().model.discard(false, "people.enable");
    }),
  );
  expect(f.target().model.bindingSource).toEqual({
    kind: "PEOPLE",
    expectedRevision: 1,
    actorId: secondId,
  });
  expect(f.target().model.prepared).toBeNull();
  expect(f.target().model.confirmed).toBe(false);
  expect(f.bodies).toHaveLength(1);
});
const unfinished = async (f: ReturnType<typeof fixture>) => {
  await act(() =>
    Promise.try(() => {
      f.target().observe(answered(first));
    }),
  );
  await waitFor(() => {
    expect(f.target().mode).toBe("bound");
  });
  await act(() => f.target().model.preview());
  await waitFor(() => {
    expect(f.target().model.phase).toBe("REVIEWING");
  });
};
const offering = (task: "people.enable" | "people.disable") =>
  answered({
    ...second,
    actions: [
      operationAffordance(task, { kind: "PEOPLE", actorId: secondId, expectedRevision: 1 }),
    ],
    screen: { regions: [] },
  });
const chosenOnSecond = async (
  f: ReturnType<typeof fixture>,
  task: "people.enable" | "people.disable",
) => {
  await act(() =>
    Promise.try(() => {
      navigate(`/people/${secondId}`);
    }),
  );
  await act(() =>
    Promise.try(() => {
      f.target().observe(offering(task));
    }),
  );
  await act(() =>
    Promise.try(() => {
      const [action] = f.target().actions ?? [];
      f.target().begin(requireOperationAffordance(action));
    }),
  );
  expect(f.target().model.pendingDiscard).toBe(task);
};
it.each(["people.enable", "people.disable"] as const)(
  "starts %s only while the page shows the account it was chosen for",
  async (task) => {
    const f = fixture();
    await unfinished(f);
    await chosenOnSecond(f, task);
    expect(f.target().canStartNext).toBe(true);
    f.availability(false);
    expect(f.target().canStartNext).toBe(false);
    await act(() =>
      Promise.try(() => {
        f.target().model.discard(true, task);
      }),
    );
    // Nothing started, and what the person had begun is still there.
    expect(f.target().model.entry.kind).toBe("people.enable");
    expect(f.target().model.bindingSource).toHaveProperty("actorId", firstId);
    expect(f.target().model.phase).toBe("REVIEWING");
    await act(() =>
      Promise.try(() => {
        f.target().model.requestDiscard(null);
      }),
    );

    f.availability(true);
    await chosenOnSecond(f, task);
    await act(() =>
      Promise.try(() => {
        f.target().model.discard(true, task);
      }),
    );
    expect(f.target().model.entry.kind).toBe(task);
    expect(f.target().model.bindingSource).toHaveProperty("actorId", secondId);
  },
);
it("withdraws the question when the account no longer offers what was chosen", async () => {
  const f = fixture();
  await unfinished(f);
  await chosenOnSecond(f, "people.disable");
  await act(() =>
    Promise.try(() => {
      f.target().observe(offering("people.enable"));
    }),
  );
  await waitFor(() => {
    expect(f.target().model.pendingDiscard).toBeNull();
  });
  expect(f.target().lapsed).toBe(true);
  expect(f.target().model.bindingSource).toHaveProperty("actorId", firstId);
});
it("does not turn a choice made in one account's form into an action on the account shown", async () => {
  const f = fixture();
  await unfinished(f);
  await act(() =>
    Promise.try(() => {
      navigate(`/people/${secondId}`);
    }),
  );
  await act(() =>
    Promise.try(() => {
      f.target().observe(offering("people.disable"));
    }),
  );
  await act(() =>
    Promise.try(() => {
      f.target().model.requestDiscard("people.disable");
    }),
  );
  expect(f.target().canStartNext).toBe(false);
  await act(() =>
    Promise.try(() => {
      f.target().model.discard(true, "people.disable");
    }),
  );
  expect(f.target().model.entry.kind).toBe("people.enable");
  expect(f.target().model.bindingSource).toHaveProperty("actorId", firstId);
});
it("leaves the account behind when another task starts without a control of its own", async () => {
  const f = fixture();
  await act(() =>
    Promise.try(() => {
      f.target().observe(answered(first));
    }),
  );
  await waitFor(() => {
    expect(f.target().mode).toBe("bound");
  });
  f.availability(false);
  await act(() =>
    Promise.try(() => {
      f.target().model.discard(false, "people.admit", {});
    }),
  );
  expect(f.target().model.entry.kind).toBe("people.admit");
  expect(f.target().model.bindingSource).not.toHaveProperty("actorId");
});
it("uses the permitted profile seed rather than saved account presentation and ignores a wrong-person observation", async () => {
  const f = fixture();
  await act(() =>
    Promise.try(() => {
      f.target().observe(answered(second));
    }),
  );
  expect(f.target().offered).toEqual([]);
  const profile: PersonDocument = withRecommendation(
    {
      ...first,
      screen: {
        regions: [
          {
            role: "ACCOUNT",
            content: {
              kind: "ENTRIES",
              entries: [
                {
                  key: "actor",
                  labelId: "field.profile.displayName.label",
                  prominence: "PRIMARY",
                  value: {
                    kind: "TEXT",
                    value: "Saved read-only caption",
                  },
                },
              ],
            },
          },
        ],
      },
      actions: [
        operationAffordance(
          "people.setProfile",
          { kind: "PEOPLE", expectedRevision: 1, actorId: firstId },
          {
            "input:profile.displayName": "Core editable profile seed",
            "input:profile.contact": "contact@example.test",
          },
          undefined,
          {},
        ),
      ],
    },
    "people.setProfile",
  );
  await act(() =>
    Promise.try(() => {
      f.target().observe(answered(profile));
    }),
  );
  await act(() =>
    Promise.try(() => {
      f.target().begin(
        requireOperationAffordance(
          allActions(profile).find((action) => action.task === "people.setProfile"),
        ),
      );
    }),
  );
  expect(f.target().model.values).toEqual({
    "input:profile.displayName": "Core editable profile seed",
    "input:profile.contact": "contact@example.test",
  });
  expect(f.target().model.bindingSource).toEqual({
    kind: "PEOPLE",
    expectedRevision: 1,
    actorId: firstId,
  });
  expect(f.bodies).toEqual([]);
});

it("requires explicit latest review before replacing a People revision and keeps authored values without dispatch", async () => {
  const f = fixture();
  const profile = (revision: number): PersonDocument =>
    withRecommendation(
      {
        ...first,
        actions: [
          operationAffordance(
            "people.setProfile",
            { kind: "PEOPLE", actorId: firstId, expectedRevision: revision },
            { "input:profile.displayName": "Current saved name" },
            undefined,
            {},
          ),
        ],
      },
      "people.setProfile",
    );
  await act(() =>
    Promise.try(() => {
      f.target().observe(answered(profile(1)));
    }),
  );
  await waitFor(() => {
    expect(f.target().model.entry.kind).toBe("people.setProfile");
  });
  await act(() =>
    Promise.try(() => {
      f.target().model.edit("input:profile.displayName", "Authored name");
    }),
  );
  await act(() =>
    Promise.try(() => {
      f.target().observe(answered(profile(2)));
    }),
  );
  expect(f.target().model.bindingSource).toMatchObject({ expectedRevision: 1 });
  await act(() =>
    Promise.try(() => {
      f.target().model.refreshPrecondition();
    }),
  );
  await act(() =>
    Promise.try(() => {
      f.target().observe(answered(profile(2)));
    }),
  );
  await waitFor(() => {
    expect(f.target().model.bindingSource).toMatchObject({ expectedRevision: 2 });
  });
  expect(f.target().model.values["input:profile.displayName"]).toBe("Authored name");
  expect(f.bodies).toEqual([]);
});

it("does not let a late fresh-review response retarget authored work to another selected actor", async () => {
  const f = fixture();
  const profile = (actorId: string, revision: number): PersonDocument =>
    withRecommendation(
      {
        ...person(actorId, "person"),
        actions: [
          operationAffordance(
            "people.setProfile",
            { kind: "PEOPLE", actorId, expectedRevision: revision },
            { "input:profile.displayName": "Saved name" },
            undefined,
            {},
          ),
        ],
      },
      "people.setProfile",
    );
  await act(() =>
    Promise.try(() => {
      f.target().observe(answered(profile(firstId, 1)));
    }),
  );
  await waitFor(() => {
    expect(f.target().model.entry.kind).toBe("people.setProfile");
  });
  await act(() =>
    Promise.try(() => {
      f.target().model.edit("input:profile.displayName", "Only for person A");
    }),
  );
  await act(() =>
    Promise.try(() => {
      f.target().model.refreshPrecondition();
    }),
  );
  await act(() =>
    Promise.try(() => {
      navigate(`/people/${secondId}`, true);
    }),
  );
  await act(() =>
    Promise.try(() => {
      f.target().observe(answered(profile(secondId, 2)));
    }),
  );
  expect(f.target().model.bindingSource).toMatchObject({ actorId: firstId, expectedRevision: 1 });
  expect(f.target().model.values["input:profile.displayName"]).toBe("Only for person A");
  expect(f.bodies).toEqual([]);
});

it.each([
  { "input:scope": "INSTALLATION" },
  { "input:scope": "CASE", "field:caseReference": "CC-55KW-SSJ4-8HMS-G1BH-73" },
  { "input:scope": "CASE", "input:caseId": secondId },
])(
  "fresh explicit review keeps a noneditable grant target and advances only its reviewed binding: %j",
  async (selection) => {
    const f = fixture();
    const profile = (revision: number): PersonDocument =>
      withRecommendation(
        {
          ...first,
          actions: [
            operationAffordance(
              "people.revoke",
              { kind: "PEOPLE", actorId: firstId, expectedRevision: revision },
              { "input:role": "CASE_READER", ...selection },
              [],
              {},
            ),
            operationAffordance("people.revoke", {
              kind: "PEOPLE",
              actorId: firstId,
              expectedRevision: revision,
            }),
          ],
        },
        "people.revoke",
      );
    await act(() =>
      Promise.try(() => {
        f.target().observe(answered(profile(1)));
      }),
    );
    await waitFor(() => {
      expect(f.target().model.entry.kind).toBe("people.revoke");
    });
    await act(() => f.target().model.preview());
    await waitFor(() => {
      expect(f.bodies).toHaveLength(1);
    });
    const target = f.target().model.values["input:scope"];
    await act(() =>
      Promise.try(() => {
        f.target().observe(answered(profile(2)));
      }),
    );
    expect(f.target().model.bindingSource).toMatchObject({ expectedRevision: 1 });
    await act(() =>
      Promise.try(() => {
        f.target().model.refreshPrecondition();
      }),
    );
    f.availability(false);
    f.availability(true);
    await act(() =>
      Promise.try(() => {
        f.target().observe(answered(profile(2)));
      }),
    );
    await waitFor(() => {
      expect(f.target().model.bindingSource).toMatchObject({ expectedRevision: 2 });
    });
    expect(f.target().model.values["input:scope"]).toEqual(target);
    expect(f.target().model.affordance?.editable).toEqual([]);
    expect(f.target().model.values["input:role"]).toBe("CASE_READER");
    expect(f.bodies).toHaveLength(1);
  },
);

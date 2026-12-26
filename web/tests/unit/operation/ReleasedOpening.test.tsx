import type { Affordance } from "@contracts/client";
import { act, render, screen } from "@testing-library/react";
import { useState } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useOpened } from "../../../src/features/operation/useOpened";
import { EndpointCache } from "../../../src/hooks/endpointCache";
import { EndpointProvider, useEndpointCache } from "../../../src/hooks/EndpointProvider";
import { openedWith, type OperationOpening } from "../../../src/operation/opening";
import {
  operationReducer,
  operationView,
  type OperationState,
} from "../../../src/operation/operationState";
import { createDraft } from "../../../src/operation/operationDraft";
import { initialAffordanceValues } from "../../../src/operation/affordances";
import type { CurrentCase } from "../../../src/protocol/types";
import { operationAffordance } from "../../support/affordances.fixtures";
import { caseDocumentInput, caseSubject } from "../../support/case-document.fixtures";
import { activeRequester } from "../../support/human-requester.fixtures";
import { humanReadReply } from "../../support/human-read-reply.fixtures";
import { effect, initial } from "../../support/operation-identity.fixtures";

const caseId = "20000000-0000-4000-8000-000000000001";
const reminderId = "30000000-0000-4000-8000-000000000003";
const reminder = (text: string, id = reminderId, expectedRevision = 3) =>
  operationAffordance(
    "reminder.update",
    { kind: "REMINDER", target: { kind: "ID", caseId }, reminderId: id, expectedRevision },
    { "input:reminderAction": text, "input:reminderDueDate": "2026-11-20" },
  );
const caseAt = (revision: number, actions: ReadonlyArray<Affordance>): CurrentCase =>
  caseDocumentInput({ subject: { ...caseSubject, caseId, revision }, actions });
const reader = (actorId: string) =>
  Promise.resolve({
    kind: "outcome" as const,
    status: 200,
    value: humanReadReply("context", {
      ...activeRequester,
      subject: { ...activeRequester.subject, actorId },
    }),
  });
const offered = reminder("PRIVATE-OPENING");
const opened = caseAt(3, [offered]);

describe("what a page keeps of an opening", () => {
  let cache: EndpointCache;
  const forgotten = vi.fn();
  const refuseView = () =>
    cache.fetch("other view", () =>
      Promise.resolve({
        kind: "outcome",
        status: 403,
        value: {
          representation: "HUMAN",
          outcome: { kind: "REJECTED", rejection: { code: "RESOURCE_UNAVAILABLE" } },
        },
      } as never),
    );
  const Capture = (): null => {
    cache = useEndpointCache()!;
    return null;
  };
  const Editor = ({ opening, forget }: { opening: OperationOpening; forget: () => void }) => {
    const facts = useOpened(opening, forget);
    return <p>{facts === null ? "nothing" : (facts.current?.subject.caseId ?? "no facts")}</p>;
  };
  const Holder = ({ shown }: { shown: boolean }) => {
    const { openings } = useEndpointCache()!;
    const [opening, setOpening] = useState<OperationOpening | null>(() =>
      openings.seal({ current: opened, affordance: offered }),
    );
    if (!shown) {
      return null;
    }
    return opening === null ? (
      <p>nothing</p>
    ) : (
      <Editor
        opening={opening}
        forget={() => {
          forgotten();
          setOpening(null);
        }}
      />
    );
  };
  const page = (shown: boolean, scope = "first") => (
    <EndpointProvider scope={scope}>
      <Capture />
      <Holder shown={shown} />
    </EndpointProvider>
  );
  beforeEach(() => {
    vi.spyOn(document, "visibilityState", "get").mockReturnValue("visible");
    vi.spyOn(navigator, "onLine", "get").mockReturnValue(true);
    forgotten.mockClear();
  });
  afterEach(() => vi.restoreAllMocks());

  it("opens again after a mask", () => {
    const view = render(page(true));
    view.rerender(page(false));
    act(() => {
      cache.changeDisplay(false);
      cache.changeDisplay(true);
    });
    view.rerender(page(true));
    expect(screen.getByText(caseId)).toBeInTheDocument();
    expect(forgotten).not.toHaveBeenCalled();
  });

  it("opens again after another answer about the same requester", async () => {
    const view = render(page(true));
    view.rerender(page(false));
    await act(async () => {
      await cache.fetch("reader", () => reader(activeRequester.subject.actorId));
      await cache.fetch("reader again", () => reader(activeRequester.subject.actorId));
    });
    view.rerender(page(true));
    expect(screen.getByText(caseId)).toBeInTheDocument();
  });

  it.each([
    ["a refusal", "first", () => refuseView()],
    ["an erasure", "first", () => cache.observeAttachmentErasure(caseId)],
    [
      "another requester in the same session",
      "first",
      async (): Promise<unknown> => {
        await cache.fetch("reader", () => reader(activeRequester.subject.actorId));
        return cache.fetch("next reader", () => reader("50000000-0000-4000-8000-000000000005"));
      },
    ],
    ["the end of the session", "signed out", () => null],
  ] satisfies ReadonlyArray<[string, string, () => unknown]>)(
    "does not open again after %s",
    async (_name, scope, happen) => {
      const view = render(page(true));
      view.rerender(page(false));
      await act(async () => {
        await happen();
      });
      view.rerender(page(true, scope));
      expect(screen.getByText("nothing")).toBeInTheDocument();
      expect(forgotten).toHaveBeenCalledOnce();
    },
  );

  it("opens a fresh opening in the place of a released one", () => {
    const Reopening = () => {
      const { openings } = useEndpointCache()!;
      const seal = () => openings.seal({ current: opened, affordance: offered });
      const [opening, setOpening] = useState(() => {
        const released = seal();
        openings.release();
        return released;
      });
      const facts = useOpened(opening, () => {
        setOpening(seal());
      });
      return <p>{facts?.current?.subject.caseId ?? "nothing"}</p>;
    };
    render(
      <EndpointProvider>
        <Reopening />
      </EndpointProvider>,
    );
    expect(screen.getByText(caseId)).toBeInTheDocument();
  });

  it("leaves a mounted editor in its place and takes the facts from it at once", async () => {
    render(page(true));
    expect(screen.getByText(caseId)).toBeInTheDocument();
    await act(async () => {
      await refuseView();
    });
    // Nothing else on the page renders. The editor's operation would go on with what it was given.
    expect(screen.getByText("no facts")).toBeInTheDocument();
    expect(forgotten).not.toHaveBeenCalled();
  });

  it("releases before the page learns of another person", async () => {
    const own = new EndpointCache();
    const opening = own.openings.seal({ current: opened, affordance: offered });
    await own.fetch("reader", () => reader(activeRequester.subject.actorId));
    const held: boolean[] = [];
    own.subscribe("next reader", () => {
      if (own.snapshot("next reader").result !== null) {
        held.push(openedWith(own.openings, opening) !== null);
      }
    });
    await own.fetch("next reader", () => reader("50000000-0000-4000-8000-000000000005"));
    expect(held.length).toBeGreaterThan(0);
    expect(held).not.toContain(true);
  });

  it("keeps openings of two providers apart", () => {
    const [one, other] = [new EndpointCache(), new EndpointCache()];
    const opening = one.openings.seal({ current: opened, affordance: offered });
    expect(openedWith(one.openings, opening)?.current).toBe(opened);
    expect(openedWith(other.openings, opening)).toBeNull();
    other.openings.release();
    expect(openedWith(one.openings, opening)).not.toBeNull();
  });
});

describe("a form whose opening was released", () => {
  const start = (): OperationState => {
    const state = initial();
    return {
      ...state,
      draft: createDraft(
        { subject: "REMINDER", kind: "reminder.update" },
        state.draft.target,
        offered.binding,
        initialAffordanceValues(offered),
        state.draft.owner,
        offered,
        opened,
      ),
      disclosed: { ...state.disclosed, caseObservation: opened },
    };
  };
  const type = (state: OperationState, path: string, value: string) =>
    operationReducer(state, { type: "EDIT", path, value, painted: true });
  const refused = (state: OperationState) => operationReducer(state, { type: "ACCESS_REFUSED" });
  const granted = (state: OperationState, value: CurrentCase) =>
    operationReducer(state, { type: "CASE_REFRESHED", value, identity: effect("again") });

  it("holds nothing of the opening while access is refused", () => {
    const state = refused(type(start(), "input:reminderDueDate", "2026-12-01"));
    expect(JSON.stringify(state)).not.toContain("PRIVATE-OPENING");
    expect(state.draft.values).toEqual({ "input:reminderDueDate": "2026-12-01" });
  });

  it("goes on silently from the same revision, with what the person entered", () => {
    const state = granted(
      refused(type(start(), "input:reminderDueDate", "2026-12-01")),
      caseAt(3, [reminder("PRIVATE-OPENING")]),
    );
    expect(state.draft.values).toMatchObject({
      "input:reminderAction": "PRIVATE-OPENING",
      "input:reminderDueDate": "2026-12-01",
    });
    expect(state.draft.baseline["input:reminderDueDate"]).toBe("2026-11-20");
    expect(state.draft.released).toBeNull();
    expect(state.draft.openedAt).toMatchObject({ revision: 3 });
    expect(operationView(state).notice).toBeNull();
  });

  it("keeps the old revision when a colleague changed the field that the person edited", () => {
    const state = granted(
      refused(type(start(), "input:reminderAction", "Own words")),
      caseAt(4, [reminder("Colleague's words", reminderId, 4)]),
    );
    expect(state.draft.values["input:reminderAction"]).toBe("Own words");
    expect(state.draft.baseline["input:reminderAction"]).toBe("Colleague's words");
    // The server refuses this revision, so nothing can be saved over the colleague's change.
    expect(state.draft.binding).toMatchObject({ expectedRevision: 3 });
    expect(state.draft.openedAt).toMatchObject({ revision: 3 });
  });

  it("stays without a control when only another entry offers the same action", () => {
    const state = granted(
      refused(start()),
      caseAt(3, [reminder("Another", "30000000-0000-4000-8000-000000000009")]),
    );
    expect(state.draft.affordance).toBeNull();
    expect(JSON.stringify(state.draft)).not.toContain("Another");
  });

  it("leaves out what the person removed", () => {
    const removed = operationReducer(start(), {
      type: "EDIT_FIELDS",
      values: {},
      omitted: ["input:reminderDueDate"],
      painted: true,
    });
    const state = granted(refused(removed), caseAt(3, [offered]));
    expect(state.draft.values).not.toHaveProperty("input:reminderDueDate");
  });

  it("waits for nothing once it starts again from a control of a later answer", () => {
    const before = refused(start());
    const later = reminder("Later reminder");
    const again = operationReducer(before, {
      type: "RESET",
      abandon: false,
      state: {
        ...initial(),
        draft: createDraft(
          { subject: "REMINDER", kind: "reminder.update" },
          before.draft.target,
          later.binding,
          initialAffordanceValues(later),
          before.draft.owner,
          later,
          null,
        ),
      },
    });
    expect(again.draft.released).toBeNull();
    expect(again.draft.affordance).toBe(later);
  });

  it("gives a person's form no control when access is granted again", () => {
    const state = start();
    const binding = { ...state.draft.binding, actorId: "60000000-0000-4000-8000-000000000006" };
    const forPerson = refused({
      ...state,
      draft: { ...state.draft, openedAt: null, binding },
    });
    const again = operationReducer(forPerson, {
      type: "GRANTED",
      disclosureRevision: forPerson.disclosed.revision,
      offered,
    });
    // The case's control names no account, so this form keeps waiting for its own.
    expect(again).toBe(forPerson);
    expect(JSON.stringify(again.draft)).not.toContain("PRIVATE-OPENING");
  });
});

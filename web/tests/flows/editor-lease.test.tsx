import type { Affordance, HumanDocument, Screen } from "@contracts/client";
import { onPage } from "../support/page-content";
import userEvent from "@testing-library/user-event";
import { type MockInstance, beforeEach, describe, afterEach, expect, it, vi } from "vitest";
import { operationTask } from "../../src/protocol/taskCatalog";
import { casePath } from "../../src/routing/routes";
import { navigate } from "../../src/routing/navigation";
import { App } from "../../src/shell/App";
import { SessionDraft, SessionDraftContext } from "../../src/session/SessionDraft";
import { reportSessionLoss } from "../../src/session/sessionLoss";
import { wireReply } from "../support/reply.fixtures";
import { Dashboard } from "../../src/shell/Dashboard";
import { operationAffordance } from "../support/affordances.fixtures";
import {
  caseDocumentInput,
  caseIdentityScreen,
  caseSubject,
} from "../support/case-document.fixtures";
import { activeRequester, requesterLinks } from "../support/human-requester.fixtures";
import { workBasis } from "../support/inputs";
import { queryReviewConfirm, waitForReviewConfirm } from "../support/review-controls";
import { withReviewContext } from "../support/review-context.fixtures";
import { leaseClock } from "../support/lease-clock";
import { act, fireEvent, within } from "@testing-library/react";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { Openings } from "../../src/operation/opening";
import { humanReviewEnvelope } from "../support/human-review-response.fixtures";
import {
  endpointResponse,
  operationRequest,
  requestAddress,
} from "../support/transport-response.fixtures";
import { timelineDocument } from "../support/timeline-document.fixtures";
import { workViewsDocument } from "../support/view-counts.fixtures";

const fact = "PRIVATE-EDITOR-FACT";
const { caseId } = caseSubject;
const actorId = "00000000-0000-4000-8000-000000000001";
const reminderId = "30000000-0000-4000-8000-000000000003";
const basis = { kind: "SNAPSHOT", observation: workBasis } as const;
const target = { kind: "ID", caseId } as const;

const amend = operationAffordance(
  "case.amendRegistration",
  { kind: "CASE", target, expectedRevision: 1 },
  { "field:policyNumber": fact },
  ["field:policyNumber"],
);
const assign = operationAffordance(
  "work.update",
  { kind: "WORK", target, expectedRevision: 0 },
  { "field:responsibleActor": null, "field:handlingSummary": fact },
);
const reschedule = operationAffordance(
  "reminder.update",
  { kind: "REMINDER", target, reminderId, expectedRevision: 3 },
  { "input:reminderAction": fact },
);

const paymentId = "90000000-0000-4000-8000-000000000001";
const correct = operationAffordance(
  "case.correctPayment",
  { kind: "PAYMENT", target, paymentId },
  { "input:reference": fact },
);

const rename = (name: string, expectedRevision = 1) =>
  operationAffordance(
    "people.setProfile",
    { kind: "PEOPLE", actorId, expectedRevision },
    { "input:profile.displayName": name },
  );

const table = (
  role: "RESULTS" | "PAYMENTS",
  key: string,
  actions: ReadonlyArray<Affordance>,
): Screen => ({
  regions: [
    {
      role,
      content: {
        kind: "TABLE",
        columns: [
          {
            key: "caption",
            labelId: "label.details",
            prominence: "PRIMARY",
            joins: null,
            isMoney: false,
          },
        ],
        rows: [{ key, actions, values: [{ kind: "TEXT", value: `${fact} row` }] }],
      },
    },
  ],
});
const list = (view: Screen): HumanDocument => ({
  screen: view,
  subject: { kind: "LIST" },
  actions: [],
  links: [],
  history: null,
  nextCursor: null,
  basis,
  disclosure: "CURRENT",
});

/** ACCESS answers only what the requester may do and holds every other reply. */
type Server = "CURRENT" | "REFUSED" | "ERASED" | "SILENT" | "HELD" | "ACCESS";
let server: Server;
/** One view the server refuses while it answers the others. */
let refusedView: string | null;
/** What the account's answer offers. */
let offeredName: string;
let offered: boolean;
let accountRevision: number;
/** The revision that every control of the case names once the case moved on. */
let caseRevision: number | null;
/** Whether the case, the reminder or the payment still offers what the form is for. */
let entryOffered: boolean;
/** Whether the case still accepts work. */
let workOffered: boolean;
/** Counts the changes of what the requester may do. */
let authorityVersion: number;
/** Ends when the test lets the held replies go. */
let held: PromiseWithResolvers<undefined>;
const refused = {
  kind: "REJECTED",
  rejection: {
    kind: "REFUSED",
    advice: {
      message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
      action: "ASK_FOR_ACCESS",
    },
  },
};
const succeeded = (document: HumanDocument) => ({ kind: "SUCCEEDED", document });
const admit = operationAffordance("people.admit", { kind: "PEOPLE", expectedRevision: 0 }, {});
const admitRequested = operationAffordance(
  "people.admit",
  { kind: "PEOPLE", expectedRevision: 0 },
  {
    "input:principal.kind": "SERVICE",
    "input:principal.issuer": "https://issuer.example/",
    "input:principal.subject": "requesting-subject",
    "input:profile.displayName": fact,
  },
  ["input:profile.displayName", "input:grants"],
);
const requester = {
  ...activeRequester,
  actions: [admit],
  links: requesterLinks(
    ["CASES", "PEOPLE", "OPERATIONS"],
    ["people.list", "people.grants", "people.requests"],
  ),
  basis,
};
const erasedCase = {
  ...caseDocumentInput(
    { subject: { ...caseSubject, revision: 2 }, history: "SUMMARY" },
    {
      regions: [],
    },
  ),
  disclosure: "ERASED",
} as const satisfies HumanDocument;
const entry = (key: string) =>
  ({
    key,
    labelId: "label.details",
    prominence: "PRIMARY",
    value: { kind: "TEXT", value: `${fact} ${key}` },
  }) as const;
const currentCase = caseDocumentInput(
  { actions: [amend, assign] },
  {
    regions: [
      ...caseIdentityScreen.regions,
      { role: "WORK", content: { kind: "ENTRIES", entries: [entry("work")] } },
    ],
  },
);
const person = (): HumanDocument => ({
  ...list({
    regions: [{ role: "ACCOUNT", content: { kind: "ENTRIES", entries: [entry("person")] } }],
  }),
  subject: { kind: "PERSON", actorId },
  actions: offered ? [rename(offeredName, accountRevision)] : [],
});
const answers: Record<string, () => unknown> = {
  context: () => succeeded({ ...requester, subject: { ...requester.subject, authorityVersion } }),
  "work.views": () => succeeded(workViewsDocument()),
  "case.get": () => {
    if (server === "ERASED") {
      return succeeded(erasedCase);
    }
    const at = <T extends { binding: object }>(action: T): T =>
      caseRevision === null
        ? action
        : { ...action, binding: { ...action.binding, expectedRevision: caseRevision } };
    return succeeded({
      ...currentCase,
      actions: [...(entryOffered ? [at(amend)] : []), ...(workOffered ? [at(assign)] : [])],
    });
  },
  "case.timeline": () => succeeded(timelineDocument()),
  "case.payments": () =>
    server === "ERASED"
      ? refused
      : succeeded(
          caseDocumentInput(
            { actions: [] },
            table("PAYMENTS", paymentId, entryOffered ? [correct] : []),
          ),
        ),
  "reminder.get": () => succeeded(caseDocumentInput({ actions: entryOffered ? [reschedule] : [] })),
  "case.list": () =>
    succeeded(list(server === "ERASED" ? { regions: [] } : table("RESULTS", caseId, [assign]))),
  "case.assignees": () => succeeded(list({ regions: [] })),
  "people.requests": () => succeeded(list(table("RESULTS", "request", [admitRequested]))),
  "people.list": () => succeeded(list(table("RESULTS", actorId, []))),
  "people.grants": () => (server === "ERASED" ? refused : succeeded(person())),
  "reminder.list": () =>
    succeeded(
      list(server === "ERASED" ? { regions: [] } : table("RESULTS", reminderId, [reschedule])),
    ),
};

beforeEach(() => {
  server = "CURRENT";
  refusedView = null;
  offeredName = fact;
  offered = true;
  accountRevision = 1;
  caseRevision = null;
  entryOffered = true;
  workOffered = true;
  authorityVersion = 1;
  held = Promise.withResolvers();
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>((address) => {
      const endpoint = requestAddress(address).replace("/api/", "");
      if (server === "SILENT") {
        return Promise.withResolvers<Response>().promise;
      }
      const answer = answers[endpoint];
      if (answer === undefined) {
        throw new Error(`The page asked for ${endpoint}, which this test does not answer.`);
      }
      const outcome =
        endpoint === refusedView ||
        (server === "REFUSED" && !["context", "work.views"].includes(endpoint))
          ? refused
          : answer();
      const reply = () => endpointResponse(endpoint, { representation: "HUMAN", outcome });
      return server === "HELD" || (server === "ACCESS" && endpoint !== "context")
        ? held.promise.then(reply)
        : Promise.resolve(reply());
    }),
  );
});
afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

vi.setConfig({ testTimeout: 60_000 });
/**
 * Opening the editor prepares a test and is not what it checks. The first one in a process takes
 * longest, so it is waited for, and only what follows has a limit that means something.
 */
const opening = { timeout: 30_000 };
const chooseFromRow = async (name: string) => {
  await userEvent.click(await screen.findByRole("button", { name: /^Actions/u }, opening));
  await userEvent.click(await screen.findByRole("menuitem", { name }, opening));
};
const editors = [
  { editor: "case", path: `${casePath(caseId)}/acts/case.amendRegistration`, open: null },
  {
    editor: "payment",
    path: `${casePath(caseId)}/acts/case.correctPayment?paymentId=${paymentId}`,
    open: null,
  },
  {
    editor: "work of a case",
    path: casePath(caseId),
    open: async () => {
      await userEvent.click(
        await screen.findByRole("button", { name: "Edit handling summary" }, opening),
      );
    },
  },
  {
    editor: "work of a listed case",
    path: "/cases?view=ALL",
    open: () => chooseFromRow("Update case work"),
  },
  {
    editor: "listed reminder",
    path: "/reminders?view=PENDING",
    open: () => chooseFromRow("Update reminder"),
  },
  {
    editor: "person",
    path: `/people/${actorId}`,
    open: async () => {
      await userEvent.click(await screen.findByRole("button", { name: "Update profile" }, opening));
    },
  },
];
const openEditor = async (
  { path, open }: (typeof editors)[number],
  store: SessionDraft | null = null,
) => {
  navigate(path, true);
  render(
    <SessionDraftContext value={store}>
      <Dashboard />
    </SessionDraftContext>,
  );
  await open?.();
  // The field holds the fact as its value, which is what the editor opened with.
  await waitFor(() => {
    expect(screen.getByRole("dialog").querySelector(`input, textarea`)).not.toBeNull();
    expect(screen.getByDisplayValue(fact)).toBeVisible();
  }, opening);
};
/** A refresh that is due at 12.5 seconds must end this before the deadline could. */
const beforeDeadline = 2_000;
const factLeaves = (timeout = 3_000) =>
  waitFor(
    () => {
      expect(onPage()).not.toContain(fact);
    },
    { timeout },
  );

it.each(editors)(
  "removes the facts of the $editor editor once a refresh is refused",
  async (row) => {
    const clock = leaseClock();
    await openEditor(row);
    server = "REFUSED";
    clock.pass(12_500);
    await factLeaves(beforeDeadline);
  },
);

it.each(editors)("removes the facts of the $editor editor once they were erased", async (row) => {
  const clock = leaseClock();
  await openEditor(row);
  server = "ERASED";
  clock.pass(12_500);
  await factLeaves(beforeDeadline);
});

it.each(editors)(
  "removes the facts of the $editor editor at the deadline of an answer that is not renewed",
  async (row) => {
    const clock = leaseClock();
    await openEditor(row);
    server = "SILENT";
    const requests = vi.mocked(globalThis.fetch).mock.calls.length;
    clock.pass(12_100);
    await waitFor(
      () => {
        expect(vi.mocked(globalThis.fetch).mock.calls.length).toBeGreaterThan(requests);
      },
      { interval: 10, timeout: beforeDeadline },
    );
    expect(onPage()).toContain(fact);
    clock.pass(3_000);
    await factLeaves();
  },
);

it.each(editors)("leaves the $editor editor untouched when a refresh renews it", async (row) => {
  const clock = leaseClock();
  await openEditor(row);
  const field = screen.getByDisplayValue(fact);
  const requests = vi.mocked(globalThis.fetch).mock.calls.length;
  clock.pass(12_500);
  await waitFor(
    () => {
      expect(vi.mocked(globalThis.fetch).mock.calls.length).toBeGreaterThan(requests);
    },
    { timeout: beforeDeadline },
  );
  clock.pass(3_000);
  await new Promise((resolve) => {
    setTimeout(resolve, 1_200);
  });
  expect(field.isConnected).toBe(true);
  expect(field).toHaveValue(fact);
});

/** Runs into the deadline with the replies held, so that access is being checked. */
const mask = async (clock: ReturnType<typeof leaseClock>) => {
  server = "HELD";
  clock.pass(15_500);
  await factLeaves();
};
const grant = () => {
  server = "CURRENT";
  held.resolve(undefined);
};
const textField = () => {
  const field = screen.getByDisplayValue(fact);
  if (!(field instanceof HTMLInputElement || field instanceof HTMLTextAreaElement)) {
    throw new Error("The editor shows its fact in a text field.");
  }
  return field;
};

it.each(editors)(
  "gives the $editor editor its fact, focus and caret back once access is granted",
  async (row) => {
    const clock = leaseClock();
    await openEditor(row);
    const field = textField();
    act(() => {
      field.focus();
    });
    fireEvent.select(field, { target: { selectionStart: 3, selectionEnd: 7 } });
    const [dialog] = screen.getAllByRole("dialog");
    await mask(clock);

    expect(screen.getAllByRole("dialog")).toEqual([dialog]);
    expect(field).toHaveValue("");
    expect(field).toHaveAttribute("readonly");
    expect(field).not.toBeDisabled();
    expect(field).toHaveFocus();
    expect(field).toHaveAccessibleDescription(/Loading/u);
    fireEvent.change(field, { target: { value: "typed over a hidden value" } });
    expect(field).toHaveValue("");

    grant();
    await waitFor(() => {
      expect(field).toHaveValue(fact);
    });
    expect(field).not.toHaveAttribute("readonly");
    expect(field).toHaveFocus();
    expect([field.selectionStart, field.selectionEnd]).toEqual([3, 7]);
  },
);

it.each(editors)("keeps what the person typed in the $editor editor", async (row) => {
  const clock = leaseClock();
  await openEditor(row);
  const field = textField();
  await userEvent.clear(field);
  await userEvent.type(field, "Own words");
  server = "HELD";
  clock.pass(15_500);
  // The rest of the page is hidden; the person's own words are not a fact of the server.
  await waitFor(() => {
    expect(onPage()).not.toContain(fact);
  });
  await userEvent.type(field, " go on");
  expect(field).toHaveValue("Own words go on");
  grant();
  await waitFor(() => {
    expect(field).not.toHaveAccessibleDescription(/Loading/u);
  });
  expect(field).toHaveValue("Own words go on");
  expect(field).toHaveFocus();
});

it.each([
  { entry: "an edit that went back to the original value", composes: false },
  { entry: "a composition that changed nothing yet", composes: true },
])("treats $entry as the person's draft", async ({ composes }) => {
  const clock = leaseClock();
  await openEditor(editors[0]!);
  const field = textField();
  field.focus();
  if (composes) {
    fireEvent.compositionStart(field);
  } else {
    await userEvent.type(field, "x{Backspace}");
  }
  server = "HELD";
  clock.pass(15_500);
  await waitFor(() => {
    expect(screen.queryByText(/PRIVATE-EDITOR-FACT/u)).toBeNull();
    expect(screen.getByText("Loading current case…")).toBeVisible();
  });
  expect(field).toHaveValue(fact);
  expect(field).not.toHaveAttribute("readonly");
  fireEvent.change(field, { target: { value: `${fact} composed` } });
  expect(field).toHaveValue(`${fact} composed`);
});

const typedSeeds = {
  "field:policyNumber": fact,
  "field:incidentDate": "2031-07-19",
  "field:claimedAmount": "8642.75",
  "field:claimedCurrency": "EUR",
};
const typedCase = caseDocumentInput(
  {
    actions: [
      operationAffordance(
        "case.amendRegistration",
        { kind: "CASE", target, expectedRevision: 1 },
        typedSeeds,
        [
          "field:policyNumber",
          "field:incidentDate",
          "field:claimedAmount",
          "field:claimedCurrency",
          "field:insurerClaimReference",
        ],
      ),
    ],
  },
  currentCase.screen,
);
/** The registration editor with a date, an amount and a currency besides its text. */
const openTypedEditor = async (store = new SessionDraft()) => {
  const answer = answers["case.get"]!;
  answers["case.get"] = () => succeeded(typedCase);
  await openEditor(editors[0]!, store);
  return () => {
    answers["case.get"] = answer;
  };
};
const segments = () =>
  Array.from(document.querySelectorAll('[role="spinbutton"]'), (part) => part.textContent).join("");

it("hides a date, an amount and a currency and gives them back", async () => {
  const clock = leaseClock();
  const restore = await openTypedEditor();
  try {
    const amount = screen.getByRole<HTMLInputElement>("textbox", { name: "Claimed amount" });
    const shown = { date: segments(), amount: amount.value };
    expect(shown.date).toContain("2031");
    expect(shown.amount).toContain("8");
    expect(onPage()).toContain("EUR");
    await mask(clock);
    expect(segments()).not.toContain("2031");
    expect(amount).toHaveValue("");
    for (const hidden of ["2031", "8642", "8,642", "EUR"]) {
      expect(onPage()).not.toContain(hidden);
    }
    grant();
    await waitFor(() => {
      expect(amount).toHaveValue(shown.amount);
    });
    expect(segments()).toBe(shown.date);
    expect(onPage()).toContain("EUR");
  } finally {
    restore();
  }
});

it("keeps only what the person entered for a new session, also while the rest is hidden", async () => {
  const store = new SessionDraft();
  const kept = vi.spyOn(store, "record");
  const clock = leaseClock();
  const restore = await openTypedEditor(store);
  try {
    const own = screen.getByRole("textbox", { name: "Insurer claim reference" });
    await userEvent.type(own, "Own");
    await mask(clock);
    await userEvent.type(own, " words");
    const recorded = kept.mock.calls
      .map(([draft]) => draft)
      .filter(({ key }) => key.includes("case.amendRegistration"));
    expect(recorded.at(-1)?.values).toEqual({ "field:insurerClaimReference": "Own words" });
    for (const draft of recorded) {
      expect(Object.keys(draft.values)).not.toContain("field:policyNumber");
      expect(draft.omitted).toEqual([]);
      expect(draft.dates).toEqual({});
    }
    expect(JSON.stringify(recorded)).not.toMatch(/PRIVATE-EDITOR-FACT|2031|8642|EUR/u);
  } finally {
    restore();
  }
});

it("leaves the prefilled name of an account out of what it keeps for a new session", async () => {
  const store = new SessionDraft();
  const kept = vi.spyOn(store, "record");
  const clock = leaseClock();
  await openEditor(
    editors.find(({ editor }) => editor === "person")!,
    store,
  );
  const contact = screen.getByRole("textbox", { name: /^Contact details/u });
  await userEvent.type(contact, "Own");
  await mask(clock);
  await userEvent.type(contact, " words");
  const recorded = kept.mock.calls.map(([draft]) => draft);
  expect(recorded.at(-1)?.values).toEqual({ "input:profile.contact": "Own words" });
  expect(JSON.stringify(recorded)).not.toContain(fact);
});

it("starts no request and reports no entry while its values are hidden", async () => {
  const clock = leaseClock();
  await openEditor(editors[0]!);
  await mask(clock);
  const requests = vi
    .mocked(globalThis.fetch)
    .mock.calls.filter(([address]) => requestAddress(address).includes("operation"));
  const review = screen.getByRole("button", { name: "Review changes" });
  expect(review).toHaveAttribute("aria-disabled", "true");
  await userEvent.click(review);
  fireEvent.submit(document.querySelector("form.operation-form")!);
  expect(
    vi
      .mocked(globalThis.fetch)
      .mock.calls.filter(([address]) => requestAddress(address).includes("operation")),
  ).toEqual(requests);
  expect(screen.queryByRole("alert")).toBeNull();
});

it.each(editors)("ends the $editor editor for another requester", async (row) => {
  const clock = leaseClock();
  await openEditor(row);
  const field = textField();
  const answer = answers["context"]!;
  answers["context"] = () =>
    succeeded({
      ...requester,
      subject: { ...requester.subject, actorId: "40000000-0000-4000-8000-000000000004" },
    });
  try {
    await mask(clock);
    grant();
    // An address of its own opens a new editor, with what the new requester may see.
    await waitFor(() => {
      expect(field.isConnected).toBe(false);
    });
  } finally {
    answers["context"] = answer;
  }
});

it.each([
  { page: "visible", state: "visible" },
  { page: "hidden", state: "hidden" },
] as const)("ends the editor at once when the session is lost in a $page page", async (row) => {
  const session = wireReply("session");
  if (session.outcome.kind !== "SUCCEEDED") {
    throw new Error("A session is required.");
  }
  const { data } = session.outcome;
  let authenticated = true;
  const answer = vi.mocked(globalThis.fetch).getMockImplementation()!;
  vi.mocked(globalThis.fetch).mockImplementation((address, options) =>
    requestAddress(address) === "/api/session"
      ? Promise.resolve(
          endpointResponse("session", {
            outcome: {
              ...session.outcome,
              data: { ...data, authenticated, antiforgeryToken: "lost" },
            } as typeof session.outcome,
          }),
        )
      : answer(address, options),
  );
  navigate(editors[0]!.path, true);
  render(<App />);
  await waitFor(() => {
    expect(screen.getByDisplayValue(fact)).toBeVisible();
  });
  const field = textField();
  const visibility = vi.spyOn(document, "visibilityState", "get").mockReturnValue(row.state);
  fireEvent(document, new Event("visibilitychange"));
  if (row.state === "hidden") {
    expect(onPage()).not.toContain(fact);
    expect(field.isConnected).toBe(true);
  }

  authenticated = false;
  act(() => {
    reportSessionLoss("lost");
  });
  // Its component is gone, and with it everything it kept.
  expect(field.isConnected).toBe(false);
  expect(onPage()).not.toContain(fact);
  visibility.mockReturnValue("visible");
  fireEvent(document, new Event("visibilitychange"));
  await act(async () => {
    await new Promise((resolve) => {
      setTimeout(resolve, 100);
    });
  });
  expect(onPage()).not.toContain(fact);
});

/** The case's own answer offers neither the reminder of a list nor a payment. */
it.each(editors)(
  "goes on with the $editor editor and what was typed after another view was refused",
  async (row) => {
    const clock = leaseClock();
    await openEditor(row);
    const own = "Typed before";
    const { name } = textField() as HTMLInputElement;
    const field = () => document.querySelector(`[role="dialog"] [name="${name}"]`);
    await userEvent.clear(field()!);
    await userEvent.type(field()!, own);
    const reads = (endpoint: string) =>
      vi
        .mocked(globalThis.fetch)
        .mock.calls.filter(([address]) => requestAddress(address) === `/api/${endpoint}`).length;
    const before = { refused: reads("work.views"), context: reads("context") };
    refusedView = "work.views";
    clock.pass(12_500);
    // The refresh reads the requester once, and again after the refusal masked the page.
    await waitFor(
      () => {
        expect(reads("work.views")).toBeGreaterThan(before.refused);
        expect(reads("context")).toBeGreaterThan(before.context + 1);
      },
      { interval: 5, timeout: beforeDeadline },
    );
    await act(async () => {
      await new Promise((resolve) => {
        setTimeout(resolve, 300);
      });
    });
    await waitFor(
      () => {
        expect(field()).toHaveValue(own);
        expect(field()).toBeEnabled();
      },
      { timeout: beforeDeadline },
    );
  },
);

it.each(editors.filter(({ editor }) => ["case", "payment", "listed reminder"].includes(editor)))(
  "closes the $editor editor and says so when its entry no longer offers the action",
  async (row) => {
    const clock = leaseClock();
    await openEditor(row);
    await userEvent.type(textField(), " and more");
    entryOffered = false;
    refusedView = "work.views";
    clock.pass(12_500);
    await waitFor(
      () => {
        expect(document.querySelector("form.operation-form")).toBeNull();
        expect(within(screen.getByRole("dialog")).getByRole("alert")).toHaveTextContent(
          /unavailable/iu,
        );
      },
      { timeout: beforeDeadline },
    );
    // Nothing of the form is left to protect, so closing it asks nothing.
    await userEvent.click(
      within(screen.getByRole("dialog")).getAllByRole("button", { name: "Close" })[0]!,
    );
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).toBeNull();
    });
  },
);

it.each(editors)(
  "closes the $editor editor and says why when its item is no longer readable",
  async (row) => {
    const clock = leaseClock();
    await openEditor(row);
    await userEvent.type(textField(), " and more");
    server = "REFUSED";
    clock.pass(12_500);
    await waitFor(
      () => {
        expect(document.querySelector("form.operation-form")).toBeNull();
        expect(onPage()).not.toContain(fact);
        expect(screen.getAllByRole("alert").map(({ textContent }) => textContent)).toEqual(
          expect.arrayContaining([
            expect.stringMatching(/unavailable|you do not have access to it/iu),
          ]),
        );
      },
      { timeout: beforeDeadline },
    );
  },
);

describe("the form of an account after another view was refused", () => {
  const typed = "Typed contact details";
  const contact = () => screen.queryByRole("textbox", { name: /^Contact details/u });
  const refuseOnce = async (
    view: string,
    clock: ReturnType<typeof leaseClock>,
    meanwhile: () => void = () => undefined,
  ) => {
    await openEditor(editors.find(({ editor }) => editor === "person")!);
    await userEvent.type(contact()!, typed);
    const requests = vi.mocked(globalThis.fetch).mock.calls.length;
    refusedView = view;
    meanwhile();
    clock.pass(12_500);
    await waitFor(
      () => {
        expect(
          vi
            .mocked(globalThis.fetch)
            .mock.calls.slice(requests)
            .map(([address]) => requestAddress(address)),
        ).toContain(`/api/${view}`);
      },
      { timeout: beforeDeadline },
    );
  };

  it("goes on with the control of the account's next answer and what was typed", async () => {
    const clock = leaseClock();
    await refuseOnce("work.views", clock, () => {
      offeredName = "Name in the next answer";
    });
    await waitFor(
      () => {
        expect(contact()).toHaveValue(typed);
        expect(screen.getByRole("textbox", { name: /^Name/u })).toHaveValue(offeredName);
      },
      { timeout: beforeDeadline },
    );
    expect(contact()).toBeEnabled();
  });

  it("keeps the revision it was opened at when the account changed meanwhile", async () => {
    const clock = leaseClock();
    answers["operation.preview"] = () => refused;
    try {
      await refuseOnce("work.views", clock, () => {
        accountRevision = 2;
      });
      await waitFor(
        () => {
          expect(contact()).toHaveValue(typed);
          expect(contact()).toBeEnabled();
        },
        { timeout: beforeDeadline },
      );
      await userEvent.click(screen.getByRole("button", { name: "Review changes" }));
      const previews = () =>
        vi
          .mocked(globalThis.fetch)
          .mock.calls.filter(([address]) => requestAddress(address).endsWith("operation.preview"))
          .map(([, request]) => JSON.parse(request!.body as string) as unknown);
      await waitFor(() => {
        expect(previews()).toHaveLength(1);
      });
      // The server refuses this revision, so the person learns of the change before anything is saved.
      expect(previews()[0]).toMatchObject({
        task: "people.setProfile",
        binding: { kind: "PEOPLE", actorId, expectedRevision: 1 },
      });
    } finally {
      delete answers["operation.preview"];
    }
  });

  it("closes and says so when the account no longer offers the action", async () => {
    const clock = leaseClock();
    await openEditor(editors.find(({ editor }) => editor === "person")!);
    offered = false;
    refusedView = "work.views";
    clock.pass(12_500);
    await waitFor(
      () => {
        // Its account is shown again, without the form.
        expect(screen.getByRole("dialog")).toHaveTextContent(`${fact} person`);
        expect(contact()).not.toBeInTheDocument();
      },
      { timeout: beforeDeadline },
    );
    expect(within(screen.getByRole("dialog")).getByRole("alert")).toHaveTextContent(
      /unavailable/iu,
    );
  });

  it("brings the form of a new account back with what was typed", async () => {
    const clock = leaseClock();
    navigate("/people", true);
    render(<Dashboard />);
    await userEvent.click(await screen.findByRole("button", { name: "Add account" }, opening));
    await userEvent.click(
      await screen.findByRole("menuitem", { name: "Add from access request" }, opening),
    );
    const name = () => screen.queryByRole("textbox", { name: /^Name/u });
    await waitFor(() => {
      expect(name()).toBeVisible();
    }, opening);
    await userEvent.type(name()!, typed);
    refusedView = "work.views";
    clock.pass(12_500);
    await waitFor(
      () => {
        expect(name()).toBeNull();
      },
      { interval: 5, timeout: beforeDeadline },
    );
    await waitFor(
      () => {
        expect(name()).toHaveValue(typed);
      },
      { timeout: beforeDeadline },
    );
    expect(name()).toBeEnabled();
  });

  it("closes the form of an access request, whose control no other answer offers", async () => {
    const clock = leaseClock();
    navigate("/people", true);
    render(<Dashboard />);
    const requests = await screen.findByRole("region", { name: "Access requests" }, opening);
    await userEvent.click(await within(requests).findByRole("button", { name: /Add/u }, opening));
    const name = () => screen.queryByRole("textbox", { name: /^Name/u });
    await waitFor(() => {
      expect(name()).toHaveValue(fact);
    }, opening);
    refusedView = "work.views";
    clock.pass(12_500);
    expect(await screen.findByRole("alert", {}, { timeout: beforeDeadline })).toHaveTextContent(
      /unavailable/iu,
    );
    expect(name()).toBeNull();
  });

  it("closes with its page when the list of accounts was refused", async () => {
    const clock = leaseClock();
    await refuseOnce("people.list", clock);
    await waitFor(
      () => {
        expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      },
      { timeout: beforeDeadline },
    );
    refusedView = null;
    await userEvent.click(await screen.findByRole("button", { name: "Try again" }));
    await screen.findByText("1 account shown");
    expect(contact()).not.toBeInTheDocument();
  });
});

it.each(editors)(
  "keeps what the person typed in the $editor editor when their own access changed",
  async (row) => {
    const clock = leaseClock();
    await openEditor(row);
    const own = "Typed before the change";
    const { name } = textField() as HTMLInputElement;
    const field = () => document.querySelector(`[role="dialog"] [name="${name}"]`);
    await userEvent.clear(field()!);
    await userEvent.type(field()!, own);
    authorityVersion = 2;
    clock.pass(12_500);
    await waitFor(
      () => {
        expect(
          vi
            .mocked(globalThis.fetch)
            .mock.calls.filter(([address]) => requestAddress(address) === "/api/context").length,
        ).toBeGreaterThan(1);
      },
      { timeout: beforeDeadline },
    );
    await act(async () => {
      await new Promise((resolve) => {
        setTimeout(resolve, 300);
      });
    });
    await waitFor(() => {
      expect(field()).toHaveValue(own);
      expect(field()).toBeEnabled();
    });
  },
);

describe("a change of the requester's own access", () => {
  const changeAccess = (clock: ReturnType<typeof leaseClock>, next: Server) => {
    authorityVersion += 1;
    server = next;
    clock.pass(12_500);
  };
  const answerAll = () => {
    server = "CURRENT";
    held.resolve(undefined);
  };
  const asked = (endpoint: string) =>
    vi
      .mocked(globalThis.fetch)
      .mock.calls.filter(([address]) => requestAddress(address) === `/api/${endpoint}`).length;

  it("shows nothing that was read before it, also on pages that were left", async () => {
    const clock = leaseClock();
    navigate("/cases?view=ALL", true);
    render(<Dashboard />);
    await screen.findByText(`${fact} row`, {}, opening);
    act(() => {
      navigate(casePath(caseId));
    });
    await screen.findByRole("button", { name: "Edit handling summary" }, opening);
    const before = asked("case.list");
    changeAccess(clock, "ACCESS");
    // Long before the deadline, and with no other answer yet.
    await factLeaves(beforeDeadline);
    act(() => {
      navigate("/cases?view=ALL");
    });
    await waitFor(() => {
      expect(asked("case.list")).toBeGreaterThan(before);
    });
    expect(onPage()).not.toContain(fact);
    answerAll();
    await screen.findByText(`${fact} row`);
  });

  it.each(editors)(
    "closes the $editor editor and says why when its item is no longer readable",
    async (row) => {
      const clock = leaseClock();
      await openEditor(row);
      await userEvent.type(textField(), " and more");
      changeAccess(clock, "REFUSED");
      await waitFor(
        () => {
          expect(document.querySelector("form.operation-form")).toBeNull();
          expect(onPage()).not.toContain(fact);
        },
        { timeout: beforeDeadline },
      );
      await waitFor(() => {
        expect(screen.getAllByRole("alert").map(({ textContent }) => textContent)).toEqual(
          expect.arrayContaining([
            expect.stringMatching(/unavailable|you do not have access to it/iu),
          ]),
        );
      });
      expect(screen.queryByRole("button", { name: "Review changes" })).toBeNull();
    },
  );

  it("closes the form of an access request that is no longer readable", async () => {
    const clock = leaseClock();
    navigate("/people", true);
    render(<Dashboard />);
    const requests = await screen.findByRole("region", { name: "Access requests" }, opening);
    await userEvent.click(await within(requests).findByRole("button", { name: /Add/u }, opening));
    await waitFor(() => {
      expect(screen.getByRole("textbox", { name: /^Name/u })).toHaveValue(fact);
    }, opening);
    changeAccess(clock, "REFUSED");
    await waitFor(
      () => {
        expect(document.querySelector("form.operation-form")).toBeNull();
        expect(onPage()).not.toContain(fact);
        expect(onPage()).not.toContain("requesting-subject");
      },
      { timeout: beforeDeadline },
    );
    expect(screen.getAllByRole("alert").map(({ textContent }) => textContent)).toEqual(
      expect.arrayContaining([expect.stringMatching(/unavailable|you do not have access to it/iu)]),
    );
  });

  it("keeps the workspace for the same person and starts a new one for another", async () => {
    const clock = leaseClock();
    navigate(casePath(caseId), true);
    render(<Dashboard />);
    await screen.findByRole("button", { name: "Edit handling summary" }, opening);
    const workspace = document.querySelector(".workspace-shell")!;
    changeAccess(clock, "CURRENT");
    await waitFor(() => {
      expect(asked("context")).toBeGreaterThan(1);
    });
    await screen.findByRole("button", { name: "Edit handling summary" });
    expect(document.querySelector(".workspace-shell")).toBe(workspace);
    const answer = answers["context"]!;
    answers["context"] = () =>
      succeeded({
        ...requester,
        subject: { ...requester.subject, actorId: "40000000-0000-4000-8000-000000000004" },
      });
    try {
      clock.pass(12_500);
      await waitFor(() => {
        expect(workspace.isConnected).toBe(false);
      });
    } finally {
      answers["context"] = answer;
    }
  });

  describe("under an open review", () => {
    const reviewed = "PRIVATE-REVIEWED-FACT";
    const review = () => ({
      kind: "REVIEWED",
      review: withReviewContext({
        document: {
          screen: { regions: [] },
          subject: {
            kind: "REVIEW",
            confirmation: { kind: "ACKNOWLEDGEMENT" },
            consequence: operationTask("case.amendRegistration").consequence,
          },
          actions: [operationAffordance("case.amendRegistration", amend.binding, {}, [])],
          links: [],
          history: null,
          nextCursor: null,
          basis,
          disclosure: "CURRENT",
        },
        presentation: {
          changes: [
            {
              key: "responsibleActor",
              labelId: "field.responsibleActor.label",
              before: { kind: "TEXT", value: reviewed },
              after: { kind: "TEXT", value: "" },
            },
          ],
        },
      }),
    });
    afterEach(() => {
      delete answers["operation.preview"];
    });
    const openReview = async () => {
      answers["operation.preview"] = review;
      await openEditor(editors[0]!);
      await userEvent.type(textField(), " and more");
      await userEvent.click(screen.getByRole("button", { name: "Review changes" }));
      await screen.findByText(reviewed);
      expect(queryReviewConfirm()).not.toBeNull();
    };

    const change = async (next: Server) => {
      const clock = leaseClock();
      await openReview();
      expect(asked("operation.preview")).toBe(1);
      changeAccess(clock, next);
      await waitFor(
        () => {
          expect(onPage()).not.toContain(reviewed);
          expect(queryReviewConfirm()).toBeNull();
        },
        { timeout: beforeDeadline },
      );
    };
    const reviewAgain = async () => {
      await waitFor(() => {
        expect(screen.getByDisplayValue(`${fact} and more`)).toBeEnabled();
        expect(screen.getByRole("button", { name: "Review changes" })).toBeEnabled();
      });
      expect(onPage()).not.toContain(reviewed);
      await userEvent.click(screen.getByRole("button", { name: "Review changes" }));
      await waitFor(() => {
        expect(asked("operation.preview")).toBe(2);
      });
    };

    it("offers a confirmation only after the person had it reviewed again", async () => {
      await change("ACCESS");
      answerAll();
      await reviewAgain();
      await screen.findByText(reviewed);
      expect(queryReviewConfirm()).not.toBeNull();
      expect(asked("operation.execute")).toBe(0);
    });

    it("offers none when the new access does not cover it", async () => {
      await change("CURRENT");
      refusedView = "operation.preview";
      await reviewAgain();
      await screen.findByRole("alert");
      expect(queryReviewConfirm()).toBeNull();
      expect(onPage()).not.toContain(reviewed);
      expect(asked("operation.execute")).toBe(0);
    });
  });

  it("keeps the note that the person is writing on the case", async () => {
    const answer = answers["case.get"]!;
    const addNote = operationAffordance("note.add", { kind: "NOTE", target }, {}, [
      "input:noteText",
    ]);
    answers["case.get"] = () =>
      succeeded(
        caseDocumentInput(
          { actions: [...currentCase.actions, addNote] },
          {
            regions: [
              ...caseIdentityScreen.regions,
              {
                role: "NOTES",
                titleId: "section.notes.label",
                count: { kind: "notes", value: 0 },
                content: { kind: "TABLE", columns: [], rows: [] },
              },
            ],
          },
        ),
      );
    try {
      const clock = leaseClock();
      navigate(casePath(caseId), true);
      render(<Dashboard />);
      const note = () => screen.queryByRole("textbox", { name: "Note" });
      await waitFor(() => {
        expect(note()).not.toBeNull();
      }, opening);
      await userEvent.type(note()!, "Own note");
      const before = asked("case.get");
      changeAccess(clock, "CURRENT");
      await waitFor(() => {
        expect(asked("case.get")).toBeGreaterThan(before);
      });
      await waitFor(() => {
        expect(note()).toHaveValue("Own note");
      });
    } finally {
      answers["case.get"] = answer;
    }
  });
});

describe("a form whose own request is refused", () => {
  const own = "Typed before";
  const calls = (endpoint?: string) =>
    vi
      .mocked(globalThis.fetch)
      .mock.calls.filter(
        ([address]) => endpoint === undefined || requestAddress(address) === `/api/${endpoint}`,
      );
  const settled = async () => {
    await act(async () => {
      await new Promise((resolve) => {
        setTimeout(resolve, 400);
      });
    });
  };
  /** The server's review of the command it was last asked about. */
  const reviewed = () => {
    const command = operationRequest(calls("operation.preview").at(-1)![1]!.body);
    return humanReviewEnvelope(
      command,
      { target, confirmation: { kind: "ACKNOWLEDGEMENT" } },
      workBasis,
      { regions: [] },
      { changes: [] },
    ).outcome;
  };
  let release: MockInstance<Openings["release"]>;
  beforeEach(() => {
    release = vi.spyOn(Openings.prototype, "release");
  });
  afterEach(() => {
    delete answers["operation.preview"];
    delete answers["operation.execute"];
  });
  const edit = async (row: (typeof editors)[number]) => {
    await openEditor(row);
    const { name } = textField() as HTMLInputElement;
    const field = () =>
      document.querySelector<HTMLInputElement>(`[role="dialog"] [name="${name}"]`);
    await userEvent.clear(field()!);
    await userEvent.type(field()!, own);
    return field;
  };
  const askForReview = () => userEvent.click(screen.getByRole("button", { name: /^Review/u }));
  /** `then` runs with the refusal, before the page can ask anything again. */
  const requests = [
    {
      request: "review",
      refuse: async (then = () => undefined as void) => {
        answers["operation.preview"] = () => {
          then();
          return refused;
        };
        await askForReview();
      },
    },
    {
      request: "command",
      refuse: async (then = () => undefined as void) => {
        answers["operation.preview"] = reviewed;
        await askForReview();
        const confirm = await waitForReviewConfirm();
        await waitFor(() => {
          expect(confirm).toBeEnabled();
        });
        answers["operation.execute"] = () => {
          then();
          return refused;
        };
        await userEvent.click(confirm);
      },
    },
  ];
  const cases = editors.flatMap((row) =>
    requests.map(({ request, refuse }) => ({ editor: row.editor, row, request, refuse })),
  );

  it.each(cases)(
    "releases the $editor editor's facts and asks the page once more after a refused $request",
    async ({ refuse, row }) => {
      const field = await edit(row);
      const context = calls("context").length;
      expect(release).not.toHaveBeenCalled();
      await refuse();
      await waitFor(() => {
        expect(release).toHaveBeenCalledTimes(1);
      });
      await waitFor(() => {
        expect(field()).toHaveValue(own);
        expect(field()).toBeEnabled();
      });
      await settled();
      expect(release).toHaveBeenCalledTimes(1);
      expect(calls("context")).toHaveLength(context + 1);
      expect(
        within(screen.getByRole("dialog"))
          .getAllByRole("alert")
          .map(({ textContent }) => textContent),
      ).toContainEqual(expect.stringMatching(/you do not have access to it/u));
      expect(queryReviewConfirm()).toBeNull();
    },
  );

  it.each(cases.filter(({ editor }) => !editor.startsWith("work")))(
    "closes the $editor editor when its item no longer offers the action after a refused $request",
    async ({ refuse, row }) => {
      await edit(row);
      await refuse(() => {
        entryOffered = false;
        offered = false;
      });
      await waitFor(() => {
        expect(document.querySelector("form.operation-form")).toBeNull();
        expect(within(screen.getByRole("dialog")).getByRole("alert")).toHaveTextContent(
          /unavailable/iu,
        );
      });
    },
  );

  it.each(cases)(
    "asks the page once when the $editor editor's $request and its item are both refused",
    async ({ refuse, row }) => {
      await edit(row);
      const context = calls("context").length;
      await refuse(() => {
        server = "REFUSED";
      });
      await factLeaves();
      await settled();
      const asked = calls().length;
      await settled();
      expect(calls()).toHaveLength(asked);
      // The list of accounts and the account are refused as reads of their own, each for the first time.
      const refusedReads = row.editor === "person" ? 2 : 0;
      expect(calls("context")).toHaveLength(context + 1 + refusedReads);
      expect(onPage()).not.toContain(fact);
    },
  );

  it.each(editors)(
    "asks for the review of the $editor editor again once its time is up",
    async (row) => {
      const clock = leaseClock();
      await edit(row);
      answers["operation.preview"] = reviewed;
      await askForReview();
      await waitForReviewConfirm();
      const context = calls("context").length;
      clock.pass(12_500);
      await waitFor(
        () => {
          expect(calls("context")).toHaveLength(context + 1);
        },
        { timeout: beforeDeadline },
      );
      await settled();
      clock.pass(3_000);
      await waitFor(
        () => {
          expect(calls("operation.preview")).toHaveLength(2);
          expect(queryReviewConfirm()).toBeEnabled();
        },
        { timeout: beforeDeadline },
      );
    },
  );

  /** The server asks for a fresh precondition of a case or an account, never of another entry. */
  describe.each(editors.filter(({ editor }) => !["payment", "listed reminder"].includes(editor)))(
    "the $editor editor whose precondition moved",
    (row) => {
      const requested = () =>
        calls("operation.preview").map(
          ([, request]) =>
            (operationRequest(request!.body).binding as { expectedRevision: number })
              .expectedRevision,
        );
      const askForLatest = async (then: () => void) => {
        await edit(row);
        answers["operation.preview"] = () => ({
          kind: "REJECTED",
          rejection: {
            kind: "REFUSED",
            advice: {
              message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
              action: "REFRESH_PRECONDITION",
            },
          },
        });
        await askForReview();
        const latest = await screen.findByRole("button", { name: "Review against latest" });
        answers["operation.preview"] = reviewed;
        then();
        await userEvent.click(latest);
      };

      it("is reviewed at the revision of the latest answer", async () => {
        await askForLatest(() => {
          caseRevision = 7;
          accountRevision = 7;
        });
        await waitFor(() => {
          expect(screen.queryByRole("button", { name: "Review against latest" })).toBeNull();
        });
        if (requested().length === 1) {
          await askForReview();
        }
        await waitForReviewConfirm();
        expect(requested().slice(1)).toEqual([7]);
      });

      it("closes and says so once the latest answer no longer offers the action", async () => {
        await askForLatest(() => {
          entryOffered = false;
          workOffered = false;
          offered = false;
        });
        await waitFor(() => {
          expect(document.querySelector("form.operation-form")).toBeNull();
          expect(onPage()).toMatch(/unavailable/iu);
        });
        expect(requested()).toHaveLength(1);
      });
    },
  );

  it.each(editors)(
    "releases the $editor editor's facts after the renewal of its review is refused",
    async (row) => {
      const clock = leaseClock();
      const field = await edit(row);
      answers["operation.preview"] = reviewed;
      await askForReview();
      await waitForReviewConfirm();
      release.mockClear();
      answers["operation.preview"] = () => refused;
      const context = calls("context").length;
      const previews = calls("operation.preview").length;
      clock.pass(12_500);
      await waitFor(
        () => {
          expect(calls("context")).toHaveLength(context + 1);
        },
        { timeout: beforeDeadline },
      );
      await settled();
      // The page is renewed. The review is as old as its own request, so its time ends now.
      clock.pass(3_000);
      await waitFor(
        () => {
          expect(calls("operation.preview").length).toBeGreaterThan(previews);
          expect(release).toHaveBeenCalledTimes(1);
        },
        { timeout: beforeDeadline },
      );
      await waitFor(() => {
        expect(field()).toHaveValue(own);
        expect(field()).toBeEnabled();
      });
      await settled();
      expect(release).toHaveBeenCalledTimes(1);
      expect(calls("operation.preview")).toHaveLength(previews + 1);
      // One round renewed the page and led to the renewal; its refusal asked once more.
      expect(calls("context")).toHaveLength(context + 2);
      expect(queryReviewConfirm()).toBeNull();
    },
  );
});

describe("a removal whose entry the answer about the case may not hold", () => {
  const entryId = "80000000-0000-4000-8000-000000000001";
  const removals = {
    note: operationAffordance("note.remove", { kind: "NOTE", target, noteId: entryId }),
    attachment: operationAffordance("attachment.withdraw", {
      kind: "ATTACHMENT",
      target,
      attachmentId: entryId,
    }),
    link: operationAffordance("link.remove", { kind: "LINK", target, linkId: entryId }),
  };
  const latestRemoval = operationAffordance("note.remove", {
    kind: "NOTE",
    target,
    noteId: "80000000-0000-4000-8000-000000000002",
  });
  let removable: boolean;
  const entryRow = (column: string, key: string, action: Affordance) => ({
    kind: "TABLE" as const,
    columns: [
      {
        key: column,
        labelId: "label.details",
        prominence: "PRIMARY" as const,
        joins: null,
        isMoney: false,
      },
    ],
    rows: [
      {
        key,
        // Only the entry stops being removable. The newest note always is.
        actions: removable || key !== entryId ? [action] : [],
        values: [{ kind: "TEXT" as const, value: `${fact} ${key}` }],
      },
    ],
  });
  const notes = (key: string, action: Affordance) => ({
    role: "NOTES" as const,
    count: { kind: "notes" as const, value: 2 },
    content: entryRow("noteText", key, action),
  });
  const before = { ...answers };
  beforeEach(() => {
    removable = true;
    answers["case.get"] = () =>
      succeeded(
        caseDocumentInput(
          {
            // The page lets the person write only while the case accepts notes.
            actions: [operationAffordance("note.add", { kind: "NOTE", target })],
            links: [
              {
                rel: "ATTACHMENTS",
                labelId: "section.attachments.label",
                link: { endpoint: "case.attachments", input: { target } },
              },
            ],
          },
          {
            regions: [
              ...caseIdentityScreen.regions,
              notes("latest note", latestRemoval),
              { role: "RELATED_CASES", content: entryRow("reference", entryId, removals.link) },
            ],
          },
        ),
      );
    answers["case.notes"] = () => {
      const [, request] = vi
        .mocked(globalThis.fetch)
        .mock.calls.findLast(([address]) => requestAddress(address) === "/api/case.notes")!;
      const older = (request!.body as string).includes("older");
      return succeeded({
        ...list({
          regions: [older ? notes(entryId, removals.note) : notes("latest note", latestRemoval)],
        }),
        links: [
          {
            rel: "OPEN_CASE",
            labelId: "label.openCase",
            link: { endpoint: "case.get", input: { target } },
          },
        ],
        nextCursor: older ? null : "older",
      });
    };
    answers["case.attachments"] = () => {
      const length = { kind: "COUNT" as const, value: 3 };
      const {
        columns,
        rows: [row],
      } = entryRow("attachmentName", entryId, removals.attachment);
      const delivery = { name: "synthetic.pdf", length: 3, sha256: "a".repeat(64) };
      return succeeded({
        ...list({
          regions: [
            {
              role: "ATTACHMENTS",
              content: {
                kind: "TABLE",
                columns: [
                  columns[0]!,
                  {
                    key: "attachmentLength",
                    labelId: "field.attachmentLength.label",
                    prominence: "SECONDARY",
                    joins: null,
                    isMoney: false,
                  },
                ],
                rows: [
                  {
                    ...row!,
                    values: [{ kind: "NARRATIVE", value: delivery.name }, length],
                    transfers: [
                      {
                        kind: "DOWNLOAD",
                        labelId: "endpoint.attachment.download.label",
                        request: { target, attachmentId: entryId },
                        delivery,
                      },
                    ],
                  },
                ],
              },
            },
          ],
        }),
        attachmentObservation: { caseId, sequence: 3 },
      });
    };
    answers["operation.preview"] = () => refused;
  });
  afterEach(() => {
    delete answers["case.notes"];
    delete answers["case.attachments"];
    delete answers["operation.preview"];
    Object.assign(answers, before);
  });
  const older = async () => {
    await userEvent.click(await screen.findByRole("button", { name: "Show all notes" }, opening));
    await userEvent.click(await screen.findByRole("button", { name: /more notes/iu }, opening));
  };
  const listed = async () => {
    await screen.findByRole("button", { name: "Actions for synthetic.pdf" }, opening);
  };
  const rows = [
    { entry: "older note", task: removals.note.task, label: /^remove(?! related)/iu, reach: older },
    {
      entry: "attachment",
      task: removals.attachment.task,
      label: /withdraw/iu,
      reach: listed,
    },
    { entry: "link", task: removals.link.task, label: /remove related case/iu, reach: listed },
  ];
  /** The entry's own menu is the one that offers the removal. */
  const choose = async (label: RegExp) => {
    await waitFor(() => {
      expect(onPage()).toContain(entryId);
    }, opening);
    // The older note stands behind the newest one.
    for (const menu of screen.getAllByRole("button", { name: /^Actions for/u }).toReversed()) {
      await userEvent.click(menu);
      const item = screen.queryByRole("menuitem", { name: label });
      if (item !== null) {
        await userEvent.click(item);
        return;
      }
      await userEvent.keyboard("{Escape}");
    }
    throw new Error("Nothing on the page offers the removal.");
  };
  const previews = () =>
    vi
      .mocked(globalThis.fetch)
      .mock.calls.filter(([address]) => requestAddress(address) === "/api/operation.preview")
      .map(([, request]) => {
        const { task, binding } = operationRequest(request!.body);
        return [task, Object.values(binding).includes(entryId)];
      });
  const open = async ({ label, reach }: (typeof rows)[number]) => {
    navigate(casePath(caseId), true);
    render(<Dashboard />);
    await reach();
    await choose(label);
    await screen.findByRole("dialog", {}, opening);
  };
  const reviewAgain = () =>
    within(screen.getByRole("dialog")).queryByRole("button", { name: /^Review/u });

  it.each(rows)(
    "can be reviewed again after a refusal while the $entry is offered",
    async (row) => {
      await open(row);
      // Its review starts by itself, and its refusal takes what the form was opened with.
      await waitFor(() => {
        expect(previews()).toEqual([[row.task, true]]);
        expect(reviewAgain()).toBeEnabled();
      });
      await userEvent.click(reviewAgain()!);
      await waitFor(() => {
        expect(previews()).toEqual([
          [row.task, true],
          [row.task, true],
        ]);
      });
    },
  );

  it.each(rows)("closes and says so once the $entry no longer offers it", async (row) => {
    answers["operation.preview"] = () => {
      removable = false;
      return refused;
    };
    await open(row);
    await waitFor(() => {
      expect(document.querySelector("form.operation-form")).toBeNull();
      expect(within(screen.getByRole("dialog")).getByRole("alert")).toHaveTextContent(
        /unavailable/iu,
      );
    });
  });
});

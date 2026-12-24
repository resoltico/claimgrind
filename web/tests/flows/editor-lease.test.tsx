import type { Affordance, HumanDocument, Screen } from "@contracts/client";
import userEvent from "@testing-library/user-event";
import { beforeEach, afterEach, expect, it, vi } from "vitest";
import { casePath } from "../../src/routing/routes";
import { navigate } from "../../src/routing/navigation";
import { Dashboard } from "../../src/shell/Dashboard";
import { operationAffordance } from "../support/affordances.fixtures";
import {
  caseDocumentInput,
  caseIdentityScreen,
  caseSubject,
} from "../support/case-document.fixtures";
import { activeRequester, requesterLinks } from "../support/human-requester.fixtures";
import { workBasis } from "../support/inputs";
import { leaseClock } from "../support/lease-clock";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { requestAddress } from "../support/transport-response.fixtures";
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

const rename = operationAffordance(
  "people.setProfile",
  { kind: "PEOPLE", actorId, expectedRevision: 1 },
  { "input:profile.displayName": fact },
);

const table = (role: "RESULTS", key: string, actions: ReadonlyArray<Affordance>): Screen => ({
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

type Server = "CURRENT" | "REFUSED" | "ERASED" | "SILENT";
let server: Server;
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
const requester = {
  ...activeRequester,
  links: requesterLinks(["CASES", "PEOPLE", "OPERATIONS"], ["people.list", "people.grants"]),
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
const person: HumanDocument = {
  ...list({
    regions: [{ role: "ACCOUNT", content: { kind: "ENTRIES", entries: [entry("person")] } }],
  }),
  subject: { kind: "PERSON", actorId },
  actions: [rename],
};
const answers: Record<string, () => unknown> = {
  context: () => succeeded(requester),
  "work.views": () => succeeded(workViewsDocument()),
  "case.get": () => (server === "ERASED" ? succeeded(erasedCase) : succeeded(currentCase)),
  "case.timeline": () => succeeded(timelineDocument()),
  "case.list": () =>
    succeeded(list(server === "ERASED" ? { regions: [] } : table("RESULTS", caseId, [assign]))),
  "case.assignees": () => succeeded(list({ regions: [] })),
  "people.list": () => succeeded(list(table("RESULTS", actorId, []))),
  "people.grants": () => (server === "ERASED" ? refused : succeeded(person)),
  "reminder.list": () =>
    succeeded(
      list(server === "ERASED" ? { regions: [] } : table("RESULTS", reminderId, [reschedule])),
    ),
};

beforeEach(() => {
  server = "CURRENT";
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
        server === "REFUSED" && !["context", "work.views"].includes(endpoint) ? refused : answer();
      return Promise.resolve(
        new Response(JSON.stringify({ representation: "HUMAN", outcome }), {
          headers: { "Content-Type": "application/json" },
        }),
      );
    }),
  );
});
afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

/** Everything the page holds: its markup and what its fields contain. */
const onPage = () =>
  [
    document.documentElement.outerHTML,
    ...Array.from(document.querySelectorAll("input, textarea"), (field) =>
      field instanceof HTMLInputElement || field instanceof HTMLTextAreaElement ? field.value : "",
    ),
  ].join("\n");

const chooseFromRow = async (name: string) => {
  await userEvent.click(await screen.findByRole("button", { name: /^Actions/u }));
  await userEvent.click(await screen.findByRole("menuitem", { name }));
};
const editors = [
  { editor: "case", path: `${casePath(caseId)}/acts/case.amendRegistration`, open: null },
  {
    editor: "work of a case",
    path: casePath(caseId),
    open: async () => {
      await userEvent.click(await screen.findByRole("button", { name: "Edit handling summary" }));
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
      await userEvent.click(await screen.findByRole("button", { name: "Update profile" }));
    },
  },
];
const openEditor = async ({ path, open }: (typeof editors)[number]) => {
  navigate(path, true);
  render(<Dashboard />);
  await open?.();
  // The field holds the fact as its value, which is what the editor opened with.
  await waitFor(() => {
    expect(screen.getByRole("dialog").querySelector(`input, textarea`)).not.toBeNull();
    expect(screen.getByDisplayValue(fact)).toBeVisible();
  });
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
    clock.pass(12_500);
    await new Promise((resolve) => {
      setTimeout(resolve, 1_200);
    });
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

import type { Affordance, HumanDocument, RegionRow, Screen } from "@contracts/client";
import userEvent from "@testing-library/user-event";
import { within } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { casePath } from "../../src/routing/routes";
import { navigate } from "../../src/routing/navigation";
import { Dashboard } from "../../src/shell/Dashboard";
import {
  caseDocumentInput,
  caseIdentityScreen,
  caseSubject,
} from "../support/case-document.fixtures";
import { activeRequester, requesterLinks } from "../support/human-requester.fixtures";
import { workBasis } from "../support/inputs";
import { leaseClock } from "../support/lease-clock";
import { onPage } from "../support/page-content";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { endpointResponse, requestAddress } from "../support/transport-response.fixtures";
import { openedTimelineEntry, timelineDocument } from "../support/timeline-document.fixtures";
import { workViewsDocument } from "../support/view-counts.fixtures";

const fact = "PRIVATE-DIALOG-FACT";
const actorId = "10000000-0000-4000-8000-000000000001";
const basis = { kind: "SNAPSHOT", observation: workBasis } as const;
const entry = (key: string) =>
  ({
    key,
    labelId: "label.details",
    prominence: "PRIMARY",
    value: { kind: "TEXT", value: `${fact} ${key}` },
  }) as const;
const section = (key: string) => ({ titleId: "label.details", entries: [entry(key)] });
const row = (key: string): RegionRow => ({
  key,
  values: [{ kind: "TEXT", value: key }],
  detail: { summary: null, highlights: [], sections: [section(key)] },
});
const document = (view: Screen): HumanDocument => ({
  screen: view,
  subject: { kind: "LIST" },
  actions: [],
  links: [],
  history: null,
  nextCursor: null,
  basis,
  disclosure: "CURRENT",
});
const table = (
  role: "RESULTS" | "ACCESS" | "PAYMENTS",
  rows: ReadonlyArray<RegionRow>,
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
        rows,
      },
    },
  ],
});
const refusal = {
  kind: "REJECTED",
  rejection: {
    kind: "REFUSED",
    advice: {
      message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
      action: "ASK_FOR_ACCESS",
    },
  },
};
const offered = { seeds: {}, editable: [], choices: {}, blocked: null } as const;
const endOwn: Affordance = {
  ...offered,
  task: "session.terminateOwn",
  labelId: "endpoint.session.terminateOwn.label",
  binding: { kind: "COMMAND", request: { command: "session.terminateOwn" } },
};
const endPerson: Affordance = {
  ...offered,
  task: "people.terminateSessions",
  labelId: "endpoint.people.terminateSessions.label",
  binding: {
    kind: "COMMAND",
    request: { command: "people.terminateSessions", "input:actorId": actorId },
  },
};

let payments: ReadonlyArray<RegionRow> | null;
let refused: string | null;
let requesterState: "ACTIVE" | "NO_ROLES";
let held: Promise<undefined> | null;
let termination: { reply: PromiseWithResolvers<Response>; sent: boolean; aborted: boolean };
const answers: Record<string, () => HumanDocument> = {
  context: () => ({
    ...activeRequester,
    subject: { ...activeRequester.subject, state: requesterState },
    actions: [endOwn],
    links: requesterLinks(["CASES", "PEOPLE", "OPERATIONS"], ["people.list", "people.grants"]),
    basis,
  }),
  "work.views": () => workViewsDocument(),
  "case.get": () =>
    caseDocumentInput(
      { actions: [], history: "FULL" },
      {
        regions: [
          ...caseIdentityScreen.regions,
          ...(payments === null ? [] : table("PAYMENTS", payments).regions),
        ],
      },
    ),
  "case.timeline": () =>
    timelineDocument([{ ...openedTimelineEntry, details: [section("event")] }]),
  "people.list": () => document(table("RESULTS", [])),
  "people.grants": () => ({
    ...document(table("ACCESS", [row("grant")])),
    subject: { kind: "PERSON", actorId },
    actions: [endPerson],
  }),
};
beforeEach(() => {
  payments = [row("payment")];
  refused = null;
  requesterState = "ACTIVE";
  held = null;
  termination = { reply: Promise.withResolvers(), sent: false, aborted: false };
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>((address, init) => {
      const endpoint = requestAddress(address).replace("/api/", "");
      if (endpoint.includes("terminate")) {
        termination.sent = true;
        init?.signal?.addEventListener("abort", () => {
          termination.aborted = true;
        });
        return termination.reply.promise;
      }
      const answer = answers[endpoint];
      if (answer === undefined) {
        throw new Error(`The page asked for ${endpoint}, which this test does not answer.`);
      }
      const reply = () =>
        endpointResponse(endpoint, {
          representation: "HUMAN",
          outcome: endpoint === refused ? refusal : { kind: "SUCCEEDED", document: answer() },
        });
      return held === null ? Promise.resolve(reply()) : held.then(reply);
    }),
  );
});
afterEach(() => {
  sessionStorage.clear();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});
vi.setConfig({ testTimeout: 60_000 });
const opening = { timeout: 30_000 };
const press = async (name: string | RegExp) => {
  await userEvent.click(await screen.findByRole("button", { name }, opening));
};
const viewDetails = async (name: string) => {
  await press(`Actions for ${name}`);
  await userEvent.click(await screen.findByRole("menuitem", { name: "View details" }));
};
const payment = {
  view: "a payment",
  path: casePath(caseSubject.caseId),
  title: "View details",
  origin: "Actions for payment",
  open: () => viewDetails("payment"),
};
const account = {
  view: "ending an account's sessions",
  path: `/people/${actorId}`,
  title: "End this account’s ClaimGrind browser sessions",
  origin: "End this account’s ClaimGrind browser sessions",
  open: () => press("End this account’s ClaimGrind browser sessions"),
};
const own = {
  view: "ending one's own sessions",
  path: "/settings",
  title: "End my ClaimGrind browser sessions",
  origin: "End my ClaimGrind browser sessions",
  open: () => press("End my ClaimGrind browser sessions"),
};
const views = [
  payment,
  account,
  {
    view: "a recorded event",
    path: casePath(caseSubject.caseId),
    title: "View details",
    origin: "View details",
    open: () => press("View details"),
  },
  {
    view: "a row over an account",
    path: `/people/${actorId}`,
    title: "View details",
    origin: "Actions for grant",
    open: () => viewDetails("grant"),
  },
  own,
];
const openDialog = async ({ path, title, open }: (typeof views)[number]) => {
  const clock = leaseClock();
  navigate(path, true);
  render(<Dashboard />);
  await open();
  return { clock, dialog: await screen.findByRole("dialog", { name: title }, opening) };
};
/** Runs into the deadline with the replies held, so that access is being checked. */
const mask = async (clock: ReturnType<typeof leaseClock>) => {
  const { promise, resolve } = Promise.withResolvers<undefined>();
  held = promise;
  clock.pass(15_500);
  await waitFor(() => {
    expect(onPage()).not.toContain(fact);
    expect(screen.queryByRole("button", { name: /^Actions for/u })).toBeNull();
  });
  return () => {
    held = null;
    resolve(undefined);
  };
};

it.each(views)("keeps the dialog of $view open while access is checked", async (view) => {
  const { clock, dialog } = await openDialog(view);
  const before = dialog.textContent;
  const grant = await mask(clock);
  expect(dialog).toBeVisible();
  expect(await within(dialog).findByRole("status")).toHaveTextContent("Loading…");
  grant();
  await waitFor(() => {
    expect(dialog).toHaveTextContent(before);
  });
  expect(dialog.isConnected).toBe(true);
  expect(within(dialog).queryByRole("status")).toBeNull();
  await userEvent.keyboard("{Escape}");
  await waitFor(() => {
    expect(dialog.isConnected).toBe(false);
    expect(globalThis.document.activeElement).toHaveAccessibleName(view.origin);
  });
});

it("keeps the dialog open for someone without a role as well", async () => {
  requesterState = "NO_ROLES";
  const { clock, dialog } = await openDialog(own);
  const grant = await mask(clock);
  expect(await within(dialog).findByRole("status")).toHaveTextContent("Loading…");
  grant();
  await waitFor(() => {
    expect(within(dialog).queryByRole("status")).toBeNull();
  });
  expect(dialog.isConnected).toBe(true);
});

it.each([
  { answer: "lists no payments", next: [] },
  { answer: "has no list of payments", next: null },
])("closes the details of a payment once the next answer $answer", async ({ next }) => {
  const { clock, dialog } = await openDialog(payment);
  const grant = await mask(clock);
  payments = next;
  grant();
  await waitFor(() => {
    expect(dialog.isConnected).toBe(false);
  });
});

it("closes the details once a read is refused", async () => {
  const { clock, dialog } = await openDialog(payment);
  const grant = await mask(clock);
  refused = "case.get";
  grant();
  await waitFor(() => {
    expect(dialog.isConnected).toBe(false);
  });
});

it("lets the request to end sessions finish while access is checked", async () => {
  const { clock, dialog } = await openDialog(account);
  await userEvent.click(within(dialog).getByRole("button", { name: account.title }));
  await waitFor(() => {
    expect(termination.sent).toBe(true);
  });
  const grant = await mask(clock);
  expect(termination.aborted).toBe(false);
  termination.reply.resolve(
    endpointResponse("people.terminateSessions", {
      representation: "HUMAN",
      outcome: { kind: "SUCCEEDED", self: false, document: document({ regions: [] }) },
    }),
  );
  await waitFor(() => {
    expect(dialog.isConnected).toBe(false);
  });
  grant();
  await screen.findByRole("button", { name: account.title });
});

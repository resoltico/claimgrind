import type { HumanAdvice, HumanDocument, Region, Screen } from "@contracts/client";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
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

const { caseId } = caseSubject;
const reminderId = "30000000-0000-4000-8000-000000000003";
const basis = { kind: "SNAPSHOT", observation: workBasis } as const;
const target = { kind: "ID", caseId } as const;
const amend = operationAffordance(
  "case.amendRegistration",
  { kind: "CASE", target, expectedRevision: 1 },
  { "field:policyNumber": "POLICY-1" },
  ["field:policyNumber"],
);
const reschedule = operationAffordance(
  "reminder.update",
  { kind: "REMINDER", target, reminderId, expectedRevision: 3 },
  { "input:reminderAction": "Call the insurer" },
);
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
const nextReminders = {
  role: "NEXT_REMINDERS",
  content: {
    kind: "TABLE",
    columns: [
      {
        key: "action",
        labelId: "label.details",
        prominence: "PRIMARY",
        joins: null,
        isMoney: false,
      },
    ],
    rows: [
      {
        key: reminderId,
        actions: [reschedule],
        values: [{ kind: "TEXT", value: "Call the insurer" }],
      },
    ],
  },
} as const satisfies Region;
const refusal = (advice: HumanAdvice) => ({
  kind: "REJECTED",
  rejection: { kind: "REFUSED", advice },
});
const accessRefused = refusal({
  message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
  action: "ASK_FOR_ACCESS",
});
const notices = [
  {
    notice: "what the action needs from the case",
    path: `${casePath(caseId)}/acts/case.amendRegistration`,
    open: null,
    value: "POLICY-1",
    fact: "The case must be active.",
    advice: {
      message: {
        messageId: "diagnostic.NOT_OFFERED",
        arguments: [
          {
            key: "requirement",
            value: { kind: "MESSAGE", messageId: "caseRequirement.ACTIVE.label" },
          },
        ],
      },
      action: "REVIEW_LATEST",
    } satisfies HumanAdvice,
  },
  {
    notice: "the state of the reminder",
    path: casePath(caseId),
    open: async () => {
      await userEvent.click(await screen.findByRole("button", { name: /^Actions/u }));
      await userEvent.click(await screen.findByRole("menuitem", { name: "Update reminder" }));
    },
    value: "Call the insurer",
    fact: "Reminder state: Completed",
    advice: {
      message: {
        messageId: "diagnostic.REMINDER_NOT_OFFERED",
        arguments: [
          {
            key: "state",
            value: { kind: "CODE", vocabulary: "reminderState", token: "COMPLETED" },
          },
        ],
      },
      action: "REVIEW_LATEST",
    } satisfies HumanAdvice,
  },
];

let server: "CURRENT" | "SILENT" | "REFUSED";
let commandAdvice: HumanAdvice;
const answers: Record<string, () => unknown> = {
  context: () => ({
    ...activeRequester,
    links: requesterLinks(["CASES", "OPERATIONS"]),
    basis,
  }),
  "work.views": workViewsDocument,
  "case.get": () =>
    caseDocumentInput(
      { actions: [amend] },
      { regions: [...caseIdentityScreen.regions, nextReminders] },
    ),
  "case.timeline": timelineDocument,
  "case.assignees": () => list({ regions: [] }),
};
const outcomeOf = (endpoint: string) => {
  if (endpoint === "operation.preview") {
    return refusal(commandAdvice);
  }
  if (server === "REFUSED" && !["context", "work.views"].includes(endpoint)) {
    return accessRefused;
  }
  const answer = answers[endpoint];
  if (answer === undefined) {
    throw new Error(`The page asked for ${endpoint}, which this test does not answer.`);
  }
  return { kind: "SUCCEEDED", document: answer() };
};
beforeEach(() => {
  server = "CURRENT";
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>((address, options) => {
      const endpoint = requestAddress(address).replace("/api/", "");
      if (server === "SILENT") {
        return Promise.withResolvers<Response>().promise;
      }
      const sent: unknown =
        typeof options?.body === "string" ? JSON.parse(options.body) : undefined;
      const operation =
        endpoint === "operation.preview" &&
        typeof sent === "object" &&
        sent !== null &&
        "operationId" in sent
          ? { operationId: sent.operationId }
          : {};
      return Promise.resolve(
        Response.json({ representation: "HUMAN", ...operation, outcome: outcomeOf(endpoint) }),
      );
    }),
  );
});
afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

const limit = { timeout: 4_000 };
const shown = (fact: string) =>
  waitFor(() => {
    expect(document.body).toHaveTextContent(fact);
  }, limit);
const hidden = (fact: string) =>
  waitFor(() => {
    expect(document.documentElement.outerHTML).not.toContain(fact);
  }, limit);
const refuseCommand = async ({ path, open, value, fact, advice }: (typeof notices)[number]) => {
  commandAdvice = advice;
  navigate(path, true);
  render(<Dashboard />);
  await open?.();
  await userEvent.type(await screen.findByDisplayValue(value), "2");
  const submit = screen.getByRole("dialog").querySelector("button[type=submit]");
  await userEvent.click(submit!);
  await shown(fact);
};

it.each(notices)("keeps $notice while the page is renewed", async (row) => {
  const clock = leaseClock();
  await refuseCommand(row);
  const alert = document.querySelector("[data-error-summary]");
  const renewed = async () => {
    const requests = vi.mocked(globalThis.fetch).mock.calls.length;
    clock.pass(12_500);
    await waitFor(() => {
      expect(vi.mocked(globalThis.fetch).mock.calls.length).toBeGreaterThan(requests + 1);
    }, limit);
    await new Promise((resolve) => {
      setTimeout(resolve, 200);
    });
    // The same element: the page was not masked and shown again in between.
    expect(alert?.isConnected).toBe(true);
    expect(alert).toHaveTextContent(row.fact);
  };
  await renewed();
  await renewed();
});

it.each(notices)("hides $notice while masked and shows it after a renewal", async (row) => {
  const clock = leaseClock();
  await refuseCommand(row);
  server = "SILENT";
  clock.pass(15_500);
  await hidden(row.fact);
  server = "CURRENT";
  window.dispatchEvent(new Event("offline"));
  window.dispatchEvent(new Event("online"));
  await shown(row.fact);
  expect(screen.getByDisplayValue(`${row.value}2`)).toBeVisible();
});

it.each(notices)("drops $notice for good after a refusal", async (row) => {
  const clock = leaseClock();
  await refuseCommand(row);
  server = "REFUSED";
  clock.pass(12_500);
  await hidden(row.fact);
  server = "CURRENT";
  window.dispatchEvent(new Event("offline"));
  window.dispatchEvent(new Event("online"));
  // The editor and the typed text are back, so the notice had its chance to return.
  expect(await screen.findByDisplayValue(`${row.value}2`, {}, limit)).toBeVisible();
  expect(document.documentElement.outerHTML).not.toContain(row.fact);
});

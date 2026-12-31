import type { ViewRefusal } from "@contracts/client";
import { expect, it, vi } from "vitest";
import { navigate } from "../../../src/routing/navigation";
import { parseRoute, type Route } from "../../../src/routing/routes";
import { Dashboard } from "../../../src/shell/Dashboard";
import { mockEndpoint } from "../../support/endpoint-mocks";
import {
  activeRequester,
  requesterLinks,
  viewRefusal,
} from "../../support/human-requester.fixtures";
import { render, screen, waitFor } from "../../support/presentation-test-support";

const caseId = "00000000-0000-4000-8000-000000000001";
/** Where someone whose access covers none of these screens finds which heading. */
const screens: Record<Route["screen"], { path: string; heading: string }> = {
  cases: { path: "/cases", heading: "Cases" },
  caseReport: { path: "/cases/report", heading: "Case report" },
  home: { path: "/", heading: "Settings" },
  reminders: { path: "/reminders", heading: "Reminders" },
  settings: { path: "/settings", heading: "Settings" },
  newCase: { path: "/cases/new", heading: "Cases" },
  case: { path: `/cases/id/${caseId}`, heading: "Case detail" },
  caseAct: { path: `/cases/id/${caseId}/acts/case.close`, heading: "Case detail" },
  recovery: { path: "/recovery", heading: "Unconfirmed changes" },
  people: { path: "/people", heading: "Accounts and access" },
  peopleHistory: { path: "/people-history", heading: "Access history" },
  disclosureTrail: { path: "/disclosure-trail", heading: "Access and export log" },
  missing: { path: "/nowhere", heading: "Page not found" },
};

const open = (path: string, viewRefusals: ReadonlyArray<ViewRefusal> = []) => {
  vi.stubGlobal("fetch", vi.fn());
  mockEndpoint("context").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: {
      representation: "HUMAN",
      outcome: {
        kind: "SUCCEEDED",
        document: {
          ...activeRequester,
          subject: { ...activeRequester.subject, viewRefusals },
          actions: [],
          links: requesterLinks(["OPERATIONS"]),
        },
      },
    },
  });
  navigate(path, true);
  render(<Dashboard />);
};

it.each(Object.entries(screens))("heads the screen %s with its own name", async (name, shown) => {
  const { pathname, search } = new URL(shown.path, location.origin);
  expect(parseRoute({ pathname, search }).screen).toBe(name);
  open(shown.path);
  await waitFor(() => {
    expect(screen.getByRole("heading", { level: 1, name: shown.heading })).toBeVisible();
  });
  expect(globalThis.fetch).not.toHaveBeenCalled();
});

it.each([
  ["cases", "case.list"],
  ["caseReport", "case.summary"],
  ["reminders", "reminder.list"],
  ["case", "case.get"],
  ["people", "people.list"],
  ["peopleHistory", "people.history"],
  ["disclosureTrail", "disclosure.trail"],
] as const)("says on the screen %s why Core refuses %s", async (name, endpoint) => {
  open(screens[name].path, [
    viewRefusal("work.views", "OWNER"),
    viewRefusal(endpoint, "CASE_READER"),
  ]);
  expect(await screen.findByRole("alert")).toHaveTextContent(
    "You need one of these roles: Case reader. Ask an owner for access.",
  );
});

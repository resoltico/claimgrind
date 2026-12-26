import type { HumanDocument } from "@contracts/client";
import { act } from "@testing-library/react";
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
import { render, screen, waitFor } from "../support/presentation-test-support";
import { timelineDocument } from "../support/timeline-document.fixtures";
import { requestAddress } from "../support/transport-response.fixtures";
import { workViewsDocument } from "../support/view-counts.fixtures";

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
const fact = "Granted case fact";
const requester: HumanDocument = {
  ...activeRequester,
  links: requesterLinks(["CASES"], []),
  basis: { kind: "SNAPSHOT", observation: workBasis },
};
const grantedCase = caseDocumentInput(
  { history: "FULL" },
  {
    regions: [
      ...caseIdentityScreen.regions,
      {
        role: "WORK",
        content: {
          kind: "ENTRIES",
          entries: [
            {
              key: "work",
              labelId: "label.details",
              prominence: "PRIMARY",
              value: { kind: "TEXT", value: fact },
            },
          ],
        },
      },
    ],
  },
);
let timelineGranted: boolean;
let requests: string[];
const count = (endpoint: string) => requests.filter((request) => request === endpoint).length;

beforeEach(() => {
  timelineGranted = false;
  requests = [];
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>((address) => {
      const endpoint = requestAddress(address).replace("/api/", "");
      requests.push(endpoint);
      if (requests.length > 500) {
        // Endless rounds must fail the counts below, not exhaust the memory.
        return Promise.withResolvers<Response>().promise;
      }
      const documents: Record<string, HumanDocument> = {
        context: requester,
        "work.views": workViewsDocument(),
        "case.get": grantedCase,
        "case.timeline": timelineDocument(),
      };
      const document = documents[endpoint];
      if (document === undefined) {
        throw new Error(`The page asked for ${endpoint}, which this test does not answer.`);
      }
      const outcome =
        endpoint === "case.timeline" && !timelineGranted
          ? refused
          : { kind: "SUCCEEDED", document };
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
const settle = (milliseconds: number) =>
  act(
    () =>
      new Promise((resolve) => {
        setTimeout(resolve, milliseconds);
      }),
  );

it("asks once more after a refused read, then only at the ordinary refresh, for one minute", async () => {
  const clock = leaseClock();
  navigate(casePath(caseSubject.caseId), true);
  render(<Dashboard />);
  await screen.findByText(fact);
  await settle(500);
  expect(count("case.timeline")).toBeLessThanOrEqual(2);
  expect(count("case.get")).toBeLessThanOrEqual(2);
  expect(screen.getByText(fact)).toBeVisible();

  let hidden = 0;
  for (let second = 0; second < 60; second += 2) {
    clock.pass(2_000);
    await settle(60);
    hidden += screen.queryByText(fact) === null ? 1 : 0;
  }
  expect(hidden).toBe(0);
  // Five refreshes fit into a minute at one every twelve seconds.
  expect(count("case.timeline")).toBeLessThanOrEqual(2 + 5);
  expect(count("case.get")).toBeLessThanOrEqual(2 + 5);
  expect(count("case.get")).toBeGreaterThanOrEqual(4);
}, 20_000);

it("asks again at once when a view that was shown is refused", async () => {
  const clock = leaseClock();
  timelineGranted = true;
  navigate(casePath(caseSubject.caseId), true);
  render(<Dashboard />);
  await screen.findByText(fact);
  await settle(300);
  const before = count("case.get");
  timelineGranted = false;
  clock.pass(12_500);
  await settle(1_300);
  // The refresh itself, and the extra round after the refusal.
  expect(count("case.get")).toBe(before + 2);
  await waitFor(() => {
    expect(screen.getByText(fact)).toBeVisible();
  });
});

import type { HumanDocument, HumanRejection_CONFLICT } from "@contracts/client";
import { act, within } from "@testing-library/react";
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
import { humanReviewEnvelope } from "../support/human-review-response.fixtures";
import { workBasis } from "../support/inputs";
import { leaseClock } from "../support/lease-clock";
import { onPage } from "../support/page-content";
import { render, screen, waitFor } from "../support/presentation-test-support";
import {
  queryReviewConfirm,
  reviewConfirm,
  waitForReviewConfirm,
} from "../support/review-controls";
import { caseReference } from "../support/service-foundation.fixtures";
import { timelineDocument } from "../support/timeline-document.fixtures";
import {
  endpointResponse,
  operationRequest,
  requestAddress,
} from "../support/transport-response.fixtures";
import { workViewsDocument } from "../support/view-counts.fixtures";

const reviewFact = "PRIVATE-REVIEW-NAME";
const { caseId } = caseSubject;
const target = { kind: "ID", caseId } as const;
const basis = { kind: "SNAPSHOT", observation: workBasis } as const;
const succeeded = (document: HumanDocument) => ({ kind: "SUCCEEDED", document });
/** The case at a revision, with the number that the latest change left in it. */
const caseAt = (revision: number, policyNumber: string) =>
  caseDocumentInput(
    {
      subject: { ...caseSubject, revision },
      history: "FULL",
      actions: [
        operationAffordance(
          "case.amendRegistration",
          { kind: "CASE", target, expectedRevision: revision },
          { "field:policyNumber": policyNumber },
          ["field:policyNumber"],
        ),
        operationAffordance("case.erase", {
          kind: "CASE",
          target,
          expectedRevision: revision,
          erasureReviewToken: "synthetic-review",
        }),
      ],
    },
    { regions: caseIdentityScreen.regions },
  );
const changes = (value: string, nextCursor: string | null): HumanDocument => ({
  screen: {
    regions: [
      {
        role: "FACTS",
        content: {
          kind: "ENTRIES",
          entries: [
            {
              key: "change",
              labelId: "label.changes",
              prominence: "PRIMARY",
              value: { kind: "TEXT", value },
            },
          ],
        },
      },
    ],
  },
  subject: { kind: "LIST" },
  actions: [],
  links: [
    {
      rel: "OPEN_CASE",
      labelId: "field.caseReference.label",
      link: { endpoint: "case.get", input: { target } },
    },
  ],
  history: null,
  nextCursor,
  basis,
  disclosure: "FULL",
});
const conflict = (): { kind: "REJECTED"; rejection: HumanRejection_CONFLICT } => ({
  kind: "REJECTED",
  rejection: {
    kind: "CONFLICT",
    advice: {
      message: { messageId: "diagnostic.REVISION_CONFLICT", arguments: [] },
      action: "REVIEW_LATEST",
    },
    actualRevision: 2,
    document: changes("First changes", "second"),
  },
});

let reviewedName: string;
let answers: Record<string, () => unknown>;
let fetch: ReturnType<typeof vi.fn<typeof globalThis.fetch>>;
const calls = (endpoint: string) =>
  fetch.mock.calls.filter(([address]) => requestAddress(address) === `/api/${endpoint}`);
const lastBody = (endpoint: string) => calls(endpoint).at(-1)![1]!.body;
const review = () =>
  humanReviewEnvelope(
    operationRequest(lastBody("operation.preview")),
    { target, confirmation: { kind: "CASE_REFERENCE", reference: caseReference } },
    // Each answer is from a later moment, as the server's are.
    { ...workBasis, observedAt: new Date(Date.now()).toISOString().replace("Z", "000Z") },
    { regions: [] },
    {
      changes: [
        {
          key: "responsibleActor",
          labelId: "field.responsibleActor.label",
          before: { kind: "TEXT", value: reviewedName },
          after: { kind: "TEXT", value: "" },
        },
      ],
    },
  ).outcome;
const reply = (endpoint: string, outcome: unknown) =>
  endpointResponse(endpoint, { representation: "HUMAN", outcome });
const unavailable = () => {
  throw new TypeError("Synthetic network failure");
};

vi.setConfig({ testTimeout: 60_000 });
beforeEach(() => {
  reviewedName = reviewFact;
  answers = {
    context: () =>
      succeeded({
        ...activeRequester,
        links: requesterLinks(["CASES"], []),
        basis,
      }),
    "work.views": () => succeeded(workViewsDocument()),
    "case.get": () => succeeded(caseAt(1, "Original number")),
    "case.timeline": () => succeeded(timelineDocument()),
    "operation.preview": review,
  };
  fetch = vi.fn<typeof globalThis.fetch>(async (address) => {
    const endpoint = requestAddress(address).replace("/api/", "");
    const answer = answers[endpoint];
    if (answer === undefined) {
      throw new Error(`The page asked for ${endpoint}, which this test does not answer.`);
    }
    return reply(endpoint, await answer());
  });
  vi.stubGlobal("fetch", fetch);
});
afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

const settle = () =>
  act(async () => {
    await new Promise((resolve) => {
      setTimeout(resolve, 150);
    });
  });
/** Everything that a screen reader is told without moving to it. */
const announced = () => {
  const said: string[] = [];
  const selector = '[role="status"], [role="alert"], [aria-live]';
  const observer = new MutationObserver((records) => {
    for (const { target: changed } of records) {
      const element = changed instanceof Element ? changed : changed.parentElement;
      const region = element?.closest(selector);
      if (region !== null && region !== undefined) {
        said.push(region.textContent);
      }
    }
  });
  observer.observe(document.body, { subtree: true, childList: true, characterData: true });
  return {
    said,
    stop: () => {
      observer.disconnect();
    },
  };
};
const opening = { timeout: 30_000 };
const askForReview = async () => {
  await userEvent.click(await screen.findByRole("button", { name: "Review changes" }, opening));
};
const confirmationField = () => within(screen.getByRole("dialog")).getByRole("textbox");
/** A review that asks for the case reference, which the person typed. */
const openReview = async () => {
  navigate(`${casePath(caseId)}/acts/case.erase`, true);
  render(<Dashboard />);
  await askForReview();
  await waitForReviewConfirm();
  await userEvent.type(confirmationField(), caseReference);
  expect(reviewConfirm()).toBeEnabled();
};
const openConflict = async () => {
  answers["operation.preview"] = () => {
    answers["case.get"] = () => succeeded(caseAt(2, "Latest number"));
    return conflict();
  };
  navigate(`${casePath(caseId)}/acts/case.amendRegistration`, true);
  render(<Dashboard />);
  const field = await screen.findByDisplayValue("Original number", undefined, opening);
  await userEvent.clear(field);
  await userEvent.type(field, "My number");
  await askForReview();
  await screen.findByRole("button", { name: "Review against latest" });
  expect(onPage()).toContain("First changes");
};
/** One round of the page: everything on screen is asked for again, 12 seconds after it was. */
const round = async (clock: ReturnType<typeof leaseClock>, endpoint: string) => {
  const before = calls(endpoint).length;
  clock.pass(12_200);
  await waitFor(
    () => {
      expect(calls(endpoint)).toHaveLength(before + 1);
    },
    { timeout: 2_500 },
  );
  await settle();
};
const pageEvent = (name: "offline" | "online") => {
  act(() => {
    window.dispatchEvent(new Event(name));
  });
};

it("keeps a review, its typed confirmation and the focus through a minute, without a word", async () => {
  const clock = leaseClock();
  await openReview();
  const field = confirmationField();
  const shown = screen.getByText(reviewFact);
  expect(field).toHaveFocus();
  const first = operationRequest(lastBody("operation.preview"));
  const { said, stop } = announced();
  for (let minute = 0; minute < 5; minute += 1) {
    await round(clock, "operation.preview");
    expect(shown).toBeVisible();
  }
  stop();
  expect(said).toEqual([]);
  expect(field).toBe(confirmationField());
  expect(field).toHaveValue(caseReference);
  expect(field).toHaveFocus();
  expect(reviewConfirm()).toBeEnabled();
  // One review and its five renewals, all for the same operation.
  expect(calls("operation.preview")).toHaveLength(6);
  expect(operationRequest(lastBody("operation.preview"))).toEqual(first);
  expect(calls("operation.execute")).toHaveLength(0);
});

it("masks a review that the server no longer answers after 15 seconds, and not before", async () => {
  const clock = leaseClock();
  await openReview();
  answers["operation.preview"] = unavailable;
  clock.pass(14_000);
  await settle();
  expect(calls("operation.preview").length).toBeGreaterThan(1);
  expect(onPage()).toContain(reviewFact);
  clock.pass(1_000);
  await waitFor(() => {
    expect(onPage()).not.toContain(reviewFact);
  });
  // Only the review left: the page itself was renewed.
  expect(screen.getByRole("dialog")).toBeVisible();
});

it("clears a typed confirmation when the renewed review differs, and submits nothing", async () => {
  const clock = leaseClock();
  await openReview();
  reviewedName = "Another name";
  await round(clock, "operation.preview");
  expect(queryReviewConfirm()).toBeNull();
  expect(onPage()).not.toContain(reviewFact);
  expect(screen.getByRole("alert")).toBeVisible();
  await userEvent.click(screen.getByRole("button", { name: "Review changes" }));
  await waitForReviewConfirm();
  expect(screen.getByText("Another name")).toBeVisible();
  expect(confirmationField()).toHaveValue("");
  expect(reviewConfirm()).toBeDisabled();
  expect(calls("operation.execute")).toHaveLength(0);
});

it("submits the review on screen while another answer about it is on its way", async () => {
  const clock = leaseClock();
  await openReview();
  const { operationId: _, ...confirmed } = operationRequest(lastBody("operation.preview"));
  const late = Promise.withResolvers<unknown>();
  answers["operation.preview"] = () => late.promise;
  const sent = Promise.withResolvers<unknown>();
  answers["operation.execute"] = () => sent.promise;
  await round(clock, "operation.preview");
  await userEvent.click(reviewConfirm());
  await waitFor(() => {
    expect(calls("operation.execute")).toHaveLength(1);
  });
  reviewedName = "Another name";
  await act(async () => {
    late.resolve(review());
    await late.promise;
  });
  await settle();
  // The answer came too late to take anything back, and nothing of it is shown.
  expect(onPage()).not.toContain("Another name");
  expect(screen.queryByRole("button", { name: "Review changes" })).toBeNull();
  expect(calls("operation.execute")).toHaveLength(1);
  expect(operationRequest(lastBody("operation.execute"))).toMatchObject(confirmed);
});

it("keeps a comparison and the focus through a minute, and shows a further change in it", async () => {
  const clock = leaseClock();
  await openConflict();
  const button = screen.getByRole("button", { name: "Review against latest" });
  button.focus();
  const { said, stop } = announced();
  const reads = calls("case.get").length;
  for (let count = 0; count < 4; count += 1) {
    await round(clock, "context");
  }
  answers["case.get"] = () => succeeded(caseAt(3, "Newest number"));
  await round(clock, "context");
  stop();
  expect(said).toEqual([]);
  expect(button).toHaveFocus();
  expect(onPage()).toContain("First changes");
  expect(
    within(screen.getByRole("row", { name: /^Policy number /u }))
      .getAllByRole("cell")
      .map((cell) => cell.textContent),
  ).toEqual(["Newest number", "Original number", "My number"]);
  // The page's own case and the comparison's case, once in each round. The newer case starts one more.
  expect(calls("case.get")).toHaveLength(reads + 12);
});

it("masks a comparison that the server no longer answers after 15 seconds, and not before", async () => {
  const clock = leaseClock();
  await openConflict();
  answers["case.get"] = unavailable;
  clock.pass(14_000);
  await settle();
  expect(onPage()).toContain("Latest number");
  clock.pass(1_000);
  await waitFor(() => {
    expect(onPage()).not.toContain("Latest number");
    expect(onPage()).not.toContain("First changes");
  });
});

it("goes on with the comparison and its place after a mask", async () => {
  await openConflict();
  const held = Promise.withResolvers<undefined>();
  answers["case.timeline"] = () => held.promise.then(() => succeeded(changes("Further", "third")));
  await userEvent.click(screen.getByRole("button", { name: "Next page" }));
  // The page is masked between the click and the reply.
  pageEvent("offline");
  expect(onPage()).not.toContain("Latest number");
  held.resolve(undefined);
  await settle();
  expect(onPage()).not.toContain("Further");
  pageEvent("online");
  expect(await screen.findByText("Further")).toBeVisible();
  expect(screen.getByText("Page 2")).toBeVisible();
  expect(screen.getByRole("button", { name: "Review against latest" })).toBeEnabled();
  expect(onPage()).toContain("Latest number");
  answers["case.timeline"] = () => succeeded(changes("Last", null));
  await userEvent.click(screen.getByRole("button", { name: "Next page" }));
  expect(await screen.findByText("Last")).toBeVisible();
  expect(screen.getByText("Page 3")).toBeVisible();
  for (const text of ["Further", "First changes"]) {
    answers["case.timeline"] = () => succeeded(changes("Further", "third"));
    await userEvent.click(screen.getByRole("button", { name: "Previous page" }));
    expect(await screen.findByText(text)).toBeVisible();
  }
});

const operationIdOf = (endpoint: string) => {
  const body = lastBody(endpoint);
  if (typeof body !== "string") {
    throw new TypeError("Expected a JSON request.");
  }
  const { operationId } = JSON.parse(body) as { operationId: string };
  return operationId;
};
const receiptOf = (operationId: string, value: string): HumanDocument => ({
  ...changes(value, null),
  subject: { kind: "RECEIPT", operationId },
  links: [],
  disclosure: "CURRENT",
});
const accepted = (operationId: string, value: string) => ({
  kind: "ACCEPTED",
  byRequester: true,
  document: receiptOf(operationId, value),
});
/** The receipt of a change that the person just made, in its dialog. */
const openReceipt = async () => {
  answers["operation.get"] = () => accepted(operationIdOf("operation.get"), "PRIVATE-RECEIPT");
  answers["operation.execute"] = () => ({
    kind: "ACCEPTED",
    document: {
      ...receiptOf(operationIdOf("operation.execute"), "PRIVATE-RECEIPT"),
      links: [
        ...changes("", null).links,
        {
          rel: "FOLLOW_UP",
          labelId: "field.caseReference.label",
          link: { endpoint: "case.get", input: { target } },
        },
      ],
    },
  });
  answers["operation.preview"] = () =>
    humanReviewEnvelope(
      operationRequest(lastBody("operation.preview")),
      { target, confirmation: { kind: "ACKNOWLEDGEMENT" } },
      workBasis,
      { regions: [] },
      { changes: [] },
    ).outcome;
  navigate(`${casePath(caseId)}/acts/case.amendRegistration`, true);
  render(<Dashboard />);
  const field = await screen.findByDisplayValue("Original number", undefined, opening);
  await userEvent.clear(field);
  await userEvent.type(field, "My number");
  await askForReview();
  await userEvent.click(await waitForReviewConfirm());
  await userEvent.click(await screen.findByRole("button", { name: "View receipt" }));
  expect(await screen.findByText("PRIVATE-RECEIPT")).toBeVisible();
};

it("keeps a receipt through a minute, without a word", async () => {
  const clock = leaseClock();
  await openReceipt();
  const shown = screen.getByText("PRIVATE-RECEIPT");
  const reads = calls("operation.get").length;
  const { said, stop } = announced();
  for (let count = 0; count < 5; count += 1) {
    await round(clock, "operation.get");
    expect(shown).toBeVisible();
  }
  stop();
  expect(said).toEqual([]);
  expect(calls("operation.get")).toHaveLength(reads + 5);
});

it("masks a receipt after 15 seconds without an answer, but not that the change was recorded", async () => {
  const clock = leaseClock();
  await openReceipt();
  const operationId = operationIdOf("operation.get");
  answers["operation.get"] = unavailable;
  clock.pass(14_000);
  await settle();
  expect(onPage()).toContain("PRIVATE-RECEIPT");
  clock.pass(1_000);
  await waitFor(() => {
    expect(onPage()).not.toContain("PRIVATE-RECEIPT");
  });
  await settle();
  const dialog = screen.getByRole("dialog");
  expect(within(dialog).getByText("Recorded change")).toBeVisible();
  expect(dialog).toHaveTextContent(operationId);
});

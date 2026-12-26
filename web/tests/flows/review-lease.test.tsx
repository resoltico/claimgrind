import { act, fireEvent } from "@testing-library/react";
import { onPage } from "../support/page-content";
import userEvent from "@testing-library/user-event";
import { beforeEach, afterEach, expect, it, vi } from "vitest";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { draftAt, editor as anyEditor } from "../support/presentation-state.fixtures";
import { operationAffordance } from "../support/affordances.fixtures";
import { caseDocumentInput, caseSubject } from "../support/case-document.fixtures";
import { workBasis } from "../support/inputs";
import { withReviewContext } from "../support/review-context.fixtures";
import { caseReference } from "../support/service-foundation.fixtures";
import { queryReviewConfirm, reviewConfirm } from "../support/review-controls";
import { endpointResponse } from "../support/transport-response.fixtures";

const fact = "PRIVATE-REVIEW-NAME";
const later = "2030-01-01T00:00:00.000000Z";
const erasable = caseDocumentInput({
  subject: { ...caseSubject, caseId: "20000000-0000-4000-8000-000000000001", revision: 1 },
  actions: [
    operationAffordance("case.erase", {
      kind: "CASE",
      target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
      expectedRevision: 1,
      erasureReviewToken: "synthetic-review-1",
    }),
  ],
});
/** The review of request `index`, which names a person and asks for the case reference. */
const reviewNaming = (name: string, index: number, observedAt: string = workBasis.observedAt) =>
  Promise.resolve(
    endpointResponse("operation.preview", {
      representation: "HUMAN",
      outcome: {
        kind: "REVIEWED",
        review: withReviewContext({
          document: {
            screen: { regions: [] },
            subject: {
              kind: "REVIEW",
              confirmation: { kind: "CASE_REFERENCE", reference: caseReference },
              consequence: "IRREVERSIBLE",
            },
            actions: [operationAffordance("case.erase", draftAt(index).binding, {}, [])],
            links: [],
            history: null,
            nextCursor: null,
            basis: { kind: "SNAPSHOT", observation: { ...workBasis, observedAt } },
            disclosure: "CURRENT",
          },
          presentation: {
            changes: [
              {
                key: "responsibleActor",
                labelId: "field.responsibleActor.label",
                before: { kind: "TEXT", value: name },
                after: { kind: "TEXT", value: "" },
              },
            ],
          },
        }),
      },
    }),
  );
const pageEvent = (name: "offline" | "online") => {
  act(() => {
    window.dispatchEvent(new Event(name));
  });
};
const requests = () => vi.mocked(globalThis.fetch).mock.calls.length;

beforeEach(() => vi.stubGlobal("fetch", vi.fn()));
afterEach(() => vi.unstubAllGlobals());

const editor = (observedCase = erasable) =>
  anyEditor({ initialAct: "case.erase", current: erasable, observedCase });

/** A review on screen with its confirmation typed, then masked. */
const maskedReview = async () => {
  vi.mocked(fetch).mockImplementationOnce(() => reviewNaming(fact, 0));
  const view = render(editor());
  await userEvent.click(screen.getByRole("button", { name: "Review changes" }));
  await screen.findByText(fact);
  const field = screen.getByRole("textbox");
  await userEvent.type(field, caseReference);
  expect(reviewConfirm()).toBeEnabled();
  field.focus();
  pageEvent("offline");
  expect(onPage()).not.toContain(fact);
  expect(field.isConnected).toBe(true);
  expect(field).toHaveFocus();
  // Nothing starts while the facts of the review are hidden.
  const before = requests();
  fireEvent.click(reviewConfirm());
  expect(requests()).toBe(before);
  return { view, field };
};
const grantAgain = (view: Awaited<ReturnType<typeof maskedReview>>["view"]) => {
  view.rerender(editor({ ...erasable }));
  pageEvent("online");
};

it("brings an unchanged review back with its typed confirmation, under the same operation ID", async () => {
  const { view, field } = await maskedReview();
  vi.mocked(fetch).mockImplementationOnce(() => reviewNaming(fact, 1, later));
  grantAgain(view);
  expect(await screen.findByText(fact)).toBeVisible();
  expect(draftAt(1)).toEqual(draftAt(0));
  expect(field.isConnected).toBe(true);
  expect(field).toHaveValue(caseReference);
  expect(field).toHaveFocus();
  expect(reviewConfirm()).toBeEnabled();
  expect(requests()).toBe(2);
});

it("does not bring back a review in which a name changed", async () => {
  const { view } = await maskedReview();
  vi.mocked(fetch).mockImplementationOnce(() => reviewNaming("Another name", 1, later));
  grantAgain(view);
  await waitFor(() => {
    expect(screen.getByRole("button", { name: "Review changes" })).toBeEnabled();
  });
  expect(queryReviewConfirm()).toBeNull();
  expect(screen.queryByText(fact)).toBeNull();
  expect(screen.queryByText("Another name")).toBeNull();
  expect(screen.getByRole("alert")).toBeVisible();
});

it("keeps a review hidden after a failed renewal and tries again with the next answer", async () => {
  const { view, field } = await maskedReview();
  vi.mocked(fetch).mockRejectedValueOnce(new Error("Synthetic loss"));
  grantAgain(view);
  await waitFor(() => {
    expect(requests()).toBe(2);
  });
  await act(async () => {
    await new Promise((resolve) => {
      setTimeout(resolve, 100);
    });
  });
  expect(screen.queryByText(fact)).toBeNull();
  // A failing server is not asked again before the case was answered once more.
  expect(requests()).toBe(2);
  vi.mocked(fetch).mockImplementationOnce(() => reviewNaming(fact, 2, later));
  view.rerender(editor({ ...erasable }));
  expect(await screen.findByText(fact)).toBeVisible();
  expect(field).toHaveValue(caseReference);
});

it("never brings back a review whose renewal is refused", async () => {
  const { view } = await maskedReview();
  vi.mocked(fetch).mockImplementationOnce(() =>
    Promise.resolve(
      endpointResponse("operation.preview", {
        representation: "HUMAN",
        outcome: {
          kind: "REJECTED",
          rejection: {
            kind: "REFUSED",
            advice: {
              message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
              action: "ASK_FOR_ACCESS",
            },
          },
        },
      }),
    ),
  );
  grantAgain(view);
  await waitFor(() => {
    expect(requests()).toBe(2);
  });
  await waitFor(() => {
    expect(queryReviewConfirm()).toBeNull();
  });
  view.rerender(editor({ ...erasable }));
  await act(async () => {
    await new Promise((resolve) => {
      setTimeout(resolve, 100);
    });
  });
  expect(screen.queryByText(fact)).toBeNull();
  expect(requests()).toBe(2);
});

import { expect, it } from "vitest";
import type { HumanReview, ReviewPresentation } from "@contracts/client";
import { preparedFor } from "../../support/operation-form.fixtures";
import { closeReview } from "../../support/operation-documents.fixtures";
import { withReviewContext } from "../../support/review-context.fixtures";
import {
  isHumanReviewComplete,
  isReviewPresentationComplete,
} from "../../../src/presentation/review";

const known: ReviewPresentation = {
  changes: [
    {
      key: "money",
      labelId: "field.payableAmount.label",
      before: { kind: "ABSENT", reasonId: "label.notRecorded" },
      after: { kind: "MESSAGE", messageId: "lifecycle.ERASED.meaning" },
    },
  ],
};
it("admits registered argument-free labels and explicit value messages without comparing values", () => {
  expect(isReviewPresentationComplete(known)).toBe(true);
  expect(isReviewPresentationComplete({ changes: [] })).toBe(true);
});
it.each(["field.missing.label", "diagnostic.TOO_LONG", "ui.signOut"])(
  "rejects unrenderable label or value message %s",
  (key) => {
    const change = known.changes[0]!;
    expect(isReviewPresentationComplete({ ...known, changes: [{ ...change, labelId: key }] })).toBe(
      false,
    );
    expect(isReviewPresentationComplete({ ...known, notEntered: [key] })).toBe(false);
    expect(
      isReviewPresentationComplete({
        ...known,
        changes: [{ ...change, before: { kind: "ABSENT", reasonId: key } }],
      }),
    ).toBe(false);
    expect(
      isReviewPresentationComplete({
        ...known,
        changes: [{ ...change, after: { kind: "MESSAGE", messageId: key } }],
      }),
    ).toBe(false);
  },
);

it("refuses missing or unrenderable decision context before offering consent", () => {
  const closed = preparedFor("case.close").input;
  const request = { ...closed, binding: closeReview.document.actions[0]!.binding } as typeof closed;
  const review = withReviewContext(closeReview, request);
  expect(isHumanReviewComplete(review, request)).toBe(true);
  for (const role of ["IDENTITY", "NOTICE"]) {
    const regions = review.document.screen.regions.filter((region) => region.role !== role);
    expect(
      isHumanReviewComplete(
        { ...review, document: { ...review.document, screen: { regions } } },
        request,
      ),
    ).toBe(false);
  }
  const regions = review.document.screen.regions.map((region) =>
    region.role === "NOTICE"
      ? {
          ...region,
          content: {
            kind: "NOTICE" as const,
            notices: [{ messageId: "label.review.exactInstruction", tone: "INFO" as const }],
          },
        }
      : region,
  );
  expect(
    isHumanReviewComplete(
      { ...review, document: { ...review.document, screen: { regions } } },
      request,
    ),
  ).toBe(false);
});

it("binds the typed case pair to the frozen ID or reference before accepting consent", () => {
  const request = preparedFor("case.close").input;
  const action = closeReview.document.actions[0]!;
  if (!("binding" in action) || !("target" in action.binding)) {
    throw new Error("A case review fixture is required.");
  }
  const idRequest = { ...request, binding: action.binding } as typeof request;
  const review = withReviewContext(closeReview, idRequest);
  const { subject } = review.document;
  if (subject.kind !== "REVIEW" || subject.case === undefined) {
    throw new Error("A typed case pair is required.");
  }
  const pair = subject.case;
  const aliasRequest = {
    ...idRequest,
    binding: {
      ...idRequest.binding,
      target: { kind: "REFERENCE", caseReference: pair.caseReference.toLowerCase() },
    },
  } as typeof idRequest;
  expect(isHumanReviewComplete(review, idRequest)).toBe(true);
  expect(isHumanReviewComplete(review, aliasRequest)).toBe(true);

  const wrongReference = "CC-AH6X-V2NW-BDWH-6WZM-30";
  expect(pair.caseReference).not.toBe(wrongReference);
  const regions = review.document.screen.regions.map((region) =>
    region.role !== "IDENTITY" || region.content.kind !== "ENTRIES"
      ? region
      : {
          ...region,
          content: {
            kind: "ENTRIES" as const,
            entries: region.content.entries.map((entry) =>
              entry.key === "reference"
                ? { ...entry, value: { kind: "REFERENCE" as const, value: wrongReference } }
                : entry,
            ),
          },
        },
  );
  const displaced: HumanReview = {
    ...review,
    document: {
      ...review.document,
      screen: { regions },
      links: [
        {
          rel: "OPEN_CASE" as const,
          labelId: "field.caseReference.label",
          link: {
            endpoint: "case.get",
            input: { target: { kind: "REFERENCE", caseReference: wrongReference } },
          },
        },
      ],
    },
  };
  expect(isHumanReviewComplete(displaced, idRequest)).toBe(false);
  const wrongPair = {
    ...displaced,
    document: {
      ...displaced.document,
      subject: {
        ...subject,
        case: { caseId: "90000000-0000-4000-8000-000000000001", caseReference: wrongReference },
      },
    },
  };
  expect(isHumanReviewComplete(wrongPair, idRequest)).toBe(false);
  expect(isHumanReviewComplete(wrongPair, aliasRequest)).toBe(false);
});

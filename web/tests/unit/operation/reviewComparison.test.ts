import type { HumanReview } from "@contracts/client";
import { expect, it } from "vitest";
import { reviewUnderId, sameReview } from "../../../src/operation/reviewComparison";
import { closeReview } from "../../support/operation-documents.fixtures";
import { workBasis } from "../../support/inputs";

const review = (observation: Partial<typeof workBasis> = {}): HumanReview => ({
  ...closeReview,
  document: {
    ...closeReview.document,
    basis: { kind: "SNAPSHOT", observation: { ...workBasis, ...observation } },
  },
});

it("ignores only when the server looked", () => {
  expect(sameReview(review(), review({ observedAt: "2030-01-01T00:00:00.000000Z" }))).toBe(true);
  expect(sameReview(review(), review({ businessDate: "2030-01-01" }))).toBe(false);
  expect(sameReview(review(), review({ timeZone: "Europe/Riga" }))).toBe(false);
});

it.each([
  { field: "at the top", changed: { ...review(), added: null } },
  {
    field: "inside the document",
    changed: { ...review(), document: { ...review().document, added: "x" } },
  },
])("counts a field it does not know $field as a change", ({ changed }) => {
  expect(sameReview(review(), changed)).toBe(false);
  expect(sameReview(changed, review())).toBe(false);
});

it("takes a new operation ID wherever a review names the old one, and nowhere else", () => {
  const [before, after] = [
    "10000000-0000-7000-8000-000000000001",
    "10000000-0000-7000-8000-000000000002",
  ] as const;
  const under = (operationId: string): HumanReview => ({
    presentation: { changes: [] },
    document: {
      ...closeReview.document,
      subject: {
        kind: "REVIEW",
        confirmation: { kind: "OPERATION", operationId },
        consequence: "IRREVERSIBLE",
      },
      screen: {
        regions: [
          {
            role: "DETAILS",
            content: {
              kind: "ENTRIES",
              entries: [operationId, "10000000-0000-7000-8000-000000000003"].map(
                (value, index) => ({
                  key: `entry${index}`,
                  labelId: "field.operationId.label",
                  prominence: "DETAIL",
                  value: { kind: "IDENTIFIER", value },
                }),
              ),
            },
          },
        ],
      },
    },
  });
  expect(reviewUnderId(under(before), before, after)).toEqual(under(after));
});

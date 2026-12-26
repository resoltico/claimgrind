import type { HumanReview } from "@contracts/client";

/** How a review is confirmed. It says nothing about the case, so it stays while the review waits. */
export const reviewStep = (review: HumanReview | null) =>
  review?.document.subject.kind === "REVIEW" && review.document.basis.kind === "SNAPSHOT"
    ? {
        confirmation: review.document.subject.confirmation.kind,
        irreversible: review.document.subject.consequence === "IRREVERSIBLE",
      }
    : null;
export type ReviewStep = NonNullable<ReturnType<typeof reviewStep>>;

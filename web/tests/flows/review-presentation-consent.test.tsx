import { reviewStep } from "../../src/operation/reviewStep";
import { prepareRequest } from "../../src/protocol/preparedRequest";
import { expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import type { HumanReview as Review } from "@contracts/client";
import { render, screen } from "../support/presentation-test-support";
import { reviewConfirm } from "../support/review-controls";
import { preparedFor } from "../support/operation-form.fixtures";
import { closeReview } from "../support/operation-documents.fixtures";
import { ReviewDialog } from "../support/operation-review.fixtures";
const reviewed = (labelId: string): Review => ({
  ...closeReview,
  presentation: {
    changes: [
      {
        key: "status",
        labelId,
        before: {
          kind: "CODE",
          vocabulary: "status",
          token: "OPENED",
        },
        after: {
          kind: "CODE",
          vocabulary: "status",
          token: "CLOSED",
        },
      },
    ],
  },
});
it.each([
  ["field.status.label", true],
  ["field.missing.label", false],
  ["diagnostic.TOO_LONG", false],
] as const)(
  "requires complete registered presentation before confirming %s",
  async (labelId, complete) => {
    const { input } = preparedFor("case.close");
    const [action] = closeReview.document.actions;
    if (action === undefined || !("binding" in action)) {
      throw new Error("A reviewed operation is required.");
    }
    const prepared = prepareRequest("operation.execute", {
      ...input,
      binding: action.binding,
    } as typeof input);
    const original = prepared.bytes;
    const review = reviewed(labelId);
    const execute = vi.fn().mockResolvedValue(undefined);
    const confirm = vi.fn();
    const returnToEdit = vi.fn();
    render(
      <ReviewDialog
        model={{
          prepared,
          review,
          reviewStep: reviewStep(review),
          phase: "REVIEWING",
          busy: false,
          confirmed: false,
          confirm,
          execute,
          returnToEdit,
        }}
      />,
    );
    const user = userEvent.setup();
    if (complete) {
      expect(reviewConfirm()).not.toBeDisabled();
      await user.click(reviewConfirm());
      expect(execute).toHaveBeenCalledOnce();
      expect(confirm).toHaveBeenCalledWith(true);
    } else {
      expect(screen.getByRole("alert")).toBeVisible();
      expect(reviewConfirm()).toBeDisabled();
      await user.click(reviewConfirm());
      expect(execute).not.toHaveBeenCalled();
      expect(confirm).not.toHaveBeenCalled();
      await user.click(
        screen.getByRole("button", {
          name: "Return to editing",
        }),
      );
      expect(returnToEdit).toHaveBeenCalledOnce();
    }
    expect(prepared.bytes).toBe(original);
  },
);

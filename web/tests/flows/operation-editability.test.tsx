import {
  caseSubject,
  caseDocumentInput,
  registrationInputs,
  decisionInputs,
  correctionChoices,
} from "../support/case-document.fixtures";
import { prefixedInputs } from "../support/submission-inputs";
import { operationAffordance } from "../support/affordances.fixtures";

import { reviewConfirm, waitForReviewConfirm } from "../support/review-controls";

import userEvent from "@testing-library/user-event";
import { beforeEach, expect, it, vi } from "vitest";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { deferredResponse, editor, previewReply } from "../support/presentation-state.fixtures";
import { fields } from "../support/service-ui.fixtures";
import type { CurrentCase } from "../../src/api/service";
import { wireResponse } from "../support/reply.fixtures";
const current: CurrentCase = caseDocumentInput({
  subject: { ...caseSubject, caseId: "20000000-0000-4000-8000-000000000001", revision: 1 },
  actions: [
    operationAffordance(
      "case.amendRegistration",
      {
        kind: "CASE",
        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
        expectedRevision: 1,
      },
      {
        ...prefixedInputs("field:", fields.registration ?? {}),
        ...prefixedInputs("field:", fields.finance.decision ?? {}),
      },
      registrationInputs,
      {
        "group:decision": correctionChoices.decision,
      },
    ),
    operationAffordance(
      "case.correct",
      {
        kind: "CASE",
        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
        expectedRevision: 1,
      },
      {
        ...prefixedInputs("field:", fields.registration ?? {}),
        ...prefixedInputs("field:", fields.finance.decision ?? {}),
      },
      [...registrationInputs, ...decisionInputs, "group:decision"],
      {
        "group:decision": correctionChoices.decision,
      },
    ),
    operationAffordance(
      "case.close",
      {
        kind: "CASE",
        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
        expectedRevision: 1,
      },
      {
        ...prefixedInputs("field:", fields.registration ?? {}),
        ...prefixedInputs("field:", fields.finance.decision ?? {}),
      },
      ["field:outcome", "field:closingNote"],
      {
        "group:decision": correctionChoices.decision,
      },
    ),
  ],
  history: "FULL",
});
const expectAuthoringDisabled = () => {
  const controls = document.querySelectorAll<HTMLInputElement | HTMLButtonElement>(
    ".operation-form input, .operation-form button[role=combobox]",
  );
  expect(controls.length).toBeGreaterThan(1);
  for (const control of controls) {
    expect(control).toBeDisabled();
  }
};
beforeEach(() => vi.stubGlobal("fetch", vi.fn()));
it("shows only an accepted receipt, focuses it and keeps Return usable", async () => {
  const user = userEvent.setup();
  const committed = vi.fn();
  vi.mocked(globalThis.fetch)
    .mockImplementationOnce(() => Promise.resolve(previewReply()))
    .mockResolvedValueOnce(wireResponse("operation.execute"));
  render(
    editor({
      current,
      initialAct: "case.close",
      onCommitted: committed,
    }),
  );
  await user.click(
    screen.getByRole("button", {
      name: "Review changes",
    }),
  );
  await waitForReviewConfirm();
  await user.click(reviewConfirm());
  const heading = await screen.findByRole("heading", {
    name: "Recorded change",
  });
  await waitFor(() => {
    expect(document.activeElement).toBe(heading);
  });
  expect(screen.queryByLabelText("Case action")).toBeNull();
  expect(
    screen.queryByRole("button", {
      name: "Back to case",
    }),
  ).toBeNull();
  await user.click(
    screen.getByRole("button", {
      name: "Return to case",
    }),
  );
  expect(committed).toHaveBeenCalledOnce();
});
it.each(["case.amendRegistration", "case.correct"] as const)(
  "reflects reducer editability during preparation, review, submission and uncertainty for %s",
  async (act) => {
    const user = userEvent.setup();
    const preparing = deferredResponse();
    const submitting = deferredResponse();
    vi.mocked(globalThis.fetch)
      .mockReturnValueOnce(preparing.promise)
      .mockReturnValueOnce(submitting.promise);
    render(
      editor({
        current,
        initialAct: act,
      }),
    );

    const claimant = screen.getByRole("textbox", { name: "Policy number" });
    await user.clear(claimant);
    await user.type(claimant, "Edited claimant");
    await user.click(
      screen.getByRole("button", {
        name: "Review changes",
      }),
    );
    expectAuthoringDisabled();
    preparing.resolve(previewReply());
    await screen.findByRole("dialog");
    expect(screen.queryByRole("textbox")).toBeNull();
    await waitForReviewConfirm();
    await user.click(reviewConfirm());
    expect(screen.queryByRole("textbox")).toBeNull();
    expect(
      screen.getByRole("button", {
        name: "Recording…",
      }),
    ).toBeDisabled();
    submitting.reject(new Error("Synthetic delivery loss"));
    expect(await screen.findByRole("alert")).toHaveTextContent("could not confirm");
    expect(screen.queryByRole("textbox")).toBeNull();
  },
);

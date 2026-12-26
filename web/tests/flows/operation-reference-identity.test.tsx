import { caseReference as fixtureReference } from "../support/service-foundation.fixtures";
import { caseSubject, caseDocumentInput } from "../support/case-document.fixtures";
import { operationAffordance } from "../support/affordances.fixtures";

import { previewReply } from "../support/presentation-state.fixtures";
import { reviewConfirm, waitForReviewConfirm } from "../support/review-controls";

import { findButton, getButton, render, screen } from "../support/presentation-test-support";
import userEvent from "@testing-library/user-event";
import { beforeEach, expect, it, vi } from "vitest";
import type { CurrentCase } from "../../src/api/service";
import { OperationEditor } from "../../src/features/operation/OperationEditor";
import { wireResponse } from "../support/reply.fixtures";
import { definition } from "../support/service-ui.fixtures";
const current: CurrentCase = caseDocumentInput({
  subject: { ...caseSubject, caseId: "20000000-0000-4000-8000-000000000001", revision: 1 },
  actions: [
    operationAffordance(
      "case.close",
      {
        kind: "CASE",
        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
        expectedRevision: 1,
      },
      {},
      undefined,
      {},
    ),
  ],
  history: "FULL",
});
const prepared = () => previewReply();
type SentDraft = {
  operationId: string;
  task: string;
  binding: {
    kind: "CASE";
    target: { kind: "REFERENCE"; caseReference: string };
    expectedRevision: number;
  };
  inputs: Record<string, unknown>;
};
const sentDraft = (body: unknown): SentDraft => {
  if (typeof body !== "string") {
    throw new Error("Expected a JSON act request body.");
  }
  return JSON.parse(body) as SentDraft;
};
beforeEach(() => vi.stubGlobal("fetch", vi.fn()));
it("keeps the bound case identity outside closure inputs and delegates a reviewed commit", async () => {
  const user = userEvent.setup();
  const fetch = vi.mocked(globalThis.fetch);
  fetch
    .mockImplementationOnce(() => Promise.resolve(prepared()))
    .mockResolvedValueOnce(wireResponse("operation.execute"));
  const committed = vi.fn();
  render(
    <OperationEditor
      definition={definition}
      current={current}
      observedCase={current}
      initialAct="case.close"
      onClose={vi.fn()}
      onCommitted={committed}
      onMutationLockChange={vi.fn()}
    />,
  );
  expect(
    screen.queryByLabelText("Case reference", {
      exact: true,
    }),
  ).toBeNull();
  expect(screen.getAllByText(fixtureReference).length).toBeGreaterThan(0);
  await user.click(screen.getByRole("radio", { name: /^Other$/u }));
  await user.click(getButton("Review changes"));
  await waitForReviewConfirm();
  await user.click(reviewConfirm());
  await user.click(await findButton("Return to case"));
  expect(committed).toHaveBeenCalledOnce();
  const draft = sentDraft(fetch.mock.calls[0]?.[1]?.body);
  expect(draft.binding.target).toEqual({ kind: "ID", caseId: current.subject.caseId });
  expect({ task: draft.task, inputs: draft.inputs }).toEqual({
    task: "case.close",
    inputs: { "field:outcome": "OTHER" },
  });
});

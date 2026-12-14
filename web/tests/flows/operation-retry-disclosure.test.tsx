import { withReviewContext } from "../support/review-context.fixtures";
import {
  caseSubject,
  caseDocumentInput,
  registrationInputs,
} from "../support/case-document.fixtures";
import { prefixedInputs } from "../support/submission-inputs";
import { operationAffordance } from "../support/affordances.fixtures";

import { testJournal, recoveryScope } from "../support/recovery.fixtures";
import { reviewConfirm, waitForReviewConfirm } from "../support/review-controls";

import { beforeEach, expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { act } from "@testing-library/react";
import {
  findButton,
  getButton,
  render,
  screen,
  waitFor,
} from "../support/presentation-test-support";
import { deferredResponse, draftAt, editor } from "../support/presentation-state.fixtures";
import { wireReply } from "../support/reply.fixtures";
import { fields } from "../support/service-ui.fixtures";
import { workBasis } from "../support/inputs";
import { endpointResponse } from "../support/transport-response.fixtures";
import { operationTask } from "../../src/protocol/taskCatalog";
beforeEach(() => vi.stubGlobal("fetch", vi.fn()));
const refusal = (kind: "access" | "session") =>
  kind === "access"
    ? endpointResponse("operation.execute", {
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
      })
    : new Response(
        JSON.stringify({
          hostFailure: {
            code: "SESSION_REJECTED",
            phase: "NOT_STARTED",
          },
        }),
        {
          status: 401,
          headers: {
            "content-type": "application/json",
          },
        },
      );
const currentCanary = "CURRENT_DISCLOSURE_CANARY";
const reviewCanary = "REVIEW_DISCLOSURE_CANARY";
const disclosedCurrent = caseDocumentInput({
  subject: { ...caseSubject, caseId: "20000000-0000-4000-8000-000000000001", revision: 1 },
  actions: [
    operationAffordance(
      "case.amendRegistration",
      {
        kind: "CASE",
        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
        expectedRevision: 1,
      },
      { ...prefixedInputs("field:", { ...fields.registration, policyNumber: currentCanary }) },
      [...registrationInputs],
      {},
    ),
  ],
  history: "FULL",
});
const preview = () => {
  const task = operationTask("case.amendRegistration");
  return endpointResponse("operation.preview", {
    representation: "HUMAN",
    outcome: {
      kind: "REVIEWED",
      review: withReviewContext({
        document: {
          screen: { regions: [] },
          subject: {
            kind: "REVIEW",
            confirmation: { kind: "ACKNOWLEDGEMENT" },
            consequence: task.consequence,
          },
          actions: [
            operationAffordance(
              task.id,
              {
                kind: "CASE",
                target: { kind: "ID", caseId: disclosedCurrent.subject.caseId },
                expectedRevision: 1,
              },
              {},
              [],
            ),
          ],
          links: [],
          history: null,
          nextCursor: null,
          basis: { kind: "SNAPSHOT", observation: workBasis },
          disclosure: "CURRENT",
        },
        presentation: {
          changes: [
            {
              key: "policyNumber",
              labelId: "field.policyNumber.label",
              before: { kind: "PARTY", value: currentCanary },
              after: { kind: "PARTY", value: reviewCanary },
            },
          ],
        },
      }),
    },
  });
};
const replay = () => {
  const accepted = wireReply("operation.execute");
  if (accepted.outcome.kind !== "ACCEPTED") {
    throw new Error("Acceptance fixture required");
  }
  return endpointResponse("operation.execute", {
    representation: "HUMAN",
    outcome: {
      kind: "ALREADY_ACCEPTED",
      document: {
        ...accepted.outcome.document,
        disclosure: "WITHHELD",
        screen: {
          regions: [
            {
              role: "NOTICE",
              content: {
                kind: "NOTICE",
                notices: [{ tone: "INFO", messageId: "label.detailsWithheld" }],
              },
            },
          ],
        },
      },
    },
  });
};
const beginUnknown = async (onMutationLockChange: (locked: boolean) => void) => {
  const user = userEvent.setup();
  render(
    editor({
      onMutationLockChange,
      current: disclosedCurrent,
      initialAct: "case.amendRegistration",
    }),
  );

  const claimant = screen.getByLabelText("Policy number", {
    exact: true,
  });
  expect(claimant).toHaveValue(currentCanary);
  await user.clear(claimant);
  await user.type(claimant, reviewCanary);
  await user.click(getButton("Review changes"));
  await screen.findByRole("dialog");
  expect(document.body).toHaveTextContent(currentCanary);
  expect(document.body).toHaveTextContent(reviewCanary);
  await waitForReviewConfirm();
  await user.click(reviewConfirm());
  await findButton("Send again");
  return user;
};
const expectPendingOnly = (locked: (locked: boolean) => void, busy = false) => {
  expect(screen.queryByRole("dialog", { name: "Discard these draft changes?" })).toBeNull();
  expect(
    screen.queryByRole("button", {
      name: "Review changes",
    }),
  ).toBeNull();
  expect(
    screen.queryByRole("button", {
      name: "Back to case",
    }),
  ).toBeNull();
  expect(
    screen.queryByRole("heading", {
      name: "Recorded change",
    }),
  ).toBeNull();
  expect(document.body).not.toHaveTextContent(currentCanary);
  expect(document.body).not.toHaveTextContent(reviewCanary);
  expect(locked).toHaveBeenLastCalledWith(busy, expect.any(Object));
};
it.each(["access", "session"] as const)(
  "%s refusal during uncertainty preserves exact retry through in-flight recovery and replay",
  async (kind) => {
    const pending = deferredResponse();
    vi.mocked(fetch)
      .mockImplementationOnce(() => Promise.resolve(preview()))
      .mockRejectedValueOnce(new Error("Synthetic lost confirmation"))
      .mockImplementationOnce(() => Promise.resolve(refusal(kind)))
      .mockReturnValueOnce(pending.promise)
      .mockImplementationOnce(() => Promise.resolve(replay()));
    const locked = vi.fn();
    const user = await beginUnknown(locked);
    const original = vi.mocked(fetch).mock.calls[1]?.[1]?.body;
    expect((await testJournal.list(recoveryScope)).map((entry) => entry.operationId)).toContain(
      draftAt(1).operationId,
    );
    expect(draftAt(1).binding.expectedRevision).toBe(1);
    await user.click(getButton("Send again"));
    expectPendingOnly(locked);
    await user.click(getButton("Send again"));
    expectPendingOnly(locked, true);
    expect(getButton("Send again")).toBeDisabled();
    await act(async () => {
      pending.resolve(
        endpointResponse("operation.execute", {
          representation: "HUMAN",
          outcome: { kind: "OUTCOME_UNKNOWN" },
        }),
      );
      await pending.promise;
    });
    expect(getButton("Send again")).not.toBeDisabled();
    expectPendingOnly(locked);
    await user.click(getButton("Send again"));
    await waitFor(async () => {
      expect(await testJournal.list(recoveryScope)).toEqual([]);
    });
    expect(screen.queryByRole("heading", { name: "Recorded change" })).toBeNull();
    expect(screen.queryByText("You do not have access to these details.")).toBeNull();
    expect(document.body).not.toHaveTextContent(currentCanary);
    expect(document.body).not.toHaveTextContent(reviewCanary);
    expect(screen.queryByRole("alert")).toBeNull();
    expect(
      screen.queryByRole("button", {
        name: "Send again",
      }),
    ).toBeNull();
    expect(locked).toHaveBeenLastCalledWith(false, expect.any(Object));
    expect(
      vi
        .mocked(fetch)
        .mock.calls.slice(1)
        .map((call) => call[1]?.body),
    ).toEqual([original, original, original, original]);
  },
);

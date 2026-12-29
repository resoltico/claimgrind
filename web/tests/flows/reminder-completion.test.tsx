import { withReviewContext } from "../support/review-context.fixtures";
import { within } from "@testing-library/react";
import { Page } from "../../src/ui/Page";
import { selectRowAction } from "../support/workspace-actions";
import { operationAffordance } from "../support/affordances.fixtures";
import { humanReadReply } from "../support/human-read-reply.fixtures";
import { it, expect, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { ReminderQueueWork } from "../../src/features/work/ReminderQueueWork";
import { mockEndpoint } from "../support/endpoint-mocks";
import { service } from "../../src/api/service";
import type { HumanDocument } from "@contracts/client";
import { current } from "../support/presentation-state.fixtures";
import { workBasis } from "../support/inputs";
import { reviewConfirm, waitForReviewConfirm } from "../support/review-controls";
const reminderId = "30000000-0000-4000-8000-000000000003";
const receipt: HumanDocument = {
  screen: {
    regions: [
      {
        role: "NOTICE",
        content: {
          kind: "ENTRIES",
          entries: [
            {
              key: "result",
              labelId: "label.details",
              prominence: "PRIMARY",
              value: { kind: "MESSAGE", messageId: "task.reminder.complete.done" },
            },
          ],
        },
      },
    ],
  },
  subject: { kind: "RECEIPT", operationId: "10000000-0000-7000-8000-000000000001" },
  actions: [],
  links: [
    {
      rel: "OPEN_CASE",
      labelId: "field.caseReference.label",
      link: {
        endpoint: "case.get",
        input: { target: { kind: "ID", caseId: current.subject.caseId } },
      },
    },
    {
      rel: "FOLLOW_UP",
      labelId: "field.caseReference.label",
      link: {
        endpoint: "case.get",
        input: { target: { kind: "ID", caseId: current.subject.caseId } },
      },
    },
  ],
  history: null,
  nextCursor: null,
  basis: { kind: "SNAPSHOT", observation: workBasis },
  disclosure: "CURRENT",
};
const setup = () => {
  const list = mockEndpoint("reminder.list")
    .mockResolvedValueOnce({
      kind: "outcome",
      status: 200,
      value: humanReadReply("reminder.list", {
        screen: {
          regions: [
            {
              role: "RESULTS",
              content: {
                kind: "TABLE",
                columns: [
                  {
                    key: "reference",
                    labelId: "field.caseReference.label",
                    prominence: "PRIMARY",
                    joins: null,
                    isMoney: false,
                  },
                  {
                    key: "action",
                    labelId: "input.reminderAction.label",
                    prominence: "PRIMARY",
                    joins: null,
                    isMoney: false,
                  },
                ],
                rows: [
                  {
                    key: reminderId,
                    recommended: "reminder.complete",
                    actions: [
                      operationAffordance("reminder.complete", {
                        kind: "REMINDER",
                        target: { kind: "ID", caseId: current.subject.caseId },
                        reminderId,
                        expectedRevision: 3,
                      }),
                    ],
                    values: [
                      { kind: "REFERENCE", value: "CC-55KW-SSJ4-8HMS-G1BH-73" },
                      { kind: "TEXT", value: "Call the claimant" },
                    ],
                  },
                ],
              },
            },
          ],
        },
        subject: { kind: "LIST" },
        actions: [],
        links: [],
        history: null,
        nextCursor: null,
        basis: { kind: "SNAPSHOT", observation: workBasis },
        disclosure: "CURRENT",
      }),
    })
    .mockResolvedValue({
      kind: "outcome",
      status: 200,
      value: humanReadReply("reminder.list", {
        screen: { regions: [] },
        subject: { kind: "LIST" },
        actions: [],
        links: [],
        history: null,
        nextCursor: null,
        basis: { kind: "SNAPSHOT", observation: workBasis },
        disclosure: "CURRENT",
      }),
    });
  const read = mockEndpoint("case.get").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: { representation: "HUMAN", outcome: { kind: "SUCCEEDED", document: current } },
  });
  const preview = vi.spyOn(service, "preview").mockImplementation((prepared) =>
    Promise.resolve({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        operationId: prepared.input.operationId,
        outcome: {
          kind: "REVIEWED",
          review: withReviewContext({
            document: {
              screen: { regions: [] },
              subject: {
                kind: "REVIEW",
                confirmation: { kind: "ACKNOWLEDGEMENT" },
                consequence: "ROUTINE",
              },
              actions: [
                operationAffordance(
                  "reminder.complete",
                  {
                    kind: "REMINDER",
                    target: { kind: "ID", caseId: current.subject.caseId },
                    reminderId,
                    expectedRevision: 3,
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
                  key: "state",
                  labelId: "input.reminderState.label",
                  before: { kind: "CODE", vocabulary: "reminderState", token: "PENDING" },
                  after: { kind: "CODE", vocabulary: "reminderState", token: "COMPLETED" },
                },
              ],
            },
          }),
        },
      },
    }),
  );
  const execute = vi.spyOn(service, "execute").mockImplementation((prepared) =>
    Promise.resolve({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        operationId: prepared.input.operationId,
        outcome: { kind: "ACCEPTED", document: receipt },
      },
    }),
  );
  mockEndpoint("operation.get").mockImplementation((_credential, input) =>
    Promise.resolve({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        operationId: input.operationId,
        outcome: { kind: "ACCEPTED", byRequester: true, document: receipt },
      },
    }),
  );
  const lock = vi.fn();
  render(
    <Page id="reminders-test-title" title="Reminders">
      <ReminderQueueWork
        renderToolbar={(exportAction) => exportAction}
        filter={{ view: "PENDING" }}
        onLockChange={lock}
        disclosureAvailable
      />
    </Page>,
  );
  return { list, read, preview, execute, lock };
};
it("opens a dated completion draft from a row action and writes only after review and confirmation", async () => {
  const { read, preview, execute } = setup();
  const user = userEvent.setup();
  const row = await screen.findByRole("row", { name: /Call the claimant/u });
  expect(read).not.toHaveBeenCalled();
  expect(preview).not.toHaveBeenCalled();
  expect(execute).not.toHaveBeenCalled();
  await selectRowAction(user, row, "Complete with details…");
  expect(await screen.findByText("Done on")).toBeVisible();
  expect(preview).not.toHaveBeenCalled();
  await user.click(await screen.findByRole("button", { name: "Review changes" }));
  await waitForReviewConfirm();
  expect(document.querySelector(".ui-completion-popover")).not.toBeNull();
  expect(read).toHaveBeenCalledTimes(1);
  expect(preview).toHaveBeenCalledTimes(1);
  expect(execute).not.toHaveBeenCalled();
  expect(preview.mock.calls[0]![0].input).toMatchObject({
    task: "reminder.complete",
    binding: {
      kind: "REMINDER",
      target: { kind: "ID", caseId: current.subject.caseId },
      reminderId,
      expectedRevision: 3,
    },
    inputs: {},
  });
  await user.click(reviewConfirm());
  await waitFor(() => {
    expect(execute).toHaveBeenCalledTimes(1);
  });
  expect(execute.mock.calls[0]![0]).toBe(preview.mock.calls[0]![0]);
  await waitFor(() => {
    expect(screen.queryByRole("dialog")).toBeNull();
  });
  await user.click(await screen.findByRole("button", { name: "View receipt" }));
  expect(
    await within(screen.getByRole("dialog", { name: "View receipt" })).findByText(
      "Reminder completed.",
    ),
  ).toBeVisible();
  await user.keyboard("{Escape}");
  expect(screen.queryByText("Call the claimant")).toBeNull();
});

it("keeps the selected frozen completion after a refusal and masks queue facts through later unknown replies", async () => {
  const { read, preview, execute } = setup();
  execute
    .mockReset()
    .mockResolvedValueOnce({
      kind: "deliveryFailure",
      notice: { kind: "local", reason: "unreachable" },
      dispatched: true,
    })
    .mockImplementationOnce((prepared) =>
      Promise.resolve({
        kind: "outcome",
        status: 200,
        value: {
          representation: "HUMAN",
          operationId: prepared.input.operationId,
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
        },
      }),
    )
    .mockImplementation((prepared) =>
      Promise.resolve({
        kind: "outcome",
        status: 200,
        value: {
          representation: "HUMAN",
          operationId: prepared.input.operationId,
          outcome: { kind: "OUTCOME_UNKNOWN" },
        },
      }),
    );
  const user = userEvent.setup();
  await selectRowAction(
    user,
    await screen.findByRole("row", { name: /Call the claimant/u }),
    "Complete with details…",
  );
  await user.click(await screen.findByRole("button", { name: "Review changes" }));
  await waitForReviewConfirm();
  await user.click(reviewConfirm());
  await user.click(await screen.findByRole("button", { name: "Send again" }));
  await waitFor(() => {
    expect(document.body).not.toHaveTextContent("Call the claimant");
  });
  expect(document.querySelector(".ui-completion-popover")).toBeNull();
  expect(screen.getByRole("dialog")).toBeVisible();
  await user.click(screen.getByRole("button", { name: "Send again" }));
  await waitFor(() => {
    expect(execute).toHaveBeenCalledTimes(3);
  });
  expect(document.body).not.toHaveTextContent("Call the claimant");
  // The refusal has the page asked once more. The reply that nothing is known asks for nothing.
  expect(read).toHaveBeenCalledTimes(2);
  expect(preview).toHaveBeenCalledTimes(1);
  expect(execute.mock.calls[1]![0]).toBe(execute.mock.calls[0]![0]);
  expect(execute.mock.calls[2]![0]).toBe(execute.mock.calls[0]![0]);
});

it("completes the recommended reminder without waiting for review consent", async () => {
  const { read, preview, execute } = setup();
  const user = userEvent.setup();
  await user.click(await screen.findByRole("button", { name: /^Complete reminder:/u }));
  await waitFor(() => {
    expect(execute).toHaveBeenCalledOnce();
  });
  expect(read).toHaveBeenCalledOnce();
  expect(preview).toHaveBeenCalledOnce();
  expect(execute.mock.calls[0]![0]).toBe(preview.mock.calls[0]![0]);
  expect(screen.queryByRole("button", { name: "Review changes" })).toBeNull();
  await user.click(await screen.findByRole("button", { name: "View receipt" }));
  expect(
    await within(screen.getByRole("dialog", { name: "View receipt" })).findByText(
      "Reminder completed.",
    ),
  ).toBeVisible();
});

import { operationAffordance } from "../../../support/affordances.fixtures";
import { afterEach, expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import type { CurrentCase } from "../../../../src/protocol/types";
import { render, screen } from "../../../support/presentation-test-support";
import { CaseNotes } from "../../../../src/features/case/CaseNotes";
import { ReminderList } from "../../../../src/features/work/ReminderList";

const caseId = "00000000-0000-4000-8000-000000000001";
const noteId = "00000000-0000-4000-8000-000000000002";
const reminderId = "00000000-0000-4000-8000-000000000003";
const basis = {
  kind: "SNAPSHOT",
  observation: {
    observedAt: "2026-11-09T12:00:00.000000Z",
    businessDate: "2026-11-09",
    timeZone: "Etc/UTC",
  },
} as const;
afterEach(() => vi.unstubAllGlobals());

it("renders supplied note narrative and author captions and binds remove to the Core handle", async () => {
  const current: CurrentCase = {
    screen: {
      regions: [
        {
          role: "NOTES",
          titleId: "section.notes.label",
          count: { kind: "notes", value: 1 },
          content: {
            kind: "TABLE",
            columns: [
              {
                key: "noteText",
                labelId: "field.noteText.label",
                prominence: "SECONDARY",
                joins: null,
                isMoney: false,
              },
              {
                key: "recordedBy",
                labelId: "label.recordedBy",
                prominence: "PRIMARY",
                joins: null,
                isMoney: false,
              },
            ],
            rows: [
              {
                key: noteId,
                actions: [
                  operationAffordance("note.remove", {
                    kind: "NOTE",
                    target: { kind: "ID", caseId },
                    noteId,
                  }),
                ],
                values: [
                  { kind: "NARRATIVE", value: "Core note narrative Ω" },
                  { kind: "TEXT", value: "Core opaque author Ψ" },
                ],
              },
            ],
          },
        },
      ],
    },
    subject: { kind: "CASE", caseId, revision: 7, workRevision: 2 },
    actions: [
      operationAffordance(
        "note.remove",
        { kind: "NOTE", target: { kind: "ID", caseId }, noteId },
        {},
        [],
        {},
      ),
    ],
    links: [],
    history: "NONE",
    nextCursor: null,
    basis,
    disclosure: "CURRENT",
  };
  const remove = vi.fn();
  render(
    <CaseNotes
      caseId={current.subject.caseId}
      current={current}
      editing={false}
      onAdd={vi.fn()}
      onRemove={remove}
      onDisclosureRefused={vi.fn()}
    />,
  );
  expect(screen.getByText("Core note narrative Ω")).toBeVisible();
  expect(screen.getByText("Core opaque author Ψ")).toBeVisible();
  const user = userEvent.setup();
  await user.click(screen.getByRole("button", { name: "Actions for Notes" }));
  await user.click(screen.getByRole("menuitem", { name: "Remove note" }));
  expect(remove).toHaveBeenCalledWith(
    expect.objectContaining({
      task: "note.remove",
      binding: { kind: "NOTE", target: { kind: "ID", caseId }, noteId },
    }),
  );
  expect(screen.queryByText(noteId)).not.toBeInTheDocument();
});

it("renders reminder rows from Core while actions use versioned task controls without raw reminder data", async () => {
  const document = {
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
                labelId: "field.reminderAction.label",
                prominence: "PRIMARY",
                joins: null,
                isMoney: false,
              },
            ],
            rows: [
              {
                key: reminderId,
                recommended: "reminder.complete",
                link: { endpoint: "case.get", input: { target: { kind: "ID", caseId } } },
                actions: [
                  operationAffordance("reminder.complete", {
                    kind: "REMINDER",
                    target: { kind: "ID", caseId },
                    reminderId,
                    expectedRevision: 4,
                  }),
                ],
                values: [
                  { kind: "TEXT", value: "Core case caption Ω" },
                  { kind: "TEXT", value: "Core reminder caption Ψ" },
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
    basis,
    disclosure: "CURRENT",
  };
  vi.stubGlobal(
    "fetch",
    vi
      .fn()
      .mockResolvedValue(
        new Response(
          JSON.stringify({ representation: "HUMAN", outcome: { kind: "SUCCEEDED", document } }),
          { status: 200, headers: { "Content-Type": "application/json" } },
        ),
      ),
  );
  const act = vi.fn();
  render(<ReminderList filter={{}} onAct={act} />);
  await screen.findByText("Core reminder caption Ψ");
  expect(screen.getByRole("link", { name: "Core case caption Ω" })).toHaveAttribute(
    "href",
    expect.stringContaining(caseId),
  );
  await userEvent.click(screen.getByRole("button", { name: /complete/iu }));
  expect(act).toHaveBeenCalledWith(
    expect.objectContaining({
      task: "reminder.complete",
      binding: {
        kind: "REMINDER",
        target: { kind: "ID", caseId },
        reminderId,
        expectedRevision: 4,
      },
    }),
    expect.any(String),
    true,
  );
});

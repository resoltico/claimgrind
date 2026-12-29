import {
  caseSubject,
  caseDocumentInput,
  caseIdentityScreen,
} from "../support/case-document.fixtures";
import { operationAffordance } from "../support/affordances.fixtures";

import { requestAddress, endpointResponse } from "../support/transport-response.fixtures";
import { act, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, expect, it, vi } from "vitest";
import { render, screen, TestSession, waitFor } from "../support/presentation-test-support";
import { definition } from "../support/service-ui.fixtures";
import { CaseDetail } from "../../src/features/case/CaseDetail";

const readable = caseDocumentInput(
  {
    subject: { ...caseSubject, revision: 4 },
    actions: [
      operationAffordance(
        "work.update",
        {
          kind: "WORK",
          target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
          expectedRevision: caseSubject.workRevision,
        },
        {},
        ["field:handlingSummary", "field:responsibleActor"],
        {},
      ),
      operationAffordance("reminder.create", {
        kind: "REMINDER",
        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
      }),
    ],
    history: "NONE",
  },
  {
    regions: [
      ...caseIdentityScreen.regions,
      {
        role: "WORK",
        titleId: "section.work.label",
        content: {
          kind: "ENTRIES",
          entries: [
            {
              key: "handlingSummary",
              labelId: "field.handlingSummary.label",
              prominence: "PRIMARY",
              value: { kind: "ABSENT", reasonId: "label.notRecorded" },
            },
          ],
        },
      },
      {
        role: "NEXT_REMINDERS",
        titleId: "label.reminders",
        content: {
          kind: "TABLE",
          columns: [
            {
              key: "action",
              labelId: "field.reminderAction.label",
              prominence: "PRIMARY",
              joins: null,
              isMoney: false,
            },
          ],
          rows: [],
        },
      },
    ],
  },
);
const response = () =>
  endpointResponse("case.get", {
    representation: "HUMAN",
    outcome: { kind: "SUCCEEDED", document: readable },
  });
const detail = (credential: string, epoch = 0) => (
  <TestSession credential={credential} epoch={epoch}>
    <CaseDetail
      target={{ kind: "ID", caseId: readable.subject.caseId }}
      reloadSignal={0}
      definition={definition.catalog}
      onBack={vi.fn()}
      onAct={vi.fn()}
    />
  </TestSession>
);
afterEach(() => vi.unstubAllGlobals());
it("masks the prior session work draft and waits for a fresh read before offering new work", async () => {
  let release!: (value: Response) => void;
  const pending = new Promise<Response>((resolve) => {
    release = resolve;
  });
  let reads = 0;
  const fetch = vi.fn<typeof globalThis.fetch>().mockImplementation((request) => {
    if (requestAddress(request) === "/api/case.get") {
      reads += 1;
      return reads === 2 ? pending : Promise.resolve(response());
    }
    return new Promise<Response>(() => {
      /* Keep optional lookup reads pending. */
    });
  });
  vi.stubGlobal("fetch", fetch);
  const view = render(detail("before"));
  const user = userEvent.setup();
  await user.click(await screen.findByRole("button", { name: "Edit handling summary" }));
  const dialog = screen.getByRole("dialog", { name: "Update case work" });
  expect(within(dialog).getByRole("heading", { name: "Update case work" })).toHaveFocus();
  const field = screen.getByRole("textbox", { name: "Handling summary" });
  await user.type(field, "private work draft{Enter}ثانٍ");
  expect(field).toHaveValue("private work draft\nثانٍ");
  view.rerender(detail("after", 1));
  await waitFor(() => {
    expect(screen.queryByRole("textbox", { name: "Handling summary" })).toBeNull();
  });
  expect(document.querySelector('.record-view [data-entry="policyNumber"]')).toBeNull();
  expect(document.querySelector(".case-work")).toBeNull();
  await act(async () => {
    release(response());
    await pending;
  });
  expect(screen.queryByDisplayValue("private work draft\nثانٍ")).toBeNull();
  await user.click(await screen.findByRole("button", { name: "Edit handling summary" }));
  const fresh = await screen.findByRole("textbox", { name: "Handling summary" });
  expect(fresh).toHaveValue("");
  await user.type(fresh, "New session draft");
  expect(
    fetch.mock.calls.every(([url]) =>
      ["/api/case.get", "/api/case.assignees"].includes(requestAddress(url)),
    ),
  ).toBe(true);
  await user.click(screen.getAllByRole("button", { name: "Close" })[0]!);
  await user.click(await screen.findByRole("button", { name: "Discard and leave" }));
  expect(await screen.findByRole("button", { name: "Edit handling summary" })).toHaveFocus();
});

it("keeps the same draft owner through workspace rerenders without sending a mutation", async () => {
  const fetch = vi.fn<typeof globalThis.fetch>().mockResolvedValue(response());
  vi.stubGlobal("fetch", fetch);
  const user = userEvent.setup();
  const view = render(detail("same-owner"));
  await screen.findByRole("heading", { name: "Reminders" });
  const workspace = view.container.querySelector(".case-workspace");
  expect(view.container.querySelectorAll(".case-workspace .case-area-next")).toHaveLength(1);
  await user.click(screen.getByRole("button", { name: "Edit handling summary" }));
  const field = screen.getByRole("textbox", { name: "Handling summary" });
  await user.type(field, "Saved across layout — ثانٍ");
  view.rerender(detail("same-owner"));
  expect(screen.getByRole("textbox", { name: "Handling summary" })).toBe(field);
  expect(field).toHaveValue("Saved across layout — ثانٍ");
  view.rerender(detail("same-owner"));
  expect(screen.getByRole("textbox", { name: "Handling summary" })).toBe(field);
  expect(view.container.querySelector(".case-workspace")).toBe(workspace);
  expect(
    fetch.mock.calls.every(([url]) =>
      ["/api/case.get", "/api/case.assignees"].includes(requestAddress(url)),
    ),
  ).toBe(true);
});

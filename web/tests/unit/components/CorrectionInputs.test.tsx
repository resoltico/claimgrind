import { operationAffordance } from "../../support/affordances.fixtures";
import { expect, it } from "vitest";
import userEvent from "@testing-library/user-event";
import { render, screen } from "../../support/presentation-test-support";
import { CorrectionInputs } from "../../../src/components/CorrectionInputs";
import { TaskInputs } from "../../../src/components/TaskInputs";
import { operationTask } from "../../../src/protocol/taskCatalog";
import type { CurrentCase } from "../../../src/protocol/types";
const current: CurrentCase = {
  screen: {
    regions: [
      {
        role: "FACTS",
        titleId: "group.registration.label",
        content: {
          kind: "ENTRIES",
          entries: [
            {
              key: "policyNumber",
              labelId: "field.policyNumber.label",
              prominence: "PRIMARY",
              value: {
                kind: "TEXT",
                value: "Other read-only facts Ψ",
              },
            },
          ],
        },
      },
    ],
    currentGroups: [
      {
        group: "registration",
        section: {
          titleId: "label.details",
          entries: [
            {
              key: "opaque-before",
              labelId: "field.policyNumber.label",
              prominence: "PRIMARY",
              value: {
                kind: "TEXT",
                value: "Core saved group caption Ω",
              },
            },
          ],
        },
      },
    ],
  },
  subject: {
    kind: "CASE",
    caseId: "00000000-0000-4000-8000-000000000001",
    revision: 7,
    workRevision: 0,
  },
  actions: [
    operationAffordance(
      "case.correct",
      {
        kind: "CASE",
        target: { kind: "ID", caseId: "00000000-0000-4000-8000-000000000001" },
        expectedRevision: 7,
      },
      {},
      [],
      {},
    ),
  ],
  links: [],
  history: "NONE",
  nextCursor: null,
  basis: {
    kind: "SNAPSHOT",
    observation: {
      observedAt: "2026-11-09T12:00:00.000000Z",
      businessDate: "2026-11-09",
      timeZone: "Etc/UTC",
    },
  },
  disclosure: "CURRENT",
};
const draft = <input aria-label="Authored replacement" defaultValue="User draft value" />;
it("uses the explicit core group section for Before and keeps the authored replacement separate", () => {
  render(
    <CorrectionInputs group="registration" current={current}>
      {draft}
    </CorrectionInputs>,
  );
  expect(screen.getByText("Core saved group caption Ω")).toBeVisible();
  expect(screen.queryByText("Other read-only facts Ψ")).not.toBeInTheDocument();
  expect(
    screen.getByRole("textbox", {
      name: "Authored replacement",
    }),
  ).toHaveValue("User draft value");
  expect(
    screen.getAllByRole("heading").every((heading) => heading.textContent?.includes("Details")),
  ).toBe(true);
});
it("removes the saved Before section synchronously when its core group disappears without clearing user input", async () => {
  const view = render(
    <CorrectionInputs group="registration" current={current}>
      {draft}
    </CorrectionInputs>,
  );
  expect(screen.getByText("Core saved group caption Ω")).toBeVisible();
  const input = screen.getByRole("textbox", {
    name: "Authored replacement",
  });
  await userEvent.clear(input);
  await userEvent.type(input, "Edited unfinished draft");
  const withheldGroup: CurrentCase = {
    ...current,
    screen: {
      ...current.screen,
      currentGroups: [],
    },
  };
  view.rerender(
    <CorrectionInputs group="registration" current={withheldGroup}>
      {draft}
    </CorrectionInputs>,
  );
  expect(screen.queryByText("Core saved group caption Ω")).not.toBeInTheDocument();
  expect(screen.queryByText("Other read-only facts Ψ")).not.toBeInTheDocument();
  expect(
    screen.getByRole("textbox", {
      name: "Authored replacement",
    }),
  ).toHaveValue("Edited unfinished draft");
});

it("keeps a field and its focus in its group while access is checked", () => {
  const task = operationTask("case.amendRegistration");
  const caseId = "00000000-0000-4000-8000-000000000001";
  const form = (observed: CurrentCase | null) => (
    <TaskInputs
      task={task}
      binding={{ kind: "CASE", target: { kind: "ID", caseId }, expectedRevision: 7 }}
      current={observed}
      caseId={caseId}
      values={{ "field:policyNumber": observed === null ? "" : "PRIVATE-POLICY" }}
      disabled={false}
      hidden={
        observed === null
          ? { inputs: new Set(["field:policyNumber"]), reasonId: "checking" }
          : undefined
      }
      errors={{}}
      onChange={() => undefined}
      onFieldsChange={() => undefined}
    />
  );
  const view = render(form(current));
  const field = document.querySelector<HTMLInputElement>('[name="field:policyNumber"]')!;
  expect(field.closest(".correction-group")).not.toBeNull();
  field.focus();
  view.rerender(form(null));
  expect(field).toHaveFocus();
  expect(field).toHaveValue("");
  expect(screen.queryByText("Core saved group caption Ω")).toBeNull();
  view.rerender(form(current));
  expect(field).toHaveFocus();
  expect(field).toHaveValue("PRIVATE-POLICY");
});

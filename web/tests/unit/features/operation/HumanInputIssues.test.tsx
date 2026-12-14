import { expect, it } from "vitest";
import userEvent from "@testing-library/user-event";
import type { HumanRejection, HumanInputIssue } from "@contracts/client";
import { render, screen } from "../../../support/presentation-test-support";
import { OperationErrors } from "../../../../src/features/operation/OperationErrors";
import { projectTaskIssues, taskRowInputKey } from "../../../../src/operation/taskIssues";
import { operationTask } from "../../../../src/protocol/taskCatalog";
const issue: HumanInputIssue = {
  input: "field:paymentDate",
  row: null,
  message: {
    messageId: "label.before",
    arguments: [],
  },
};
const rejection = (
  issues: ReadonlyArray<HumanInputIssue>,
): Extract<HumanRejection, { kind: "INPUT" }> => ({
  kind: "INPUT",
  issues,
  advice: {
    action: "CORRECT_INPUT",
    message: {
      messageId: "diagnostic.INVALID_INPUT",
      arguments: [
        {
          key: "issueCount",
          value: {
            kind: "COUNT",
            value: issues.length,
          },
        },
      ],
    },
  },
});
it("keeps an unbound semantic issue visible", () => {
  const value = rejection([issue]);
  const projection = projectTaskIssues([issue], operationTask("people.admit"), {});
  expect(projection.unbound).toEqual([issue]);
  render(
    <OperationErrors
      model={{
        task: operationTask("people.admit"),
        values: {},
        notice: {
          kind: "human",
          advice: value.advice,
        },
        fieldErrors: projection.fields,
        rejection: value,
      }}
    />,
  );
  expect(screen.getByText("Before")).toBeVisible();
  expect(screen.queryByRole("link")).not.toBeInTheDocument();
});
it("distinguishes repeated Core issues by current row label and focuses their stable keys", async () => {
  const first: HumanInputIssue = { ...issue, input: "input:role", row: 0 };
  const second: HumanInputIssue = { ...first, row: 1 };
  const value = rejection([first, second, issue]);
  const task = operationTask("people.admit");
  const projection = projectTaskIssues(value.issues, task, {
    peopleGrants: ["original-a", "original-b"],
  });
  const firstKey = taskRowInputKey("peopleGrants", "original-a", "input:role");
  const secondKey = taskRowInputKey("peopleGrants", "original-b", "input:role");
  render(
    <>
      <input aria-label="Current first row" name={secondKey} />
      <input aria-label="Current second row" name={firstKey} />
      <OperationErrors
        model={{
          task,
          values: {
            peopleGrants: {
              kind: "COLLECTION",
              rows: [
                { key: "original-b", values: {} },
                { key: "original-a", values: {} },
              ],
            },
          },
          notice: { kind: "human", advice: value.advice },
          fieldErrors: projection.fields,
          rejection: value,
        }}
      />
    </>,
  );
  const user = userEvent.setup();
  const links = screen.getAllByRole("link");
  expect(links).toHaveLength(2);
  expect(links[0]).toHaveAccessibleName("Role 2, Role — Before");
  expect(links[1]).toHaveAccessibleName("Role 1, Role — Before");
  expect(screen.getAllByText("Before", { exact: true })).toHaveLength(3);
  await user.click(links[0]!);
  expect(screen.getByRole("textbox", { name: "Current second row" })).toHaveFocus();
  await user.click(links[1]!);
  expect(screen.getByRole("textbox", { name: "Current first row" })).toHaveFocus();
});

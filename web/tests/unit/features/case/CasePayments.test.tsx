import { selectRowAction } from "../../../support/workspace-actions";
import { operationAffordance } from "../../../support/affordances.fixtures";
import { expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { moneyText, render, screen } from "../../../support/presentation-test-support";
import { workBasis } from "../../../support/inputs";
import { current as bindingDocument } from "../../../support/operation-form.fixtures";
import type { CurrentCase } from "../../../../src/protocol/types";
import { CasePayments } from "../../../../src/features/case/CasePayments";
import { MoneyMeter } from "../../../../src/ui/regions/MoneyMeter";
import type { Region } from "@contracts/client";
const first = "10000000-0000-7000-8000-000000000003";
const second = "10000000-0000-7000-8000-000000000004";
const current: CurrentCase = {
  ...bindingDocument,
  actions: bindingDocument.actions.filter((action) =>
    new Set<string>(["case.removePayment"]).has(action.task),
  ),
};
const supplied: Region = {
  role: "PAYMENTS",
  titleId: "label.paymentDecisionAndPayments",
  content: {
    kind: "TABLE",
    columns: [
      {
        key: "paymentDate",
        labelId: "field.paymentDate.label",
        prominence: "PRIMARY",
        joins: null,
        isMoney: false,
      },
      {
        key: "paidAmount",
        labelId: "field.paidAmount.label",
        prominence: "PRIMARY",
        joins: null,
        isMoney: true,
      },
    ],
    rows: [
      {
        key: second,
        actions: [
          operationAffordance("case.removePayment", {
            kind: "CASE",
            target: { kind: "ID", caseId: current.subject.caseId },
            expectedRevision: current.subject.revision,
            paymentId: second,
          }),
        ],
        values: [
          { kind: "DATE", value: "2026-09-03" },
          { kind: "MONEY", amount: "77", currency: "USD", displayScale: 2 },
        ],
      },
      {
        key: first,
        actions: [
          operationAffordance("case.removePayment", {
            kind: "CASE",
            target: { kind: "ID", caseId: current.subject.caseId },
            expectedRevision: current.subject.revision,
            paymentId: first,
          }),
        ],
        values: [
          { kind: "DATE", value: "2026-09-02" },
          { kind: "MONEY", amount: "23", currency: "USD", displayScale: 2 },
        ],
      },
    ],
    sections: [],
  },
};
const withoutRowActions = (): Region => {
  const { content } = supplied;
  if (content.kind !== "TABLE") {
    throw new Error("Table fixture required");
  }
  return {
    ...supplied,
    content: { ...content, rows: content.rows.map(({ key, values }) => ({ key, values })) },
  };
};
it("renders supplied payment facts and binds reordered row removal by entry identity", async () => {
  const onAct = vi.fn();
  render(<CasePayments region={supplied} current={current} onAct={onAct} onChanged={vi.fn()} />);
  expect(screen.getByText(moneyText("77.00 USD"))).toBeVisible();
  expect(screen.queryByText(moneyText("30.00 EUR"))).toBeNull();
  expect(screen.queryByRole("button", { name: "Change decision" })).toBeNull();
  await selectRowAction(
    userEvent.setup(),
    screen.getByRole("row", { name: /77.00 USD/u }),
    "Remove payment entry",
  );
  expect(onAct).toHaveBeenCalledExactlyOnceWith(
    expect.objectContaining<{ task: string; binding: unknown }>({
      task: "case.removePayment",
      binding: expect.objectContaining({ paymentId: second }),
    }),
    expect.any(String),
  );
});
it("offers no removal when Core withdraws its row controls", () => {
  render(
    <CasePayments
      region={withoutRowActions()}
      current={{
        ...current,
        actions: current.actions.filter((action) => new Set<string>([]).has(action.task)),
      }}
      onAct={vi.fn()}
      onChanged={vi.fn()}
    />,
  );
  expect(screen.queryByRole("button", { name: /^Actions for /u })).toBeNull();
});
it("renders the supplied partial position and exact accessible caption", () => {
  render(
    <MoneyMeter
      timeZone={workBasis.timeZone}
      meter={{
        position: 999,
        maximum: 1000,
        description: {
          messageId: "label.paymentProgress",
          arguments: [
            {
              key: "paid",
              value: {
                kind: "MONEY",
                amount: "999999999999999999.998",
                currency: "KWD",
                displayScale: 3,
              },
            },
            {
              key: "payable",
              value: {
                kind: "MONEY",
                amount: "999999999999999999.999",
                currency: "KWD",
                displayScale: 3,
              },
            },
          ],
        },
      }}
    />,
  );
  const meter = screen.getByRole("meter", { name: /^Net paid /u });
  expect(meter).toHaveAttribute("value", "999");
  expect(meter).toHaveAttribute("max", "1000");
  expect(document.body).toHaveTextContent("999,999,999,999,999,999.998");
  expect(document.body).toHaveTextContent("999,999,999,999,999,999.999");
});
it("shows both empty payment messages in the card's plain secondary style", () => {
  const { content } = supplied;
  if (content.kind !== "TABLE") {
    throw new Error("Table fixture required");
  }
  render(
    <CasePayments
      region={{
        ...supplied,
        emptyId: "label.noPayments",
        content: {
          ...content,
          rows: [],
          sections: [
            { titleId: "group.decision.label", emptyId: "empty.paymentDecision", entries: [] },
          ],
        },
      }}
      current={current}
      onAct={vi.fn()}
      onChanged={vi.fn()}
    />,
  );
  const messages = ["No payment decision yet", "No payment entries recorded."].map((text) =>
    screen.getByText(text),
  );
  for (const message of messages) {
    expect(message.classList.contains("payments-empty")).toBe(true);
    expect(message.closest(".empty-state")).toBeNull();
  }
});

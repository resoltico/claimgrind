import { within } from "@testing-library/react";
import { expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { IdentifierValue } from "../../../src/components/IdentifierValue";
import { PresentedValue } from "../../../src/components/PresentedValue";
import type { RegionContent } from "@contracts/client";
import joinedCaseRows from "../../../../tests/fixtures/joined-case-rows.json";
import { DataTable } from "../../../src/ui/DataTable";
import { render, screen } from "../../support/presentation-test-support";
import { operationAffordance } from "../../support/affordances.fixtures";

const view: Extract<RegionContent, { kind: "TABLE" }> = {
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
      key: "due",
      labelId: "field.reminderDueDate.label",
      prominence: "SECONDARY",
      joins: null,
      isMoney: false,
    },
    {
      key: "revision",
      labelId: "field.expectedRevision.label",
      prominence: "DETAIL",
      joins: null,
      isMoney: false,
    },
  ],
  rows: [
    {
      key: "case",
      values: [
        { kind: "REFERENCE", value: "CC-55KW-SSJ4-8HMS-G1BH-73" },
        { kind: "ABSENT", reasonId: "label.notRecorded" },
        { kind: "IDENTIFIER", value: "unlisted-revision" },
      ],
      detail: {
        summary: null,
        highlights: [],
        sections: [
          {
            titleId: "label.details",
            entries: [
              {
                key: "private",
                labelId: "label.reason",
                prominence: "PRIMARY",
                value: { kind: "TEXT", value: "Authorized retained row detail" },
              },
            ],
          },
        ],
      },
    },
  ],
};

it("lists primary and secondary cells, preserves the absent value label and omits detail columns", () => {
  const { container } = render(<DataTable list="ROWS" view={view} />);
  expect(screen.getAllByRole("columnheader")).toHaveLength(3);
  expect(screen.queryByText("unlisted-revision")).not.toBeInTheDocument();
  const stacked = container.querySelector(".data-table-stack");
  expect(stacked?.textContent).toBe("");
  const due = container.querySelector('[data-column="due"]');
  expect(due).toHaveTextContent("Not recorded");
  expect(due?.querySelector('[aria-hidden="true"]')).toHaveTextContent("—");
});

it("keeps all joined case attention in the compact list's accessible name", () => {
  render(
    <DataTable
      list="ROWS"
      view={{
        kind: "TABLE",
        columns: [
          {
            key: "headline",
            labelId: "label.overview",
            prominence: "PRIMARY",
            joins: null,
            isMoney: false,
          },
          {
            key: "attention",
            labelId: "label.attention",
            prominence: "DETAIL",
            joins: "headline",
            isMoney: false,
          },
        ],
        rows: [
          {
            key: "case",
            values: [
              { kind: "STATE", vocabulary: "headline", token: "UNDECIDED" },
              {
                kind: "CODES",
                vocabulary: "attention",
                tokens: ["NO_PENDING_REMINDER", "UNASSIGNED"],
              },
            ],
          },
        ],
      }}
    />,
  );
  const chips = screen.getByRole("list", { name: /Undecided.*No pending reminder.*Unassigned/u });
  expect(within(chips).getByText("Undecided")).toBeVisible();
  expect(within(chips).getByText("No pending reminder")).toBeVisible();
  expect(within(chips).getByText("+1")).toBeVisible();
  expect(within(chips).queryByText("Unassigned")).toBeNull();
});

const joinedCases: typeof view = {
  kind: "TABLE",
  columns: [
    {
      key: "state",
      labelId: "label.overview",
      prominence: "PRIMARY",
      joins: null,
      isMoney: false,
    },
    {
      key: "action",
      labelId: "field.reminderAction.label",
      prominence: "SECONDARY",
      joins: "state",
      isMoney: false,
    },
    {
      key: "due",
      labelId: "field.reminderDueDate.label",
      prominence: "SECONDARY",
      joins: "state",
      isMoney: false,
    },
    {
      key: "attention",
      labelId: "label.attention",
      prominence: "PRIMARY",
      joins: "state",
      isMoney: false,
    },
  ],
  rows: joinedCaseRows as typeof view.rows,
};

it("renders the shared CLI and web case joins in the declared order", () => {
  const { container } = render(<DataTable list="ROWS" view={joinedCases} />);
  const [unreminded, reminded] = [...container.querySelectorAll("tbody tr")];
  const compact = within(unreminded as HTMLElement).getByRole("list", {
    name: /Undecided.*No pending reminder.*Unassigned/u,
  });
  expect(within(compact).getByText("+1")).toBeVisible();
  expect(unreminded?.querySelector(".data-table-joined")).toBeNull();
  expect(within(reminded as HTMLElement).getByText("Overdue deadline")).toBeVisible();
  expect(
    [...reminded!.querySelectorAll(".data-table-joined > *")].map((element) =>
      element.getAttribute("data-kind"),
    ),
  ).toEqual(["TEXT", "DATE"]);
  expect(within(reminded as HTMLElement).getByText("Call claimant")).toBeVisible();
  expect(reminded?.querySelector("time")).toHaveAttribute("datetime", "2026-11-24");
});

it("combines chips even when their anchor is the row link", () => {
  render(
    <DataTable
      list="ROWS"
      view={{
        ...joinedCases,
        rows: [
          {
            ...joinedCases.rows[0]!,
            link: {
              endpoint: "case.get",
              input: { target: { kind: "REFERENCE", caseReference: "CC-55KW-SSJ4-8HMS-G1BH-73" } },
            },
          },
        ],
      }}
    />,
  );
  const link = screen.getByRole("link");
  expect(within(link).getByRole("list")).toHaveAccessibleName(
    /Undecided.*No pending reminder.*Unassigned/u,
  );
});

it("retains a secondary absent anchor with a present join in the stacked values", () => {
  const { container } = render(
    <DataTable
      list="ROWS"
      view={{
        kind: "TABLE",
        columns: [
          view.columns[0]!,
          { ...view.columns[1]!, key: "anchor" },
          {
            ...view.columns[2]!,
            key: "joined",
            prominence: "SECONDARY",
            joins: "anchor",
            labelId: "field.reminderAction.label",
          },
        ],
        rows: [
          {
            key: "row",
            values: [
              { kind: "REFERENCE", value: "CC-55KW-SSJ4-8HMS-G1BH-73" },
              { kind: "ABSENT", reasonId: "label.notRecorded" },
              { kind: "TEXT", value: "Call claimant" },
            ],
          },
        ],
      }}
    />,
  );
  const stack = container.querySelector('[data-stacked-column="anchor"]');
  expect(stack).toHaveTextContent("Not recorded");
  expect(stack).toHaveTextContent("Call claimant");
});

it("uses the supplied empty message for a table section without entries", () => {
  render(
    <DataTable
      list="ROWS"
      view={{
        ...view,
        sections: [
          {
            titleId: "group.decision.label",
            emptyId: "empty.paymentDecision",
            entries: [],
          },
        ],
      }}
    />,
  );
  const decision = within(screen.getByRole("group", { name: "Payment decision" }));
  expect(decision.getByText("No payment decision yet")).toBeVisible();
  expect(decision.queryByText("Not recorded")).not.toBeInTheDocument();
});

it("shows the selected row's details in a dialog and removes them when the read withdraws the row", async () => {
  const user = userEvent.setup();
  const { rerender } = render(<DataTable list="ROWS" view={view} />);
  await user.click(screen.getByRole("button", { name: "Actions for CC-55KW-SSJ4-8HMS-G1BH-73" }));
  await user.click(screen.getByRole("menuitem", { name: "View details" }));
  expect(
    within(screen.getByRole("dialog")).getByText("Authorized retained row detail"),
  ).toBeVisible();
  rerender(<DataTable list="ROWS" view={{ ...view, rows: [] }} />);
  expect(screen.queryByText("Authorized retained row detail")).not.toBeInTheDocument();
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
});

it("keeps blocked row actions in the menu with visible and accessible core advice", async () => {
  const user = userEvent.setup();
  const onAction = vi.fn();
  const binding = {
    kind: "CASE",
    target: { kind: "REFERENCE", caseReference: "CC-55KW-SSJ4-8HMS-G1BH-73" },
    expectedRevision: 1,
  } as const;
  const action = operationAffordance("case.close", binding);
  const blocked = {
    ...action,
    blocked: {
      action: "ASK_FOR_ACCESS",
      message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
    },
  } as const;
  const row = {
    ...view.rows[0]!,
    actions: [blocked, operationAffordance("case.decide", binding)],
  };
  render(<DataTable list="ROWS" view={{ ...view, rows: [row] }} onAction={onAction} />);
  await user.click(screen.getByRole("button", { name: "Actions for CC-55KW-SSJ4-8HMS-G1BH-73" }));
  const close = screen.getByRole("menuitem", { name: "Close the case" });
  const advice = "This item does not exist, or you do not have access to it.";
  expect(close).toHaveAttribute("aria-disabled", "true");
  expect(close).toHaveAccessibleDescription(advice);
  expect(within(close).getByText(advice)).toBeVisible();
  expect(screen.getAllByRole("menuitem")).toHaveLength(3);
  await user.click(close);
  expect(onAction).not.toHaveBeenCalled();
});

it.each([
  ["OVERDUE", "Overdue", "danger"],
  ["TODAY", "Today", "warning"],
  ["UPCOMING", "Upcoming", "info"],
] as const)(
  "presents the supplied %s due code with the date and its tone",
  (token, label, tone) => {
    const { container } = render(
      <PresentedValue
        value={{
          kind: "DATE_WITH_CODE",
          value: "2026-11-01",
          code: { kind: "CODE", vocabulary: "reminderDue", token },
        }}
        timeZone="UTC"
      />,
    );
    expect(container.querySelector("time")).toHaveAttribute("datetime", "2026-11-01");
    expect(screen.getByText(label)).toHaveAttribute("data-tone", tone);
  },
);

it("keeps the exact identifier in the link and offers breaks after separator runs", () => {
  const value = "CASE--PART/_NUMBER:17";
  const { container } = render(
    <a href={`/cases/reference/${encodeURIComponent(value)}`}>
      <IdentifierValue value={value} />
    </a>,
  );
  const link = screen.getByRole("link", { name: value });
  expect(link.textContent).toBe(value);
  expect(link).toHaveAttribute("href", `/cases/reference/${encodeURIComponent(value)}`);
  expect(
    [...container.querySelectorAll("wbr")].map((point) => point.previousSibling?.textContent),
  ).toEqual(["--", "/_", ":"]);
});

it("adds amount break points between exact digit groups", () => {
  const { container } = render(
    <PresentedValue
      value={{
        kind: "MONEY",
        amount: "123456789012345678.123",
        currency: "EUR",
        displayScale: 3,
      }}
      timeZone="UTC"
    />,
  );
  const amount = container.querySelector(".money-value");
  expect(amount?.textContent).toBe("123,456,789,012,345,678.123 EUR");
  expect(
    [...amount!.querySelectorAll("wbr")].map((point) => point.previousElementSibling?.textContent),
  ).toEqual(["123,", "456,", "789,", "012,", "345,"]);
  expect(amount?.lastElementChild?.textContent).toBe("678.123 EUR");
});

it("puts declared joins in the target cell and prefixes a joined date", () => {
  const { container } = render(
    <DataTable
      list="ROWS"
      view={{
        kind: "TABLE",
        columns: [
          {
            key: "status",
            labelId: "label.overview",
            prominence: "PRIMARY",
            isMoney: false,
            joins: null,
          },
          {
            key: "attention",
            labelId: "label.attention",
            prominence: "PRIMARY",
            isMoney: false,
            joins: "status",
          },
          {
            key: "due",
            labelId: "field.reminderDueDate.label",
            prominence: "SECONDARY",
            isMoney: false,
            joins: "status",
          },
        ],
        rows: [
          {
            key: "row",
            values: [
              { kind: "STATE", vocabulary: "headline", token: "UNDECIDED" },
              { kind: "CODES", vocabulary: "attention", tokens: ["DEADLINE_OVERDUE"] },
              { kind: "DATE", value: "2026-11-24" },
            ],
          },
        ],
      }}
    />,
  );
  expect(screen.getAllByRole("columnheader")).toHaveLength(1);
  expect(container.querySelectorAll('[data-column="status"] .chip-list > li')).toHaveLength(2);
  expect(
    container.querySelector('[data-column="status"] [data-kind="DATE"] .sr-only'),
  ).toHaveTextContent("Due date");
});

it("offers contact separator breaks and keeps the exact presented text", () => {
  const contact = `${"x".repeat(90)}@the.example.test`;
  const { container } = render(
    <PresentedValue value={{ kind: "TEXT", value: contact }} timeZone="UTC" />,
  );
  const text = container.querySelector(".plain-text-value");
  expect(text?.textContent).toBe(contact);
  expect(
    [...text!.querySelectorAll("wbr")].map((point) => point.previousSibling?.textContent),
  ).toEqual(["@", ".", "."]);
});

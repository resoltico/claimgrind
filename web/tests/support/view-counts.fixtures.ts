import type { taskChoices, HumanDocument, PresentedValue } from "@contracts/client";

import type { CaseCounts, ReminderCounts } from "../../src/features/work/WorkspaceViews";
import { workBasis } from "./inputs";

type CaseViewFixture = {
  key: string;
  view: (typeof taskChoices.caseView)[number];
  label: PresentedValue;
  count: PresentedValue;
};
type ReminderViewFixture = Omit<CaseViewFixture, "view"> & {
  view: (typeof taskChoices.reminderView)[number];
};
const cases: ReadonlyArray<CaseViewFixture> = [
  {
    key: "attention",
    view: "NEEDS_ATTENTION",
    label: { kind: "MESSAGE", messageId: "view.NEEDS_ATTENTION.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "mine",
    view: "MINE",
    label: { kind: "MESSAGE", messageId: "view.MINE.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "overdue",
    view: "OVERDUE",
    label: { kind: "MESSAGE", messageId: "view.OVERDUE.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "today",
    view: "DUE_TODAY",
    label: { kind: "MESSAGE", messageId: "view.DUE_TODAY.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "no-next",
    view: "NO_PENDING_REMINDER",
    label: { kind: "MESSAGE", messageId: "view.NO_PENDING_REMINDER.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "unassigned",
    view: "UNASSIGNED",
    label: { kind: "MESSAGE", messageId: "view.UNASSIGNED.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "undecided",
    view: "UNDECIDED",
    label: { kind: "MESSAGE", messageId: "view.UNDECIDED.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "unpaid",
    view: "DECIDED_UNPAID",
    label: { kind: "MESSAGE", messageId: "view.DECIDED_UNPAID.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "closed",
    view: "CLOSED",
    label: { kind: "MESSAGE", messageId: "view.CLOSED.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "voided",
    view: "VOIDED",
    label: { kind: "MESSAGE", messageId: "view.VOIDED.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "all",
    view: "ALL",
    label: { kind: "MESSAGE", messageId: "view.ALL.label" },
    count: { kind: "COUNT", value: 0 },
  },
];
const reminders: ReadonlyArray<ReminderViewFixture> = [
  {
    key: "pending-reminders",
    view: "PENDING",
    label: { kind: "MESSAGE", messageId: "view.PENDING.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "my-reminders",
    view: "MINE",
    label: { kind: "MESSAGE", messageId: "view.MINE.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "overdue-reminders",
    view: "OVERDUE",
    label: { kind: "MESSAGE", messageId: "view.OVERDUE.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "today-reminders",
    view: "TODAY",
    label: { kind: "MESSAGE", messageId: "view.TODAY.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "upcoming-reminders",
    view: "UPCOMING",
    label: { kind: "MESSAGE", messageId: "view.UPCOMING.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "completed-reminders",
    view: "COMPLETED",
    label: { kind: "MESSAGE", messageId: "view.COMPLETED.label" },
    count: { kind: "COUNT", value: 0 },
  },
  {
    key: "cancelled-reminders",
    view: "CANCELLED",
    label: { kind: "MESSAGE", messageId: "view.CANCELLED.label" },
    count: { kind: "COUNT", value: 0 },
  },
];
const caseViews: CaseCounts = {
  basis: workBasis,
  navigation: { kind: "COUNT", value: 0 },
  items: cases.map(({ view, label, count }) => ({ view, label, count })),
};
const reminderViews: ReminderCounts = {
  basis: workBasis,
  navigation: { kind: "COUNT", value: 0 },
  items: reminders.map(({ view, label, count }) => ({ view, label, count })),
};
export const testWorkspaceViews = {
  cases: { data: caseViews, loading: false, message: null },
  reminders: { data: reminderViews, loading: false, message: null },
};

/** Packages authored presentation cells and independent navigation handles; no DATA projection. */
export const workViewsDocument = (
  caseItems: ReadonlyArray<CaseViewFixture> = cases,
  reminderItems: ReadonlyArray<ReminderViewFixture> = reminders,
): HumanDocument => ({
  screen: {
    regions: [
      {
        role: "RESULTS",
        content: {
          kind: "TABLE",
          columns: [
            {
              key: "area",
              labelId: "label.workArea",
              prominence: "PRIMARY",
              joins: null,
              isMoney: false,
            },
            {
              key: "view",
              labelId: "label.views",
              prominence: "PRIMARY",
              joins: null,
              isMoney: false,
            },
            {
              key: "count",
              labelId: "label.total",
              prominence: "SECONDARY",
              joins: null,
              isMoney: false,
            },
          ],
          rows: [
            ...caseItems.map(({ key, view, label, count }) => ({
              key: `case:${key}`,
              values: [{ kind: "MESSAGE" as const, messageId: "label.cases" }, label, count],
              link: { endpoint: "case.list" as const, input: { limit: 20, view } },
            })),
            ...reminderItems.map(({ key, view, label, count }) => ({
              key: `reminder:${key}`,
              values: [{ kind: "MESSAGE" as const, messageId: "label.reminders" }, label, count],
              link: { endpoint: "reminder.list" as const, input: { limit: 20, view } },
            })),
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
});

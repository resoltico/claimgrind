import { randomUUID } from "node:crypto";
import type { Locator, Page } from "@playwright/test";
import type { Binding_REMINDER } from "@contracts/client";
import { operationId } from "../src/operation/operationId";
import { registration } from "../tests/support/inputs";
import { prefixedInputs } from "../tests/support/submission-inputs";
import { expect, test } from "./fixtures";
import { noHorizontalOverflow } from "./layout-support";
import { selectFormat, selectLanguage } from "./localization-support";
import { openAuthenticated } from "./session-helpers";
import { workRequest } from "./work-workflow";

const unbroken = "ZX".repeat(98);
const actions = [
  "Call claimant",
  "Request an updated repair estimate from the assigned assessor",
  "Request an updated repair estimate and supporting photographs from the assigned assessor. Check the repair scope with the claimant, record the remaining questions and arrange a follow-up call today.",
  unbroken,
] as const;

const createReminders = async (page: Page, reminders: Binding_REMINDER[]) => {
  const context = await workRequest(page, "context", {});
  if (context.outcome.kind !== "SUCCEEDED" || context.outcome.data.requester.kind !== "ACTIVE") {
    throw new Error("Expected the fixture owner's business date.");
  }
  const due = context.outcome.data.requester.businessDate;
  const marker = `REMINDER-FLOW-${randomUUID().slice(0, 8)}`;
  const inputs = prefixedInputs(
    "field:",
    registration({ incidentDate: due, receivedDate: due, incidentDescription: marker }),
    true,
  );
  for (const action of actions) {
    const opened = await workRequest(page, "operation.execute", {
      operationId: operationId(),
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs,
    });
    if (opened.outcome.kind !== "ACCEPTED" || opened.outcome.data.subject.kind !== "CASE") {
      throw new Error("Expected a case for the reminder fixture.");
    }
    const { caseReference } = opened.outcome.data.subject;
    const target = { kind: "REFERENCE", caseReference } as const;
    const reply = await workRequest(page, "operation.execute", {
      operationId: operationId(),
      task: "reminder.create",
      binding: { kind: "REMINDER", target },
      inputs: { "input:reminderAction": action, "input:reminderDueDate": due },
    });
    if (
      reply.outcome.kind !== "ACCEPTED" ||
      reply.outcome.data.subject.kind !== "REMINDER" ||
      reply.outcome.data.subject.effects.kind !== "SINGLE"
    ) {
      throw new Error("Expected an accepted reminder for the geometry fixture.");
    }
    const { reminderId, revision } = reply.outcome.data.subject.effects.reminder;
    reminders.push({ kind: "REMINDER", target, reminderId, expectedRevision: revision });
  }

  return { marker, due };
};

const readReminderGeometry = (text: Locator) =>
  text.evaluate(
    (element) => {
      const group = element.closest(".data-table-joined");
      if (group === null) {
        return null;
      }
      const time = group.querySelector("time");
      const state = group.parentElement?.querySelector('[data-kind="STATE"]') ?? null;
      if (time === null || state === null) {
        return null;
      }
      const bounds = group.getBoundingClientRect();
      const timeRect = time.getBoundingClientRect();
      const hit = document.elementFromPoint(
        timeRect.left + timeRect.width / 2,
        timeRect.top + timeRect.height / 2,
      );
      const range = document.createRange();
      range.selectNodeContents(element);
      const lines = [...range.getClientRects()].filter((rect) => rect.width > 0);
      const [firstLine] = lines;
      if (firstLine === undefined || timeRect.width * timeRect.height === 0) {
        return null;
      }
      const rtl = getComputedStyle(group).direction === "rtl";
      const inside = (rect: DOMRect) =>
        rect.left >= bounds.left - 1 && rect.right <= bounds.right + 1;
      return {
        below: bounds.top >= state.getBoundingClientRect().bottom - 1,
        paired: Math.abs(timeRect.top - firstLine.top) <= 1,
        ordered: rtl ? firstLine.left >= timeRect.right - 1 : firstLine.right <= timeRect.left + 1,
        contained: inside(timeRect) && lines.every(inside),
        dateHit: time.contains(hit),
        follows: timeRect.top >= Math.max(...lines.map(({ bottom }) => bottom)) - 1,
        lineCount: new Set(lines.map(({ top }) => Math.round(top))).size,
      };
    },
    undefined,
    { timeout: 1_000 },
  );

const measureReminder = async (text: Locator, date: Locator, label: string) => {
  let geometry: Awaited<ReturnType<typeof readReminderGeometry>> = null;
  // The private display may be masked between a locator wait and the geometry read.
  await expect(async () => {
    await date.scrollIntoViewIfNeeded({ timeout: 1_000 });
    geometry = await readReminderGeometry(text);
    expect(geometry, label).not.toBeNull();
  }).toPass({ timeout: 5_000 });
  return geometry!;
};

const assertReminderLayout = async (page: Page, marker: string, due: string) => {
  await page.goto(`/cases?view=ALL&q=${marker}`);
  for (const language of ["en", "ar"] as const) {
    if (language === "ar") {
      await selectLanguage(page, language);
      await selectFormat(page, "ar-AE");
    }
    await expect(page.locator("html")).toHaveAttribute("lang", language);
    for (const width of [375, 640, 1280, 1600]) {
      await page.setViewportSize({ width, height: 900 });
      for (const [index, action] of actions.entries()) {
        const text = page.locator(".worklist").getByText(action, { exact: true });
        await expect(text).toBeVisible();
        const date = text.locator("xpath=ancestor::td[1]").locator("time");
        await expect(date).toHaveAttribute("datetime", due);
        await expect(date).toHaveCSS("user-select", "text");
        const label = `${language} at ${width}px, ${action.length} characters`;
        const result = await measureReminder(text, date, label);
        expect.soft(result, label).toMatchObject({
          below: true,
          contained: true,
          dateHit: true,
        });
        if (action === unbroken && !result.paired) {
          expect.soft(result.follows, label).toBe(true);
        } else {
          expect.soft(result, label).toMatchObject({ paired: true, ordered: true });
        }
        if (index === 0) {
          expect.soft(result.lineCount, label).toBe(1);
        }
        if (index >= 2) {
          expect.soft(result.lineCount, label).toBeGreaterThan(1);
        }
        if (width === 640 && index === 1) {
          const box = (await date.boundingBox())!;
          const y = box.y + box.height / 2;
          await page.mouse.move(box.x + 1, y);
          await page.mouse.down();
          await page.mouse.move(box.x + box.width - 1, y, { steps: 10 });
          await page.mouse.up();
          expect(
            await date.evaluate((time) => {
              const selection = window.getSelection();
              return time.contains(selection?.anchorNode ?? null) && Boolean(selection?.toString());
            }),
            label,
          ).toBe(true);
        }
      }
      await noHorizontalOverflow(page, "cases");
    }
  }
};

test("keeps selectable reminder dates beside complete action text below the case state @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  await openAuthenticated(page);
  const reminders: Binding_REMINDER[] = [];
  try {
    const { marker, due } = await createReminders(page, reminders);
    await assertReminderLayout(page, marker, due);
  } finally {
    // The following tests share this installation's ordinary pending reminders.
    for (const binding of reminders) {
      const reply = await workRequest(page, "operation.execute", {
        operationId: operationId(),
        task: "reminder.cancel",
        binding,
        inputs: {},
      });
      expect.soft(reply.outcome.kind, "Cancel the geometry fixture reminder").toBe("ACCEPTED");
    }
  }
});

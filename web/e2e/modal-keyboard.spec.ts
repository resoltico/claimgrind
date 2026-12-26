import { randomUUID } from "node:crypto";
import { expect, test } from "./fixtures";
import { reviewDraft, startOpen } from "./case-workflow";
import { expectAccessible, openAuthenticated } from "./session-helpers";

test("contains keyboard focus and preserves the reviewed draft through guarded Escape and return to editing @engine", async ({
  page,
}) => {
  await openAuthenticated(page);
  const open = page.getByRole("link", { name: "Open a case", exact: true });
  await open.focus();
  await page.keyboard.press("Enter");
  const initial = page.getByRole("dialog", { name: "Open a case", exact: true });
  await expect(initial.getByRole("heading", { name: "Open a case", exact: true })).toBeVisible();
  await initial.getByRole("button", { name: "Close", exact: true }).first().focus();
  await page.keyboard.press("Enter");
  await expect(initial).toHaveCount(0);
  await expect(open).toBeFocused();
  const reference = `KEYBOARD-${randomUUID().slice(0, 8)}`;
  const executions: string[] = [];
  page.on("request", (request) => {
    if (new URL(request.url()).pathname === "/api/operation.execute") {
      executions.push(request.postData() ?? "");
    }
  });
  await startOpen(page, reference);
  const identity = await reviewDraft(page);
  const review = page.getByRole("dialog", { name: "Open a case", exact: true });
  await expectAccessible(page);
  const consent = review.locator("button[data-confirm-operation]");
  await expect(consent).toBeEnabled();
  await expect(review.getByRole("checkbox")).toHaveCount(0);
  await consent.focus();
  for (const key of ["Tab", "Shift+Tab"] as const) {
    for (let index = 0; index < 4; index += 1) {
      await page.keyboard.press(key);
      expect(await review.evaluate((element) => element.contains(document.activeElement))).toBe(
        true,
      );
    }
  }
  await page.keyboard.press("Escape");
  const guard = page.getByRole("dialog");
  await expect(guard).toContainText("Discard this draft and leave the editor?");
  await expect(guard).toHaveAccessibleDescription("Discard this draft and leave the editor?");
  await expect(guard.getByRole("button", { name: "Keep editing", exact: true })).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(review).toBeVisible();
  await expect(review.locator(".screen-details")).toContainText(identity.operationId);
  await review.getByRole("button", { name: "Return to editing", exact: true }).focus();
  await page.keyboard.press("Enter");
  await expect(review.getByRole("button", { name: "Review changes", exact: true })).toBeFocused();
  await expect(review.locator('[data-field-name="incidentDescription"]')).toHaveValue(reference);
  expect(executions).toEqual([]);
});

test("a keyboard review resets the short dialog scroll owner before focusing its heading @engine", async ({
  page,
}) => {
  await page.setViewportSize({ width: 320, height: 450 });
  await openAuthenticated(page);
  const narrative = "A synthetic incident report for keyboard review.\n".repeat(10).trim();
  await startOpen(page, narrative);
  const dialog = page.getByRole("dialog", { name: "Open a case", exact: true });
  const preview = dialog.getByRole("button", { name: "Review changes", exact: true });
  await preview.focus();
  await expect(preview).toBeInViewport();
  expect(await dialog.locator("..").evaluate((surface) => surface.scrollTop)).toBeGreaterThan(0);
  await page.keyboard.press("Enter");
  const heading = dialog.getByRole("heading", { name: "Open a case", exact: true });
  await expect(heading).toBeFocused();
  await expect(heading).toBeInViewport();
  await expect(dialog.getByText("Assigned when the case is opened.")).toBeInViewport();
  await dialog.getByRole("button", { name: "Return to editing", exact: true }).click();
  await expect(preview).toBeFocused();
  await expect(preview).toBeInViewport();
  await expect(dialog.locator('[data-field-name="incidentDescription"]')).toHaveValue(narrative);
});

test("the mounted work dialog keeps a single scroll surface through live resize @engine", async ({
  page,
}) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await openAuthenticated(page);
  await startOpen(page, "Keyboard focus through a viewport resize");
  const dialog = page.getByRole("dialog", { name: "Open a case", exact: true });
  const field = dialog.locator('[data-field-name="incidentDescription"]');
  await field.focus();
  const surface = await dialog.locator("..").elementHandle();
  for (const viewport of [
    { width: 320, height: 450 },
    { width: 1280, height: 900 },
  ]) {
    await page.setViewportSize(viewport);
    await expect(field).toBeFocused();
    await expect(field).toBeInViewport();
    const owner = await dialog.evaluate((element) => ({
      outer: getComputedStyle(element.closest(".work-dialog")!).overflowY,
      inner: getComputedStyle(element.querySelector(".ui-dialog-body")!).overflowY,
    }));
    expect(owner).toEqual({ outer: "auto", inner: "visible" });
    expect(await surface?.evaluate((element) => element.contains(document.activeElement))).toBe(
      true,
    );
  }
  await surface?.dispose();
});

test("an opened dialog rests on its title and gives focus back to the control that opened it @engine", async ({
  page,
}) => {
  await openAuthenticated(page);
  const open = page.getByRole("link", { name: "Open a case", exact: true });
  await open.focus();
  await page.keyboard.press("Enter");
  const dialog = page.getByRole("dialog", { name: "Open a case", exact: true });
  const title = dialog.getByRole("heading", { name: "Open a case", exact: true });
  await expect(title).toBeFocused();
  // Reached by keyboard, so where focus rests is visible.
  expect(await title.evaluate((node) => getComputedStyle(node).outlineStyle)).not.toBe("none");
  await page.keyboard.press("Tab");
  // The title is not a tab stop; the first control after it is.
  expect(
    await dialog.evaluate(
      (node) =>
        node.contains(document.activeElement) &&
        document.activeElement?.matches("button, input, textarea, [tabindex='0']"),
    ),
  ).toBe(true);
  await page.keyboard.press("Shift+Tab");
  await expect(title).not.toBeFocused();

  // The calendar inside it is a dialog of its own and rests on a day.
  const field = dialog.locator('[data-field-name="incidentDate"]');
  const trigger = field.locator("..").locator("button[aria-label]").last();
  await trigger.focus();
  await page.keyboard.press("Enter");
  const calendar = page.locator(".calendar-popover");
  await expect(calendar.locator('[role="gridcell"] :focus')).toHaveCount(1);
  await page.keyboard.press("Escape");
  await expect(calendar).toHaveCount(0);
  await expect(trigger).toBeFocused();
});

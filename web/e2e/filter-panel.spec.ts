import type { Page } from "@playwright/test";
import { expect, test } from "./fixtures";
import { openAuthenticated } from "./session-helpers";

/** Holds every answer that brings a list's views, so that a panel can be opened before them. */
const holdViews = async (page: Page, list: "case.list" | "reminder.list") => {
  const permit = Promise.withResolvers<void>();
  const asked = Promise.withResolvers<void>();
  for (const endpoint of ["work.views", list]) {
    await page.route(`**/api/${endpoint}`, async (route) => {
      if (endpoint === list) {
        asked.resolve();
      }
      await permit.promise;
      await route.continue();
    });
  }
  return {
    asked: asked.promise,
    release: async () => {
      const answered = page.waitForResponse(`**/api/${list}`);
      permit.resolve();
      expect((await answered).ok()).toBe(true);
    },
  };
};

test("the filter panel of the case list stays open when the views arrive @engine", async ({
  page,
}) => {
  await openAuthenticated(page);
  const views = await holdViews(page, "case.list");
  await page.goto("/cases?view=ALL");
  await views.asked;
  await expect(page.getByRole("tab")).toHaveCount(0);
  await page.locator('.worklist-filter-controls button[aria-haspopup="dialog"]').click();
  const panel = page.getByRole("dialog");
  const choice = panel.getByRole("checkbox").first();
  await choice.focus();
  await page.keyboard.press("Space");
  await expect(choice).toBeChecked();
  const opened = await panel.elementHandle();

  await views.release();
  await expect(page.getByRole("tab", { includeHidden: true }).first()).toBeAttached();
  expect(await opened.evaluate((element) => element.isConnected)).toBe(true);
  await expect(choice).toBeChecked();
  await expect(choice).toBeFocused();
});

test("the filter panel of the reminder list stays open when the views arrive @engine", async ({
  page,
}) => {
  await page.setViewportSize({ width: 320, height: 900 });
  await openAuthenticated(page);
  const views = await holdViews(page, "reminder.list");
  await page.goto("/reminders?view=PENDING");
  await views.asked;
  await expect(page.getByRole("tab")).toHaveCount(0);
  await page.locator(".worklist-toolbar").getByRole("button").last().click();
  const panel = page.getByRole("dialog");
  await expect(panel).toBeVisible();
  const opened = await panel.elementHandle();

  await views.release();
  await expect(page.getByRole("tab", { includeHidden: true }).first()).toBeAttached();
  expect(await opened.evaluate((element) => element.isConnected)).toBe(true);
  await expect(panel).toBeVisible();
});

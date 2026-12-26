import { randomUUID } from "node:crypto";
import { openCase, startAct } from "./case-workflow";
import { expect, test, type Page } from "./fixtures";
import { openAuthenticated } from "./session-helpers";

const connection = async (page: Page, online: boolean) => {
  await page.context().setOffline(!online);
  await page.evaluate(
    (name) => {
      window.dispatchEvent(new Event(name));
    },
    online ? "online" : "offline",
  );
};

test("a masked editor keeps the draft, hides prefilled values and undo does not bring them back @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  const fact = `PRIVATE-PREFILLED-${randomUUID().slice(0, 8)}`;
  await openAuthenticated(page);
  await openCase(page, fact);
  await startAct(page, "case.amendRegistration", "en");
  const dialog = page.getByRole("dialog");
  const prefilled = dialog.locator('[name="field:incidentDescription"]');
  const typed = dialog.locator('[name="field:policyNumber"]');
  await expect(prefilled).toHaveValue(fact);
  const element = await prefilled.elementHandle();
  await typed.fill("");
  await typed.pressSequentially("my own words");
  await prefilled.focus();

  try {
    await connection(page, false);
    await expect(prefilled).toHaveValue("");
    await expect(prefilled).toBeFocused();
    const undo = await page.evaluate(() =>
      navigator.platform.startsWith("Mac") ? "Meta" : "Control",
    );
    for (const field of [prefilled, typed]) {
      await field.focus();
      for (let count = 0; count < 5; count += 1) {
        await page.keyboard.press(`${undo}+z`);
        // oxlint-disable-next-line typescript/no-deprecated -- The menu's Undo has no other call.
        await page.evaluate(() => document.execCommand("undo"));
      }
      expect(await prefilled.inputValue()).toBe("");
      await expect(page.locator("body")).not.toContainText(fact);
      expect(
        await page.evaluate(
          (marker) =>
            [...document.querySelectorAll("input, textarea")].filter((control) =>
              (control as HTMLInputElement).value.includes(marker),
            ).length,
          fact,
        ),
      ).toBe(0);
      expect(await page.locator("body").ariaSnapshot()).not.toContain(fact);
    }
  } finally {
    await connection(page, true);
  }
  await expect(prefilled).toHaveValue(fact);
  expect(await element.evaluate((node) => node.isConnected)).toBe(true);
});

test("an editor keeps its scroll position through a mask @engine", async ({ page }) => {
  test.setTimeout(90_000);
  await page.setViewportSize({ width: 640, height: 420 });
  await openAuthenticated(page);
  await openCase(page, `SCROLLED-${randomUUID().slice(0, 8)}`);
  await startAct(page, "case.amendRegistration", "en");
  const dialog = page.locator(".ui-dialog", { has: page.getByRole("dialog") });
  const position = () => dialog.evaluate((node) => node.scrollTop);
  const field = page.getByRole("dialog").locator('[name="field:incidentDescription"]');
  await expect(field).not.toHaveValue("");
  const chosen = await dialog.evaluate(async (node) => {
    node.scrollTop = Math.floor((node.scrollHeight - node.clientHeight) / 2);
    // The browser reports a scroll with its next frame.
    await new Promise<void>((resolve) => {
      requestAnimationFrame(() => {
        requestAnimationFrame(() => {
          resolve();
        });
      });
    });
    return node.scrollTop;
  });
  expect(chosen).toBeGreaterThan(20);
  try {
    await connection(page, false);
    await expect(field).toHaveValue("");
    // Without its facts the form would be shorter, which must not move what the person looks at.
    expect(await position()).toBe(chosen);
  } finally {
    await connection(page, true);
  }
  await expect(field).not.toHaveValue("");
  await expect.poll(position).toBe(chosen);
});

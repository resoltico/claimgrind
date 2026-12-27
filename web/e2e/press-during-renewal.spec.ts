import { openCase } from "./case-workflow";
import { expect, test } from "./fixtures";
import { openAuthenticated } from "./session-helpers";
import { workRequest } from "./work-workflow";
import { operationId } from "../src/operation/operationId";

test("a click on a list's button counts although the list renews itself during the press @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  await openAuthenticated(page);
  for (const name of ["first", "second", "third", "fourth"]) {
    const opened = await workRequest(page, "operation.execute", {
      operationId: operationId(),
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: { "field:incidentDescription": `PRESSED-${name}` },
    });
    expect(opened.outcome.kind).toBe("ACCEPTED");
  }
  // The page shows one case. When it renews itself, a second one moves the buttons down.
  let renewing = false;
  const asked = Promise.withResolvers<void>();
  const pressed = Promise.withResolvers<void>();
  await page.route("**/api/case.list", async (route) => {
    const body = route.request().postDataJSON() as { limit: number };
    const renews = renewing && !("cursor" in body);
    if (renews) {
      asked.resolve();
      await pressed.promise;
    }
    await route.continue({ postData: JSON.stringify({ ...body, limit: renews ? 2 : 1 }) });
  });
  await page.goto("/cases?view=ALL");
  const next = page.getByRole("button", { name: "Next page", exact: true });
  const rows = page.locator("main tbody tr");
  await expect(next).toBeEnabled();
  await expect(rows).toHaveCount(1);
  await next.scrollIntoViewIfNeeded();
  const before = (await next.boundingBox())!;

  renewing = true;
  // As when the person comes back to this window, which asks for its answers again.
  await page.evaluate(() => {
    window.dispatchEvent(new Event("focus"));
  });
  await asked.promise;
  await page.mouse.move(before.x + before.width / 2, before.y + before.height / 2);
  await page.mouse.down();
  const renewed = page.waitForResponse("**/api/case.list");
  pressed.resolve();
  await (await renewed).finished();
  await page.waitForTimeout(300);
  await expect(rows).toHaveCount(1);
  expect(await next.boundingBox()).toEqual(before);
  await page.mouse.up();
  await expect(page.getByText("Page 2", { exact: true })).toBeVisible();
});

test("an open list of people stays open while it is renewed and closes when it is not @engine", async ({
  page,
}) => {
  test.setTimeout(120_000);
  await openAuthenticated(page);
  await openCase(page, "OPEN-LIST");
  await page.goto("/cases?view=ALL");
  const row = page.locator("main tbody tr").first();
  await row.getByRole("button", { name: /^Actions for/u }).click();
  await page.getByRole("menuitem", { name: "Reassign", exact: true }).click();
  let renewals = 0;
  page.on("response", (response) => {
    if (response.ok() && new URL(response.url()).pathname === "/api/case.assignees") {
      renewals += 1;
    }
  });
  const picker = page.locator(".lookup-input").getByRole("combobox");
  await picker.click();
  await picker.press("ArrowDown");
  const people = page.getByRole("listbox");
  await expect(people).toBeVisible();
  const opened = await people.elementHandle();
  const before = renewals;
  await expect.poll(() => renewals, { timeout: 40_000 }).toBeGreaterThanOrEqual(before + 2);
  // The same list, not one that closed and opened again.
  expect(await opened?.evaluate((node) => node.isConnected)).toBe(true);
  await expect(people).toBeVisible();

  await page.route("**/api/**", (route) => route.abort());
  await expect(people).toBeHidden({ timeout: 20_000 });
});

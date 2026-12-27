import { randomUUID } from "node:crypto";
import { consumerContractIdentity } from "@contracts/client";
import type { BrowserContext, Locator } from "@playwright/test";
import { signInToApprove } from "./approvals";
import { syntheticPdf, redPage } from "./attachment-pdf-fixtures";
import { chooseAttachmentAction, uploadAttachment } from "./attachment-workflow";
import { openCase } from "./case-workflow";
import { expect, test, type Page } from "./fixtures";
import { accountAct, registerAccount } from "./people-setup";
import { login } from "./session-helpers";

// The server ends a session two minutes after the person's last input and five minutes after the
// sign-in (tests/ClaimGrind.AcceptanceTests/BrowserTests.fs). It then tells of the end 40 seconds
// before, and once more 20 seconds before.
const idle = 120_000;
const signInLimit = 300_000;
const notice = 40_000;
/** A page may learn of the end a little late, and its last statement may be a little old. */
const tolerance = 15_000;

test.use({ storageState: { cookies: [], origins: [] } });
test.beforeEach(() => {
  test.setTimeout(signInLimit + 90_000);
});

const draft = "Typed before the session ended";
const ended = (page: Page) => page.getByRole("heading", { name: "Your session ended" });
const note = (page: Page) => page.getByRole("textbox", { name: "Note", exact: true });
const told = (page: Page) => page.locator(".session-end-notice").getByRole("status");
const stay = (page: Page) => page.getByRole("button", { name: "Stay signed in", exact: true });

const signedIn = async (context: BrowserContext, page: Page): Promise<boolean> => {
  const reply = await context.request.get(new URL("/api/session", page.url()).href, {
    headers: { "ClaimGrind-Contract": consumerContractIdentity },
  });
  const { outcome } = (await reply.json()) as { outcome: { data: { authenticated: boolean } } };
  return outcome.data.authenticated;
};

let started = false;
/**
 * The workers begin together, and the server admits only so many requests of one person at a time.
 * So they open their first pages one after another.
 */
const takeTurn = async (page: Page) => {
  if (!started) {
    started = true;
    await page.waitForTimeout(test.info().parallelIndex * 5_000);
  }
};

const ownSession = async (page: Page) => {
  await takeTurn(page);
  await page.goto("/", { waitUntil: "commit" });
  await login(page);
  const since = Date.now();
  await openCase(page, `LIMIT-${randomUUID().slice(0, 8)}`);
  return since;
};

const clock = () => {
  const since = Date.now();
  return () => Date.now() - since;
};

/** Repeats `act` until `duration` has passed, in a session that goes on meanwhile. */
const during = async (page: Page, duration: number, act: () => Promise<unknown>) => {
  const elapsed = clock();
  while (elapsed() < duration) {
    await expect(ended(page)).toHaveCount(0);
    await act();
    await page.waitForTimeout(5_000);
  }
};

const expectOpen = async (page: Page) => {
  await expect(ended(page)).toHaveCount(0);
  expect(await signedIn(page.context(), page)).toBe(true);
};

/** Everything a script or assistive technology could read in the page. */
const contents = (page: Page) =>
  page.evaluate(() =>
    [
      document.documentElement.outerHTML,
      ...Array.from(document.querySelectorAll("input, textarea"), (field) =>
        field instanceof HTMLInputElement || field instanceof HTMLTextAreaElement
          ? field.value
          : "",
      ),
    ].join("\n"),
  );

const expectHidden = async (page: Page) => {
  await expect(ended(page)).toBeVisible();
  expect(await contents(page)).not.toContain(draft);
  await expect(page.getByText("The text that you typed is kept in this tab.")).toBeVisible();
};

/** Signs in through the ended page's own link and comes back to that page. */
const signInAgain = async (page: Page, username?: string) => {
  const link = page.getByRole("link", { name: "Sign in", exact: true });
  const [fresh] = await Promise.all([page.context().waitForEvent("page"), link.click()]);
  await login(fresh, null, "Sign in", username);
  await fresh.close();
  await page.bringToFront();
  await page.evaluate(() => {
    window.dispatchEvent(new Event("focus"));
  });
  await expect(ended(page)).toHaveCount(0);
};

test("an untouched page tells of its end, hides the text, and shows it after a new sign-in @engine", async ({
  page,
}) => {
  await ownSession(page);
  await note(page).fill("");
  await note(page).pressSequentially(draft);
  const elapsed = clock();
  await expect(told(page)).toHaveText(
    /^You will be signed out at .+, because nobody has done anything here for a while\.$/u,
    { timeout: idle },
  );
  expect(Math.abs(elapsed() - (idle - notice))).toBeLessThan(tolerance);
  await expect(stay(page)).toBeVisible();
  await expect(note(page)).toBeFocused();
  await expect(told(page)).toHaveText("You will be signed out in less than 30 seconds.", {
    timeout: notice,
  });
  await expect(ended(page)).toBeVisible({ timeout: notice });
  expect(Math.abs(elapsed() - idle)).toBeLessThan(tolerance);
  expect(await signedIn(page.context(), page)).toBe(false);
  await expect(stay(page)).toHaveCount(0);
  await expectHidden(page);
  await signInAgain(page);
  await expect(note(page)).toHaveValue(draft);
});

test("neither a script nor the pointer's movement keeps a session @engine", async ({ page }) => {
  await ownSession(page);
  await note(page).click();
  const elapsed = clock();
  let step = 0;
  while (elapsed() < idle + tolerance && (await ended(page).count()) === 0) {
    step += 1;
    await page.mouse.move(200 + (step % 2) * 50, 200);
    await page.evaluate(
      (offset) => {
        window.scrollTo(0, offset);
        const field = document.querySelector("textarea");
        field?.focus();
        field?.click();
        field?.dispatchEvent(new KeyboardEvent("keydown", { key: "a", bubbles: true }));
        window.dispatchEvent(new Event("focus"));
      },
      (step % 2) * 100,
    );
    await page.waitForTimeout(3_000);
  }
  await expect(ended(page)).toBeVisible();
  expect(Math.abs(elapsed() - idle)).toBeLessThan(tolerance);
  expect(await signedIn(page.context(), page)).toBe(false);
});

test("typing alone keeps a session @engine", async ({ page }) => {
  await ownSession(page);
  await note(page).click();
  await during(page, idle + 40_000, () => page.keyboard.type("a"));
  await expectOpen(page);
  await expect(note(page)).toHaveValue(/^a{20,}$/u);
});

test("clicking keeps a session @engine", async ({ page }) => {
  await ownSession(page);
  const heading = page.getByRole("heading", { level: 1 });
  await during(page, idle + 40_000, () => heading.click());
  await expectOpen(page);
});

test("clicking on an attachment preview keeps a session @engine", async ({ page }) => {
  await ownSession(page);
  const panel = page.getByRole("region", { name: "Attachments", exact: true });
  const name = "limits.pdf";
  const { row } = await uploadAttachment(
    page,
    panel,
    name,
    name,
    "application/pdf",
    syntheticPdf([redPage]),
  );
  await chooseAttachmentAction(row, "Try preview");
  const frame = row.locator('iframe[title="Try preview"]');
  await expect(row.frameLocator('iframe[title="Try preview"]').locator("canvas")).toBeVisible();
  // The page would hear nothing of input that its frame took. The frame takes none.
  await during(page, idle + 40_000, async () => {
    await frame.scrollIntoViewIfNeeded();
    const place = (await frame.boundingBox())!;
    await page.mouse.click(place.x + 40, place.y + 40);
  });
  await expectOpen(page);
});

test("a page in use keeps the session of the other pages without a lasting notice @engine", async ({
  page,
}) => {
  await ownSession(page);
  const other = await page.context().newPage();
  await other.goto("/cases");
  // Its own last input grows old, and that must not count against the session.
  await other.getByRole("heading", { name: "Cases", exact: true, level: 1 }).click();
  await page.bringToFront();
  let shown = 0;
  await during(page, idle + 40_000, async () => {
    await page.getByRole("heading", { level: 1 }).click();
    shown = (await stay(other).count()) === 0 ? 0 : shown + 1;
    expect(shown).toBeLessThan(4);
  });
  await expectOpen(page);
  await expectOpen(other);
});

test("the notice's button keeps the session, also over an open dialog @engine", async ({
  page,
}) => {
  await ownSession(page);
  const panel = page.getByRole("region", { name: "Attachments", exact: true });
  await panel
    .locator('input[type="file"]')
    .setInputFiles({ name: "open.txt", mimeType: "text/plain", buffer: Buffer.from("open") });
  const dialog = page.getByRole("dialog");
  await expect(dialog).toBeVisible();
  const elapsed = clock();
  await expect(stay(page)).toBeVisible({ timeout: idle });
  await stay(page).click();
  await expect(told(page)).toHaveText("");
  await expect(stay(page)).toHaveCount(0);
  await expect(dialog).toBeVisible();
  await page.waitForTimeout(idle + 10_000 - elapsed());
  await expect(dialog).toBeVisible();
  await expectOpen(page);
});

test("the end of the sign-in is told without a button that could not help @engine", async ({
  page,
}) => {
  const since = await ownSession(page);
  await note(page).fill(draft);
  const heading = page.getByRole("heading", { level: 1 });
  await during(page, since + signInLimit - notice - tolerance - Date.now(), () => heading.click());
  await expect(told(page)).toHaveText(
    /^Your session ends at .+\. You must then sign in again\. Text that you typed stays in this tab\.$/u,
    { timeout: 2 * tolerance },
  );
  await expect(stay(page)).toHaveCount(0);
  await heading.click();
  await expect(told(page)).toHaveText(/^Your session ends in less than 30 seconds\./u, {
    timeout: notice,
  });
  await expect(ended(page)).toBeVisible({ timeout: notice });
  expect(Math.abs(Date.now() - since - signInLimit)).toBeLessThan(tolerance);
  await expectHidden(page);
});

test("a page without a connection hides the text at the end that it knew @engine", async ({
  page,
}) => {
  await ownSession(page);
  await note(page).fill("");
  await note(page).pressSequentially(draft);
  const elapsed = clock();
  // The next answer states the end that follows the typing.
  await page.waitForResponse((response) => new URL(response.url()).pathname === "/api/context");
  await page.context().setOffline(true);
  await page.waitForTimeout(idle / 2 - elapsed());
  // A lost connection alone changes nothing.
  await expect(ended(page)).toHaveCount(0);
  expect(await contents(page)).toContain(draft);
  await expect.poll(() => contents(page), { timeout: idle / 2 + tolerance }).not.toContain(draft);
  expect(Math.abs(elapsed() - idle)).toBeLessThan(tolerance);
  await page.context().setOffline(false);
  await expectHidden(page);
  await signInAgain(page);
  await expect(note(page)).toHaveValue(draft);
});

test("an approval in its own window counts as the person's input @engine", async ({ page }) => {
  await ownSession(page);
  const account = await registerAccount(page);
  await page.goto(`/people/${account.actorId}`);
  const form = await accountAct(page, "Update profile");
  await form.getByRole("textbox", { name: "Contact details", exact: true }).fill("a@example.test");
  await form.getByRole("button", { name: "Review changes", exact: true }).click();
  const confirm: Locator = form.locator("button[data-confirm-operation]");
  await expect(confirm).toBeEnabled();
  const opening = page.waitForEvent("popup");
  await confirm.click();
  const elapsed = clock();
  const window = await opening;
  const closed = window.waitForEvent("close");
  await window.locator('input[name="password"]').waitFor();
  await page.waitForTimeout(idle - 25_000 - elapsed());
  await signInToApprove(window);
  await closed;
  await expect(form).toHaveCount(0);
  expect(elapsed()).toBeLessThan(idle);
  await page.waitForTimeout(idle + 30_000 - elapsed());
  await expectOpen(page);
  await expect(page.locator("body")).toContainText("a@example.test");
});

test("another person who signs in never sees the text @engine", async ({ page }) => {
  await ownSession(page);
  await note(page).fill(draft);
  await expect(note(page)).toHaveValue(draft);
  // Ends the session here and at the provider, which would otherwise hold on to the first person.
  await page.context().clearCookies();
  await expect(ended(page)).toBeVisible({ timeout: 60_000 });
  await expectHidden(page);
  await signInAgain(page, "synthetic-steward");
  await expect(page.locator(".workspace-shell")).toBeVisible();
  // Longer than the page waits before it shows text that no form took back.
  for (let second = 0; second < 5; second += 1) {
    expect(await contents(page)).not.toContain(draft);
    await page.waitForTimeout(1_000);
  }
});

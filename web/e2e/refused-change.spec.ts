import { randomUUID } from "node:crypto";
import type { Page } from "@playwright/test";
import { openCase } from "./case-workflow";
import { expect, test } from "./fixtures";
import { login } from "./session-helpers";

test.use({ storageState: { cookies: [], origins: [] } });

const draft = "Typed before the refusal";
const refusal = (status: number, code: string) => ({
  status,
  json: { hostFailure: { code, phase: "NOT_STARTED" } },
});
const sessionRejected = refusal(401, "SESSION_REJECTED");

const openNote = async (page: Page) => {
  await page.goto("/", { waitUntil: "commit" });
  await login(page);
  await openCase(page, `REFUSED-${randomUUID().slice(0, 8)}`);
  const note = page.getByRole("textbox", { name: "Note", exact: true });
  await note.fill(draft);
  return {
    note,
    add: page.getByRole("button", { name: "Add note", exact: true }),
    ended: page.getByRole("heading", { name: "Your session ended" }),
  };
};
const lookAgain = (page: Page) => page.evaluate(() => window.dispatchEvent(new Event("focus")));

/** Holds the first request to this path that carries the text, and then answers it as told. */
const holdNote = async (page: Page, path: string) => {
  const sent = Promise.withResolvers<void>();
  const release = Promise.withResolvers<void>();
  const refusing = { reads: false };
  await page.route("**/api/**", async (route) => {
    const request = route.request();
    if (new URL(request.url()).pathname === path && (request.postData() ?? "").includes(draft)) {
      sent.resolve();
      await release.promise;
      await route.fulfill(sessionRejected);
    } else if (refusing.reads && request.method() === "POST") {
      await route.fulfill(sessionRejected);
    } else {
      await route.fallback();
    }
  });
  return { sent: sent.promise, release: release.resolve, refusing };
};

for (const { sending, first } of [
  { sending: "execute", first: "change" },
  { sending: "execute", first: "read" },
  { sending: "preview", first: "read" },
] as const) {
  test(`a note refused at its ${sending} returns to its form when the page learns of the ${first} first @engine`, async ({
    page,
  }) => {
    test.setTimeout(120_000);
    const { note, add, ended } = await openNote(page);
    const path = `/api/operation.${sending}`;
    const { sent, release, refusing } = await holdNote(page, path);
    await add.click();
    await sent;
    if (first === "read") {
      refusing.reads = true;
      await lookAgain(page);
      await expect(ended).toBeVisible({ timeout: 30_000 });
      refusing.reads = false;
      // Leaving the page cancels a preview, which records nothing. A sent change is still answered.
      const answered = sending === "execute" ? page.waitForResponse(`**${path}`) : null;
      release();
      await (await answered)?.finished();
    } else {
      release();
      await expect(ended).toBeVisible();
    }
    await lookAgain(page);
    await expect(ended).toHaveCount(0);
    await expect(note).toHaveValue(draft);
  });
}

test("a note refused twice while the page asks about its session returns to its form @engine", async ({
  page,
}) => {
  test.setTimeout(120_000);
  const { note, add, ended } = await openNote(page);
  const answer = Promise.withResolvers<void>();
  let refused = 0;
  await page.route("**/api/**", async (route) => {
    const request = route.request();
    if ((request.postData() ?? "").includes(draft)) {
      refused += 1;
      await route.fulfill(refusal(403, "ANTIFORGERY_REJECTED"));
    } else if (new URL(request.url()).pathname === "/api/session" && refused === 1) {
      // The server says that the browser's session is gone, but only after the second refusal.
      const response = await route.fetch();
      const reply = (await response.json()) as { outcome: { data: object } };
      Object.assign(reply.outcome.data, { authenticated: false, sessionName: null });
      await answer.promise;
      await route.fulfill({ response, json: reply });
    } else {
      await route.fallback();
    }
  });
  await add.click();
  await expect.poll(() => refused).toBe(1);
  const form = page.getByRole("dialog", { name: "Add note" });
  await expect(form.getByRole("alert")).toBeVisible();
  // The refusal takes what the server filled in off the form, but not the person's own words.
  await expect(form.getByRole("textbox", { name: "Note" })).toHaveValue(draft);
  await form.getByRole("button", { name: "Review changes" }).click();
  await expect.poll(() => refused).toBe(2);
  answer.resolve();
  await expect(ended).toBeVisible();
  await lookAgain(page);
  await expect(ended).toHaveCount(0);
  await expect(note).toHaveValue(draft);
  // Text that no form took back would appear above the page after two seconds.
  await page.waitForTimeout(3_000);
  await expect(page.getByText(draft)).toHaveCount(1);
});

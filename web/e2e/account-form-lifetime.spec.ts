import { randomUUID } from "node:crypto";
import type { RequestByEndpoint, ResponseFor } from "@contracts/client";
import { expect, test, type Page } from "./fixtures";
import { reviewedPeopleBinding } from "./people-revision";
import { applyPeople, selectedActor, syntheticPrincipals } from "./people-setup";
import { authenticateSteward, openAuthenticated } from "./session-helpers";
import { operationId } from "../src/operation/operationId";

const issuer = "https://synthetic-issuer.example/";
const register = async (page: Page) => {
  const name = `Account ${randomUUID().slice(0, 8)}`;
  await applyPeople(page, {
    operationId: operationId(),
    task: "people.register",
    binding: { kind: "PEOPLE", expectedRevision: 0 },
    inputs: {
      "input:principal.kind": "HUMAN",
      "input:principal.issuer": issuer,
      "input:principal.subject": name,
      "input:profile.displayName": name,
      "input:profile.contact": "before@example.test",
    },
  });
  return { name, actorId: await selectedActor(page, { kind: "HUMAN", issuer, subject: name }) };
};
/** Changes the address within the open app, as following a link does. */
const goWithin = async (page: Page, path: string) => {
  await page.evaluate((address) => {
    history.pushState(history.state, "", address);
    window.dispatchEvent(new PopStateEvent("popstate", { state: history.state as unknown }));
  }, path);
};
type Command = { endpoint: string; body: RequestByEndpoint["operation.preview"] };
const commands = (page: Page) => {
  const sent: Command[] = [];
  page.on("request", (request) => {
    const endpoint = new URL(request.url()).pathname.replace("/api/", "");
    if (endpoint === "operation.preview" || endpoint === "operation.execute") {
      sent.push({
        endpoint,
        body: request.postDataJSON() as RequestByEndpoint["operation.preview"],
      });
    }
  });
  return sent;
};
const confirm = async (page: Page) => {
  const recorded = page.waitForResponse(
    (reply) => new URL(reply.url()).pathname === "/api/operation.execute",
  );
  await page.locator("button[data-confirm-operation]").click();
  const reply = (await (await recorded).json()) as ResponseFor<"operation.execute", "HUMAN">;
  return reply.outcome.kind;
};
const act = async (page: Page, name: string) => {
  await page.locator(".actor-actions").getByRole("button", { name, exact: true }).click();
  return page.getByRole("dialog", { name, exact: true });
};

test("an account's form names the account from its first step and goes on from the list @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  await openAuthenticated(page);
  const account = await register(page);
  const sent = commands(page);
  await page.goto(`/people/${account.actorId}`);
  const actions = page.locator(".actor-actions").getByRole("button");
  await expect(actions.filter({ hasText: "Grant role" })).toBeVisible();
  const labels = (await actions.allTextContents()).filter((label) =>
    /^(?:Grant role|Revoke role|Disable account|Update profile|Change sign-in identity|Erase profile)$/u.test(
      label,
    ),
  );
  expect(labels).toEqual(expect.arrayContaining(["Grant role", "Disable account"]));
  for (const label of labels) {
    const form = await act(page, label);
    await expect(form.locator(".ui-dialog-header")).toContainText(account.name);
    await form.getByRole("button", { name: "Close", exact: true }).first().click();
    await expect(form).toHaveCount(0);
  }

  const form = await act(page, "Grant role");
  await form.locator('input[type="radio"][value="CASE_READER"]').check();
  await goWithin(page, "/people");
  await expect(form).toHaveCount(0);
  await page.getByRole("button", { name: "Continue current request", exact: true }).click();
  await expect(page).toHaveURL(new RegExp(`/people/${account.actorId}$`, "u"));
  await expect(form.locator(".ui-dialog-header")).toContainText(account.name);
  await expect(form.locator('input[type="radio"][value="CASE_READER"]')).toBeChecked();
  await form.locator('input[type="radio"][value="INSTALLATION"]').check();
  expect(sent).toEqual([]);
  await form.getByRole("button", { name: "Review changes", exact: true }).click();
  await expect(form.locator("button[data-confirm-operation]")).toBeVisible();
  await expect(form).toContainText(account.name);
  expect(sent).toHaveLength(1);
  expect(sent[0]!.body).toMatchObject({
    task: "people.grant",
    binding: { actorId: account.actorId },
  });
});

test("an account's form goes on after a refusal only with a current control for that account @engine", async ({
  page: owner,
  browser,
  baseURL,
}) => {
  test.setTimeout(180_000);
  if (baseURL === undefined) {
    throw Error("Expected the published workspace origin.");
  }
  await openAuthenticated(owner);
  const account = await register(owner);
  const inventory = await syntheticPrincipals();
  const second = await selectedActor(owner, {
    kind: "HUMAN",
    issuer: inventory.issuer,
    subject: inventory.stewardSubject,
  });
  let readsCases = true;
  let isOwner = false;
  const setRole = async (role: "OWNER" | "DATA_STEWARD", active: boolean) => {
    await applyPeople(owner, {
      operationId: operationId(),
      task: active ? "people.grant" : "people.revoke",
      binding: await reviewedPeopleBinding(owner, second),
      inputs: { "input:role": role, "input:scope": { kind: "INSTALLATION" } },
    });
    if (role === "OWNER") {
      isOwner = active;
    } else {
      readsCases = active;
    }
  };
  const cookies = await authenticateSteward(browser, baseURL);
  const context = await browser.newContext({ baseURL, ignoreHTTPSErrors: true });
  try {
    await setRole("OWNER", true);
    const page = await context.newPage();
    await openAuthenticated(page, "Cases", cookies);
    await page.goto(`/people/${account.actorId}`);
    const form = await act(page, "Update profile");
    const contact = form.getByRole("textbox", { name: "Contact details", exact: true });
    await expect(contact).toHaveValue("before@example.test");
    await contact.fill("typed@example.test");
    const sent = commands(page);

    // The second person loses the cases, and a colleague changes the same field of the account.
    const cases = page.locator('nav a[href="/cases"]');
    await expect(cases).toHaveCount(1);
    await setRole("DATA_STEWARD", false);
    const opened = await reviewedPeopleBinding(owner, account.actorId);
    await applyPeople(owner, {
      operationId: operationId(),
      task: "people.setProfile",
      binding: opened,
      inputs: {
        "input:profile.displayName": account.name,
        "input:profile.contact": "colleague@example.test",
      },
    });
    await page.bringToFront();
    await expect(cases).toHaveCount(0, { timeout: 22_000 });
    await expect(contact).toHaveValue("typed@example.test");
    await setRole("DATA_STEWARD", true);
    const changed = await reviewedPeopleBinding(owner, account.actorId);
    expect(changed.expectedRevision).toBeGreaterThan(opened.expectedRevision);
    await page.bringToFront();
    await expect(cases).toHaveCount(1, { timeout: 22_000 });
    await expect(contact).toHaveValue("typed@example.test");
    await expect(contact).toBeEditable();
    await expect(form.locator(".ui-dialog-header")).toContainText(account.name);

    // The person is told, and goes on only by their own choice.
    await form.getByRole("button", { name: "Review changes", exact: true }).click();
    await expect(form).toContainText("This account changed since your review.");
    expect(sent.map(({ endpoint, body }) => [endpoint, body.binding])).toEqual([
      ["operation.preview", opened],
    ]);
    await form.getByRole("button", { name: "Review against latest", exact: true }).click();
    await expect(form).not.toContainText("This account changed since your review.");
    await expect(contact).toHaveValue("typed@example.test");
    await form.getByRole("button", { name: "Review changes", exact: true }).click();
    // The review shows the colleague's value beside the person's own.
    await expect(form.locator("button[data-confirm-operation]")).toBeVisible();
    await expect(form).toContainText("colleague@example.test");
    await expect(form).toContainText("typed@example.test");
    expect(await confirm(page)).toBe("ACCEPTED");
    expect(sent.at(-1)).toMatchObject({
      endpoint: "operation.execute",
      body: { task: "people.setProfile", binding: changed },
    });
  } finally {
    await context.close();
    if (!readsCases) {
      await setRole("DATA_STEWARD", true);
    }
    if (isOwner) {
      await setRole("OWNER", false);
    }
  }
});

test("an account's form leaves with access to the accounts and opens anew once it is granted again @engine", async ({
  page: owner,
  browser,
  baseURL,
}) => {
  test.setTimeout(180_000);
  if (baseURL === undefined) {
    throw Error("Expected the published workspace origin.");
  }
  await openAuthenticated(owner);
  const account = await register(owner);
  const inventory = await syntheticPrincipals();
  const second = await selectedActor(owner, {
    kind: "HUMAN",
    issuer: inventory.issuer,
    subject: inventory.stewardSubject,
  });
  let granted = false;
  const setOwner = async (active: boolean) => {
    await applyPeople(owner, {
      operationId: operationId(),
      task: active ? "people.grant" : "people.revoke",
      binding: await reviewedPeopleBinding(owner, second),
      inputs: { "input:role": "OWNER", "input:scope": { kind: "INSTALLATION" } },
    });
    granted = active;
  };
  const cookies = await authenticateSteward(browser, baseURL);
  const context = await browser.newContext({ baseURL, ignoreHTTPSErrors: true });
  try {
    await setOwner(true);
    const page = await context.newPage();
    await context.addCookies(cookies);
    await page.goto(`/people/${account.actorId}`);
    const form = await act(page, "Disable account");
    await expect(form.locator(".ui-dialog-header")).toContainText(account.name);
    const sent = commands(page);
    await setOwner(false);
    await page.bringToFront();
    await expect(form).toHaveCount(0, { timeout: 22_000 });
    await expect(page.locator("body")).not.toContainText(account.name);
    await setOwner(true);
    await page.bringToFront();
    await page.goto(`/people/${account.actorId}`);
    await act(page, "Disable account");
    await expect(form.locator(".ui-dialog-header")).toContainText(account.name);
    await form.getByRole("button", { name: "Review changes", exact: true }).click();
    await expect(form.locator("button[data-confirm-operation]")).toBeVisible();
    expect(await confirm(page)).toBe("ACCEPTED");
    expect(sent.map(({ endpoint }) => endpoint)).toEqual([
      "operation.preview",
      "operation.execute",
    ]);
    for (const { body } of sent) {
      expect(body).toMatchObject({
        task: "people.disable",
        binding: { actorId: account.actorId },
      });
    }
  } finally {
    await context.close();
    if (granted) {
      await setOwner(false);
    }
  }
});

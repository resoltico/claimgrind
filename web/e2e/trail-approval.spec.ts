import { signInToApprove } from "./approvals";
import { expect, test, type Page } from "./fixtures";
import { reviewedPeopleBinding } from "./people-revision";
import { applyPeople, selectedActor, syntheticPrincipals } from "./people-setup";
import { openAuthenticated } from "./session-helpers";
import { operationId } from "../src/operation/operationId";

const trailPath = "/api/disclosure.trail";
const proofHeader = "claimgrind-approval-proof";
const openTrail = async (page: Page) => {
  const principals = await syntheticPrincipals();
  const owner = await selectedActor(page, {
    kind: "HUMAN",
    issuer: principals.issuer,
    subject: principals.ownerSubject,
  });
  const audit = async (task: "people.grant" | "people.revoke") => {
    await applyPeople(page, {
      operationId: operationId(),
      task,
      binding: await reviewedPeopleBinding(page, owner),
      inputs: { "input:role": "AUDITOR", "input:scope": { kind: "INSTALLATION" } },
    });
  };
  await audit("people.grant");
  // One entry on each page, so that two entries make two pages.
  await page.route(`**${trailPath}`, async (route) => {
    const body = route.request().postDataJSON() as object;
    await route.continue({ postData: JSON.stringify({ ...body, limit: 1 }) });
  });
  const requests: { proof: boolean; approval: boolean }[] = [];
  page.on("request", (request) => {
    if (new URL(request.url()).pathname === trailPath) {
      const headers = request.headers();
      requests.push({
        proof: proofHeader in headers,
        approval: "claimgrind-approval-id" in headers,
      });
    }
  });
  await page.goto("/disclosure-trail");
  const show = page.getByRole("button", { name: "Approve and show", exact: true });
  await expect(show).toBeVisible();
  return {
    requests,
    show,
    rows: page.locator(".disclosure-trail tbody tr"),
    heading: page.getByRole("heading", { level: 1 }),
    // By keyboard: a page that renews itself may move the button away under a pointer.
    next: page.getByRole("button", { name: "Next page", exact: true }),
    waiting: page.getByText("The entries are shown after that", { exact: false }),
    again: page.getByRole("link", { name: "Open the sign-in window", exact: true }),
    done: () => audit("people.revoke"),
  };
};
type Trail = Awaited<ReturnType<typeof openTrail>>;
/** Asks by keyboard, and signs in in the window that opens. */
const approve = async (page: Page, { show, waiting }: Trail) => {
  const opening = page.waitForEvent("popup");
  await show.press("Enter");
  const window = await opening;
  await window.locator('input[name="password"]').waitFor();
  await expect(waiting).toBeFocused();
  const closed = window.waitForEvent("close");
  await signInToApprove(window);
  await closed;
};

test("one approval shows the log's pages for longer than one answer lasts @engine", async ({
  page,
}) => {
  test.setTimeout(150_000);
  await openAuthenticated(page);
  const trail = await openTrail(page);
  try {
    expect(await trail.rows.count()).toBe(0);
    await approve(page, trail);
    await expect(trail.rows).toHaveCount(1);
    await expect(trail.heading).toBeFocused();
    await trail.next.press("Enter");
    await expect(page.getByText("Page 2", { exact: true })).toBeVisible();
    // The page renews itself meanwhile, under the same proof.
    await page.waitForTimeout(20_000);
    await expect(trail.rows).toHaveCount(1);
    await expect(page.getByText("Page 2", { exact: true })).toBeVisible();
    expect(trail.requests.filter(({ approval }) => approval)).toHaveLength(1);
    expect(trail.requests.filter(({ proof }) => proof).length).toBeGreaterThan(1);
    expect(trail.requests.length).toBeLessThan(10);
    expect(page.url()).toMatch(/\/disclosure-trail$/u);
    // Only this page's memory holds the proof.
    await page.reload();
    await expect(trail.show).toBeVisible();
    await expect(trail.rows).toHaveCount(0);
  } finally {
    await trail.done();
  }
});

test("the log is approved through a link that hides the page where no window opens @engine", async ({
  page,
}) => {
  test.setTimeout(120_000);
  await page.addInitScript(() => {
    window.open = () => null;
  });
  await openAuthenticated(page);
  const trail = await openTrail(page);
  try {
    await trail.show.press("Enter");
    await expect(trail.waiting).toBeFocused();
    const opening = page.context().waitForEvent("page");
    await trail.again.press("Enter");
    const window = await opening;
    const { origin } = new URL(page.url());
    const ended = Promise.race([
      window.waitForEvent("close"),
      window.waitForURL(`${origin}/approval-ended.html*`),
    ]);
    await signInToApprove(window);
    await ended;
    await page.bringToFront();
    await expect(trail.rows).toHaveCount(1);
  } finally {
    await trail.done();
  }
});

test("without an approval the log stays closed, and its filters stay @engine", async ({ page }) => {
  test.setTimeout(120_000);
  // The five minutes of the wait take three seconds here. The other limits stay.
  await page.addInitScript(() => {
    const limit = AbortSignal.timeout.bind(AbortSignal);
    AbortSignal.timeout = (milliseconds) => limit(milliseconds === 300_000 ? 3_000 : milliseconds);
  });
  await openAuthenticated(page);
  const trail = await openTrail(page);
  try {
    const from = page.getByLabel("From business date");
    await from.fill("2026-11-04");
    await trail.show.press("Enter");
    await expect(trail.waiting).toBeFocused();
    await expect(page.locator(".disclosure-trail")).toContainText(
      "No approval arrived within 5 minutes",
    );
    await expect(trail.show).toBeFocused();
    await trail.show.press("Enter");
    await expect(trail.waiting).toBeFocused();
    await page.getByRole("button", { name: "Cancel", exact: true }).press("Enter");
    await expect(page.locator(".disclosure-trail")).toContainText("You cancelled this request");
    await expect(trail.show).toBeFocused();
    await expect(from).toHaveValue("2026-11-04");
    expect(trail.requests.some(({ approval, proof }) => approval || proof)).toBe(false);
  } finally {
    await trail.done();
  }
});

test("the log leaves the page when its approval ends, and a new one goes on at the same page @engine", async ({
  page,
}) => {
  test.setTimeout(120_000);
  await openAuthenticated(page);
  const trail = await openTrail(page);
  try {
    await approve(page, trail);
    await expect(trail.rows).toHaveCount(1);
    // The answer for the second page says that it was read four seconds before the proof ends.
    let late = true;
    await page.route(`**${trailPath}`, async (route) => {
      const body = route.request().postDataJSON() as object;
      const response = await route.fetch({ postData: JSON.stringify({ ...body, limit: 1 }) });
      const reply = await response.text();
      const ends = Number(response.headers()[proofHeader]?.split(".", 1)[0]) * 1000;
      await route.fulfill({
        response,
        body: late
          ? reply.replace(
              /"observedAt":"[^"]*"/u,
              `"observedAt":"${new Date(ends - 4_000).toISOString().replace(".000Z", ".000000Z")}"`,
            )
          : reply,
      });
    });
    await trail.next.press("Enter");
    await expect(page.getByText("Page 2", { exact: true })).toBeVisible();
    await expect(trail.rows).toHaveCount(1);
    late = false;
    await expect(trail.rows).toHaveCount(0, { timeout: 8_000 });
    await expect(trail.show).toBeVisible();
    expect(trail.requests.at(-1)).toEqual({ proof: false, approval: false });
    await approve(page, trail);
    await expect(trail.rows).toHaveCount(1);
    await expect(page.getByText("Page 2", { exact: true })).toBeVisible();
  } finally {
    await trail.done();
  }
});

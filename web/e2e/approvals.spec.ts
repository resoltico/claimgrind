import { reviewedContent, signInToApprove } from "./approvals";
import { expect, test, type Page } from "./fixtures";
import { reviewedPeopleBinding } from "./people-revision";
import { accountAct, applyPeople, registerAccount } from "./people-setup";
import { openAuthenticated } from "./session-helpers";
import { operationId } from "../src/operation/operationId";

const typed = "typed@example.test";
/** Opens a review of new contact details, with the keyboard on the button that records them. */
const reviewContact = async (page: Page) => {
  await openAuthenticated(page);
  const account = await registerAccount(page);
  const requests: { reviewed: string[]; executed: string[] } = { reviewed: [], executed: [] };
  page.on("request", (request) => {
    const path = new URL(request.url()).pathname;
    if (path === "/api/operation.preview") {
      requests.reviewed.push(request.postData()!);
    } else if (path === "/api/operation.execute") {
      requests.executed.push(request.postData()!);
    }
  });
  await page.goto(`/people/${account.actorId}`);
  const form = await accountAct(page, "Update profile");
  const contact = form.getByRole("textbox", { name: "Contact details", exact: true });
  await contact.fill(typed);
  const review = form.getByRole("button", { name: "Review changes", exact: true });
  await review.press("Enter");
  const confirm = form.locator("button[data-confirm-operation]");
  await expect(confirm).toBeEnabled();
  // A new review first takes the keyboard to its heading.
  await expect(form.getByRole("heading", { name: "Update profile", exact: true })).toBeFocused();
  await confirm.focus();
  return {
    account,
    form,
    contact,
    review,
    confirm,
    requests,
    waiting: form.getByText("Sign in again in the window that opened", { exact: false }),
    again: form.getByRole("link", { name: "Open the sign-in window", exact: true }),
  };
};
type Review = Awaited<ReturnType<typeof reviewContact>>;
/** The form as the person left it, and nothing sent. */
const expectFormKept = async ({ contact, review, requests }: Review) => {
  await expect(contact).toHaveValue(typed);
  await expect(contact).toBeEditable();
  await expect(review).toBeFocused();
  expect(requests.executed).toEqual([]);
};
const expectRecorded = async (page: Page, { form, requests }: Review) => {
  await expect(form).toHaveCount(0);
  await expect(page.locator("body")).toContainText(typed);
  expect(requests.executed).toHaveLength(1);
  expect(reviewedContent(requests.executed[0]!)).toEqual(reviewedContent(requests.reviewed[0]!));
};
/** A page asks for what it shows again every few seconds, not without a pause. */
const expectFewRenewals = ({ requests }: Review) => {
  expect(requests.reviewed.length).toBeGreaterThan(1);
  expect(requests.reviewed.length).toBeLessThan(8);
};
/** Confirms by keyboard, and returns the window that opens at the provider. */
const askApproval = async (page: Page, { waiting }: Review) => {
  const opening = page.waitForEvent("popup");
  await page.keyboard.press("Enter");
  const window = await opening;
  await window.locator('input[name="password"]').waitFor();
  await expect(waiting).toBeFocused();
  return window;
};
/** Signs in there, after which the window closes itself. */
const approve = async (window: Page) => {
  const closed = window.waitForEvent("close");
  await signInToApprove(window);
  await closed;
};
/** Follows the link, whose window has no connection with the page, and signs in there. */
const approveByLink = async (page: Page, { again }: Review) => {
  const opening = page.context().waitForEvent("page");
  await again.press("Enter");
  const window = await opening;
  const { origin } = new URL(page.url());
  const ended = Promise.race([
    window.waitForEvent("close"),
    window.waitForURL(`${origin}/approval-ended.html*`),
  ]);
  await signInToApprove(window);
  await ended;
};

test("a change is approved by keyboard in a window of its own, beside a review that stays @engine", async ({
  page,
}) => {
  test.setTimeout(120_000);
  const review = await reviewContact(page);
  const window = await askApproval(page, review);
  // Longer than an answer may be shown without asking for it again.
  await page.waitForTimeout(35_000);
  await expect(review.waiting).toBeVisible();
  await expect(review.form).toContainText(typed);
  await expect(review.form).toContainText("before@example.test");
  expect(review.requests.executed).toEqual([]);
  expectFewRenewals(review);
  await approve(window);
  await expectRecorded(page, review);
});

test("a change can be approved through a link where the browser opens no window @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  await page.addInitScript(() => {
    window.open = () => null;
  });
  const review = await reviewContact(page);
  await page.keyboard.press("Enter");
  await expect(review.waiting).toBeFocused();
  await approveByLink(page, review);
  await expectRecorded(page, review);
});

test("a change waits when its window is closed, and the link opens another @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  const review = await reviewContact(page);
  await (await askApproval(page, review)).close();
  await expect(review.waiting).toBeVisible();
  await expect(review.form).toContainText(typed);
  expect(review.requests.executed).toEqual([]);
  await approveByLink(page, review);
  await expectRecorded(page, review);
});

test("cancelling an approval keeps the form, and an approval given afterwards sends nothing @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  const review = await reviewContact(page);
  const window = await askApproval(page, review);
  await page.bringToFront();
  await review.form.getByRole("button", { name: "Cancel", exact: true }).press("Enter");
  await expect(review.form).toContainText("You cancelled this request");
  await expectFormKept(review);
  await approve(window);
  await page.waitForTimeout(1_000);
  await expectFormKept(review);
});

test("an approval that does not come in time keeps the form @engine", async ({ page }) => {
  test.setTimeout(90_000);
  // The five minutes of the wait take three seconds here. The other limits stay.
  await page.addInitScript(() => {
    const limit = AbortSignal.timeout.bind(AbortSignal);
    AbortSignal.timeout = (milliseconds) => limit(milliseconds === 300_000 ? 3_000 : milliseconds);
  });
  const review = await reviewContact(page);
  await page.keyboard.press("Enter");
  await expect(review.waiting).toBeFocused();
  await expect(review.form).toContainText("No approval arrived within 5 minutes");
  await expectFormKept(review);
});

test("an approved change is refused when the account changed meanwhile, and the form stays @engine", async ({
  page,
}) => {
  test.setTimeout(120_000);
  const review = await reviewContact(page);
  const colleague = await page.context().newPage();
  await openAuthenticated(colleague);
  await page.bringToFront();
  // Firefox moves the keyboard in a page again only after the person has come back to it.
  await review.form.getByRole("heading", { name: "Update profile", exact: true }).click();
  await review.confirm.focus();
  const window = await askApproval(page, review);
  await applyPeople(colleague, {
    operationId: operationId(),
    task: "people.setProfile",
    binding: await reviewedPeopleBinding(colleague, review.account.actorId),
    inputs: {
      "input:profile.displayName": review.account.name,
      "input:profile.contact": "colleague@example.test",
    },
  });
  // Long enough for the page to learn of it before the approval comes.
  await page.waitForTimeout(16_000);
  await expect(review.waiting).toBeVisible();
  expectFewRenewals(review);
  await approve(window);
  await expect(review.form).toContainText("This account changed since your review.");
  await expect(review.contact).toHaveValue(typed);
  await review.form.getByRole("button", { name: "Review against latest", exact: true }).click();
  await expect(review.contact).toBeEditable();
  await expect(review.contact).toHaveValue(typed);
});

/** Sends the approved change once, and loses its answer before or after the server recorded it. */
const loseFirstSend = async (page: Page, review: Review, recorded: boolean) => {
  await page.route(
    "**/api/operation.execute",
    async (route) => {
      if (recorded) {
        await route.fetch();
      }
      await route.abort("failed");
    },
    { times: 1 },
  );
  await approve(await askApproval(page, review));
  const sendAgain = page.getByRole("button", { name: "Send again", exact: true });
  await expect(sendAgain).toBeEnabled({ timeout: 30_000 });
  return sendAgain;
};

test("a change whose answer was lost is sent again without another approval if it is recorded @engine", async ({
  page,
}) => {
  test.setTimeout(120_000);
  const review = await reviewContact(page);
  const sendAgain = await loseFirstSend(page, review, true);
  let windows = 0;
  page.on("popup", () => {
    windows += 1;
  });
  await sendAgain.press("Enter");
  await expect(review.form).toHaveCount(0);
  await expect(page.locator("body")).toContainText(typed);
  expect(windows).toBe(0);
  const { executed } = review.requests;
  expect(executed).toHaveLength(2);
  expect(executed[1]).toBe(executed[0]);
});

test("a change that never arrived is approved once more under the same ID @engine", async ({
  page,
}) => {
  test.setTimeout(120_000);
  const review = await reviewContact(page);
  const sendAgain = await loseFirstSend(page, review, false);
  // As if the approval had ended meanwhile. While it lasts, no other one is asked for.
  await page.context().clearCookies({ name: /ClaimGrindApproval/u });
  await sendAgain.press("Enter");
  // After the round trip the browser may open no window by itself. The link always does.
  await expect(review.waiting).toBeVisible();
  await approveByLink(page, review);
  await expect(review.form).toHaveCount(0);
  await expect(page.locator("body")).toContainText(typed);
  const { executed } = review.requests;
  expect(executed).toHaveLength(3);
  expect(new Set(executed).size).toBe(1);
});

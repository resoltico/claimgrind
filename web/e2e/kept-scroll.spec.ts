import type { Page } from "@playwright/test";
import { randomUUID } from "node:crypto";
import { expect, test } from "./fixtures";
import { openCase, reviewDraft, startClose } from "./case-workflow";
import { openAuthenticated } from "./session-helpers";

const show = async (page: Page, state: "hidden" | "visible") => {
  await page.evaluate((value) => {
    Object.defineProperty(document, "visibilityState", { configurable: true, value });
    document.dispatchEvent(new Event("visibilitychange"));
  }, state);
};
/** Whether the browser may move the page to hold on to what is in view. */
const anchoring = (page: Page) =>
  page.evaluate(() => getComputedStyle(document.documentElement).overflowAnchor);

const top = (page: Page) => page.evaluate(() => Math.round(window.scrollY));
/** The middle of the page: at its end, a browser may find its way back by chance. */
const scrollToMiddle = async (page: Page) => {
  const place = await page.evaluate(async () => {
    const { scrollHeight } = document.documentElement;
    window.scrollTo({
      top: Math.round((scrollHeight - window.innerHeight) / 2),
      behavior: "instant",
    });
    await new Promise<void>((resolve) => {
      requestAnimationFrame(() => {
        requestAnimationFrame(() => {
          resolve();
        });
      });
    });
    return Math.round(window.scrollY);
  });
  expect(place).toBeGreaterThan(400);
  return place;
};
/** A case in a low window, scrolled to its middle. */
const scrolledCase = async (page: Page) => {
  await page.addInitScript(() => {
    const now = performance.now.bind(performance);
    let extra = 0;
    Object.defineProperty(performance, "now", { value: () => now() + extra });
    window.addEventListener("qualification-advance-monotonic", () => {
      extra = 16_000;
    });
  });
  await openAuthenticated(page);
  // Before the case opens: a window that changes its size brings a focused notice back into view.
  await page.setViewportSize({ width: 1280, height: 400 });
  const fact = `KEPT-SCROLL-${randomUUID().slice(0, 8)}`;
  await openCase(page, fact);
  // The parts of the case arrive one after another. The page is whole once it is this high.
  await expect
    .poll(() => page.evaluate(() => document.documentElement.scrollHeight))
    .toBeGreaterThan(1500);
  return { fact, place: await scrollToMiddle(page) };
};
/** Holds the answers, so that the page is seen while it waits. */
const holdAnswers = async (page: Page) => {
  const release = Promise.withResolvers<void>();
  await page.route("**/api/**", async (route) => {
    await release.promise;
    await route.continue().catch(() => undefined);
  });
  return release.resolve;
};

test("a page returns to its place after its tab was hidden, also under a dialog @engine", async ({
  page,
}) => {
  const { fact, place } = await scrolledCase(page);
  for (const dialog of [false, true]) {
    if (dialog) {
      await page
        .locator(".case-timeline-panel")
        .getByRole("button", { name: "View details", exact: true })
        .last()
        .click();
      await expect(page.getByRole("dialog")).toContainText(fact);
      expect(await scrollToMiddle(page)).toBe(place);
    }
    const release = await holdAnswers(page);
    await show(page, "hidden");
    await expect(page.locator("body")).not.toContainText(fact);
    await show(page, "visible");
    expect(await top(page)).toBeLessThan(place);
    expect(await anchoring(page)).toBe("none");
    release();
    await expect(page.locator(".case-workspace")).toContainText(fact);
    await expect.poll(() => top(page)).toBe(place);
    expect(await anchoring(page)).toBe("auto");
    await page.unrouteAll({ behavior: "wait" });
  }
});

test("focus stays in a dialog whose focused part was away with its facts @engine", async ({
  page,
}) => {
  await scrolledCase(page);
  await startClose(page);
  const { operationId } = await reviewDraft(page);
  const dialog = page.getByRole("dialog");
  const technical = dialog.locator("details.screen-details");
  const summary = technical.locator("summary");
  const title = dialog.getByRole("heading").first();
  // A review takes focus to its title a frame after it opened, unless the person did something.
  await summary.click();
  await expect(technical).toHaveAttribute("open", "");
  // WebKit does not focus what is clicked.
  await summary.focus();
  await expect(summary).toBeFocused();
  // The browser reports opened details with its next frame.
  await page.evaluate(
    () =>
      new Promise<void>((resolve) => {
        requestAnimationFrame(() => {
          requestAnimationFrame(() => {
            resolve();
          });
        });
      }),
  );
  const place = () => page.locator(".work-dialog").evaluate((node) => Math.round(node.scrollTop));
  const before = await place();
  expect(before).toBeGreaterThan(0);
  const release = await holdAnswers(page);
  await show(page, "hidden");
  await expect(technical).toHaveCount(0);
  await expect(title).toBeFocused();
  await show(page, "visible");
  release();
  await expect(technical).toHaveAttribute("open", "");
  await expect(technical).toContainText(operationId);
  await expect(title).toBeFocused();
  await expect.poll(place).toBe(before);
  await page.keyboard.press("Escape");
  await expect(page.getByRole("dialog", { name: "Discard these draft changes?" })).toBeVisible();
  await page.unrouteAll({ behavior: "wait" });
});

test("a page returns to its place once the browser is online again @engine", async ({ page }) => {
  const { fact, place } = await scrolledCase(page);
  await page.context().setOffline(true);
  await expect(page.locator(".network-status")).toBeInViewport();
  await page.context().setOffline(false);
  await expect(page.locator(".case-workspace")).toContainText(fact);
  await expect.poll(() => top(page)).toBe(place);
});

test("a reader who scrolls while access is checked is left where they are @engine", async ({
  page,
}) => {
  const { fact, place } = await scrolledCase(page);
  const release = await holdAnswers(page);
  await show(page, "hidden");
  await show(page, "visible");
  await expect(page.locator("body")).not.toContainText(fact);
  await page.mouse.move(640, 200);
  await page.mouse.wheel(0, -50);
  release();
  await expect(page.locator(".case-workspace")).toContainText(fact);
  await page.waitForLoadState("networkidle");
  // The browser may hold on to what they see, which moves the page a little.
  expect(Math.abs((await top(page)) - place)).toBeGreaterThan(100);
});

test("a page returns to its place after its facts were not renewed in time @engine", async ({
  page,
}) => {
  const { fact, place } = await scrolledCase(page);
  const release = await holdAnswers(page);
  await page.evaluate(() => {
    window.dispatchEvent(new Event("qualification-advance-monotonic"));
  });
  await expect(page.locator("body")).not.toContainText(fact);
  expect(await top(page)).toBeLessThan(place);
  release();
  await expect(page.locator(".case-workspace")).toContainText(fact);
  await expect.poll(() => top(page)).toBe(place);
});

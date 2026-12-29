import { randomUUID } from "node:crypto";
import { chooseAttachmentAction, uploadAttachment } from "./attachment-workflow";
import { redPage, syntheticPdf } from "./attachment-pdf-fixtures";
import { expect, test } from "./fixtures";
import { lookupCase, openCase, startAct } from "./case-workflow";
import { authenticateSteward, login, openAuthenticated, seedSignedOut } from "./session-helpers";

test("a delayed timer cannot keep private views visible past the foreground deadline @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  const fact = `PRIVATE-OVERDUE-${randomUUID().slice(0, 8)}`;
  await page.addInitScript(() => {
    if (window !== window.top) {
      return;
    }
    const now = performance.now.bind(performance);
    let extra = 0;
    Object.defineProperty(performance, "now", { value: () => now() + extra });
    window.addEventListener("qualification-advance-monotonic", () => {
      extra = 16_000;
    });
    const schedule = window.setTimeout.bind(window);
    Object.defineProperty(window, "setTimeout", {
      configurable: true,
      value: (handler: TimerHandler, delay?: number, ...args: unknown[]) =>
        schedule(handler, delay === 1_000 ? 600_000 : delay, ...args),
    });
  });
  await openAuthenticated(page);
  await openCase(page, fact);
  const workspace = page.locator(".case-workspace");
  await expect(workspace).toContainText(fact);
  const attachments = page.getByRole("region", { name: "Attachments", exact: true });
  const name = `${fact}.pdf`;
  const { row } = await uploadAttachment(
    page,
    attachments,
    name,
    name,
    "application/pdf",
    syntheticPdf([redPage]),
  );
  await chooseAttachmentAction(row, "Try preview");
  await expect(row.getByRole("status")).toHaveText("Page 1 of 1");

  const history = page.locator(".case-timeline-panel");
  await history.getByRole("button", { name: "View details", exact: true }).last().click();
  const dialog = page.getByRole("dialog", { name: "View details", exact: true });
  await expect(dialog).toContainText(fact);
  await expect(workspace.locator("iframe")).toHaveCount(1);
  // Someone who left the preview below the window finds it finished when they return to it.
  await page.evaluate(() => {
    window.scrollTo({ top: 0, behavior: "instant" });
  });

  const prepared = Promise.withResolvers<boolean>();
  const release = Promise.withResolvers<void>();
  await page.route(
    "**/api/case.get",
    async (route) => {
      const reply = await route.fetch();
      prepared.resolve(reply.ok() && (await reply.text()).includes(fact));
      await release.promise;
      await route.fulfill({ response: reply });
    },
    { times: 1 },
  );

  try {
    const afterFrames = await page.evaluate(async (marker) => {
      const start = performance.now();
      window.dispatchEvent(new Event("qualification-advance-monotonic"));
      await new Promise<void>((resolve) => {
        requestAnimationFrame(() => {
          requestAnimationFrame(() => {
            resolve();
          });
        });
      });
      return {
        elapsed: performance.now() - start,
        visible: document.visibilityState === "visible",
        // Texts, names, titles and every other attribute, of the dialog too.
        staleFact: document.documentElement.outerHTML.includes(marker),
        staleValue: [...document.querySelectorAll("input, textarea")].some((field) =>
          (field as HTMLInputElement | HTMLTextAreaElement).value.includes(marker),
        ),
        retainedPreview: document.querySelector(".case-workspace iframe") !== null,
      };
    }, fact);
    expect(afterFrames.elapsed).toBeGreaterThan(15_000);
    expect(afterFrames.visible).toBe(true);
    expect(afterFrames.staleFact).toBe(false);
    expect(afterFrames.staleValue).toBe(false);
    expect(afterFrames.retainedPreview).toBe(false);
    expect(await prepared.promise).toBe(true);
    // The dialog stays, but holds nothing for anyone who reads it, and no frame shows the file.
    await expect(dialog.getByRole("status")).toHaveText("Loading…");
    expect(await page.content()).not.toContain(fact);
    expect(page.frames()).toHaveLength(1);
    release.resolve();
    await expect(dialog).toContainText(fact);
    await expect(workspace).toContainText(fact);
    await expect(row.locator("iframe")).not.toBeInViewport();
    await expect(row.locator('[role="status"]')).toHaveText("Page 1 of 1");
  } finally {
    release.resolve();
  }
});

test("private facts are masked before the first paint after a sleep the monotonic clock missed @engine", async ({
  page,
}) => {
  await page.addInitScript(() => {
    const now = Date.now.bind(Date);
    let slept = 0;
    Date.now = () => now() + slept;
    window.addEventListener("qualification-sleep", () => {
      slept = 60 * 60 * 1000;
    });
  });
  await openAuthenticated(page);
  const fact = `PRIVATE-SLEPT-${randomUUID().slice(0, 8)}`;
  await openCase(page, fact);
  const workspace = page.locator(".case-workspace");
  await expect(workspace).toContainText(fact);
  const release = Promise.withResolvers<void>();
  await page.route("**/api/case.get", async (route) => {
    await release.promise;
    await route.continue().catch(() => undefined);
  });
  try {
    const visibleAfterWaking = await page.evaluate(async (marker) => {
      window.dispatchEvent(new Event("qualification-sleep"));
      await new Promise<void>((resolve) => {
        requestAnimationFrame(() => {
          requestAnimationFrame(() => {
            resolve();
          });
        });
      });
      return document.body.textContent.includes(marker);
    }, fact);
    expect(visibleAfterWaking).toBe(false);
    release.resolve();
    await expect(workspace).toContainText(fact);
  } finally {
    release.resolve();
  }
});

test("a visible window that gets no frames masks overdue facts within two seconds @engine", async ({
  page,
}, testInfo) => {
  await page.addInitScript(() => {
    const now = Date.now.bind(Date);
    const request = window.requestAnimationFrame.bind(window);
    let passed = 0;
    let covered = false;
    Date.now = () => now() + passed;
    // A covered window stays visible to the page, but its frame callbacks no longer run.
    window.requestAnimationFrame = (callback) =>
      request((time) => {
        if (!covered) {
          callback(time);
        }
      });
    window.addEventListener("qualification-cover", () => {
      covered = true;
    });
    window.addEventListener("qualification-overdue", () => {
      passed += 16_000;
    });
  });
  const fact = `PRIVATE-COVERED-${randomUUID().slice(0, 8)}`;
  await openAuthenticated(page);
  await openCase(page, fact);
  const address = page.url();
  const delays: number[] = [];
  // The check runs once a second, so the delay depends on where in that second the lease ends.
  for (const phase of [0, 250, 500, 750, 950]) {
    await page.goto(address);
    await expect(page.locator(".case-workspace")).toContainText(fact);
    delays.push(
      await page.evaluate(
        async ({ marker, wait }) => {
          window.dispatchEvent(new Event("qualification-cover"));
          await new Promise((resolve) => {
            setTimeout(resolve, wait);
          });
          if (
            document.visibilityState !== "visible" ||
            !document.body.textContent.includes(marker)
          ) {
            throw new Error("The covered window must still show the fact.");
          }
          const started = performance.now();
          return new Promise<number>((resolve) => {
            const observer = new MutationObserver(() => {
              if (!document.body.textContent.includes(marker)) {
                observer.disconnect();
                resolve(performance.now() - started);
              }
            });
            observer.observe(document.body, {
              childList: true,
              subtree: true,
              characterData: true,
            });
            window.dispatchEvent(new Event("qualification-overdue"));
          });
        },
        { marker: fact, wait: phase },
      ),
    );
  }
  testInfo.annotations.push({
    type: "covered window, ms from the deadline to the mask",
    description: delays.map(Math.round).join(", "),
  });
  expect(Math.max(...delays)).toBeLessThan(2_000);
});

for (const editor of ["New case", "Void", "Amend registration"] as const) {
  test(`every character typed for 40 seconds arrives in ${editor} @engine`, async ({
    page: owner,
    browser,
    baseURL,
  }) => {
    test.setTimeout(150_000);
    await openAuthenticated(owner);
    let page = owner;
    if (editor === "New case") {
      await page.goto("/cases/new");
    } else {
      const { caseReference } = await openCase(page, `PRIVATE-TYPING-${randomUUID().slice(0, 8)}`);
      if (editor === "Void") {
        const cookies = await authenticateSteward(browser, baseURL);
        const context = await browser.newContext({ baseURL: baseURL!, ignoreHTTPSErrors: true });
        page = await context.newPage();
        await openAuthenticated(page, "Cases", cookies);
        await lookupCase(page, caseReference);
      }
      await startAct(page, editor === "Void" ? "case.void" : "case.amendRegistration", "en");
    }
    const field = page
      .getByRole("dialog")
      .locator("textarea:visible, input[type=text]:visible")
      .first();
    await field.click();
    await field.press("End");
    const element = await field.elementHandle();
    let typed = await field.inputValue();
    const end = Date.now() + 40_000;
    while (Date.now() < end) {
      const character = String.fromCodePoint(97 + (typed.length % 26));
      typed += character;
      await page.keyboard.press(character);
      await page.waitForTimeout(500);
    }
    await expect(field).toHaveValue(typed);
    await expect(field).toBeFocused();
    expect(await element.evaluate((node) => node.isConnected)).toBe(true);
  });
}

test("a refresh keeps the filter panel and the dialog around it, and Escape closes one @engine", async ({
  page,
}) => {
  await page.setViewportSize({ width: 320, height: 900 });
  await page.clock.install();
  await openAuthenticated(page);
  await page.locator(".worklist-toolbar").getByRole("button").last().click();
  const trigger = page.locator('.worklist-filter-controls button[aria-haspopup="dialog"]');
  await trigger.focus();
  await trigger.press("Enter");
  const dialogs = page.getByRole("dialog");
  await expect(dialogs).toHaveCount(2);
  const opened = await dialogs.elementHandles();

  const renewed = page.waitForResponse("**/api/case.list");
  await page.clock.fastForward(12_500);
  expect((await renewed).ok()).toBe(true);
  await page.clock.fastForward(3_500);
  await expect(dialogs).toHaveCount(2);
  for (const dialog of opened) {
    expect(await dialog.evaluate((element) => element.isConnected)).toBe(true);
  }

  await page.keyboard.press("Escape");
  await expect(dialogs).toHaveCount(1);
  await expect(trigger).toBeFocused();
});

test("private facts expire on the monotonic clock and await a new admission @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  await page.clock.install();
  await openAuthenticated(page);
  const fact = `PRIVATE-LIFETIME-${randomUUID().slice(0, 8)}`;
  await openCase(page, fact);
  const workspace = page.locator(".case-workspace");
  await expect(workspace).toContainText(fact);

  const parked = Promise.withResolvers<void>();
  const permit = Promise.withResolvers<void>();
  await page.route("**/api/case.get", async (route) => {
    parked.resolve();
    await permit.promise;
    await route.continue().catch(() => undefined);
  });

  try {
    // Changing the wall clock cannot renew a foreground display generation.
    const wall = await page.evaluate(() => Date.now());
    await page.clock.setSystemTime(wall - 6 * 60 * 60 * 1000);
    await page.clock.fastForward(16_000);
    await parked.promise;
    await expect(page.locator("body")).not.toContainText(fact);

    permit.resolve();
    await expect(workspace).toContainText(fact);

    await page.context().setOffline(true);
    await page.evaluate(() => window.dispatchEvent(new Event("offline")));
    await expect(workspace).not.toContainText(fact);
    await page.context().setOffline(false);
    await page.evaluate(() => window.dispatchEvent(new Event("online")));
    await expect(workspace).toContainText(fact);
  } finally {
    permit.resolve();
    await page.context().setOffline(false);
  }
});

for (const initial of ["hidden", "offline"] as const) {
  test(`a protected workspace starts masked when ${initial} @engine`, async ({ page }) => {
    await openAuthenticated(page);
    const fact = `PRIVATE-INITIAL-${randomUUID().slice(0, 8)}`;
    await openCase(page, fact);
    await expect(page.locator(".case-workspace")).toContainText(fact);

    await page.addInitScript((state) => {
      let inactive = true;
      Object.defineProperty(document, "visibilityState", {
        configurable: true,
        get: () => (inactive && state === "hidden" ? "hidden" : "visible"),
      });
      Object.defineProperty(navigator, "onLine", {
        configurable: true,
        get: () => !(inactive && state === "offline"),
      });
      window.addEventListener("qualification-activate", () => {
        inactive = false;
        if (state === "hidden") {
          document.dispatchEvent(new Event("visibilitychange"));
        } else {
          window.dispatchEvent(new Event("online"));
        }
      });
    }, initial);

    let requests = 0;
    await page.route("**/api/case.get", async (route) => {
      requests += 1;
      await route.continue();
    });
    const session = page.waitForResponse(
      (reply) => new URL(reply.url()).pathname === "/api/session",
    );
    await page.reload();
    expect((await session).ok()).toBe(true);
    await expect(page.locator(".workspace-shell")).toBeAttached();
    if (initial === "offline") {
      await expect(page.locator(".workspace-shell")).toBeHidden();
      // The second one stands ready to announce the end of the session, and is empty until then.
      await expect(page.getByRole("status")).toHaveText([
        "The browser is offline. Draft text stays in this tab.",
        "",
      ]);
    }
    expect(requests).toBe(0);
    await expect(page.locator("body")).not.toContainText(fact);

    await page.evaluate(() => window.dispatchEvent(new Event("qualification-activate")));
    await expect(page.locator(".case-workspace")).toContainText(fact);
    expect(requests).toBeGreaterThan(0);
  });
}

test("activation discards an authorized case reply prepared before suspension @engine", async ({
  page,
}) => {
  await openAuthenticated(page);
  const fact = `PRIVATE-BEFORE-ACTIVATION-${randomUUID().slice(0, 8)}`;
  await openCase(page, fact);
  await expect(page.locator(".case-workspace")).toContainText(fact);
  const oldPrepared = Promise.withResolvers<void>();
  const sendOld = Promise.withResolvers<void>();
  const oldSettled = Promise.withResolvers<void>();
  const freshPrepared = Promise.withResolvers<void>();
  const sendFresh = Promise.withResolvers<void>();
  let reads = 0;
  await page.route("**/api/case.get", async (route) => {
    const first = reads++ === 0;
    try {
      const reply = await route.fetch();
      expect(reply.ok()).toBe(true);
      (first ? oldPrepared : freshPrepared).resolve();
      await (first ? sendOld : sendFresh).promise;
      await route.fulfill({ response: reply }).catch(() => undefined);
    } finally {
      if (first) {
        oldSettled.resolve();
      }
    }
  });

  try {
    await page.evaluate(() => window.dispatchEvent(new Event("focus")));
    await oldPrepared.promise;
    await page.evaluate(() => {
      window.dispatchEvent(new PageTransitionEvent("pagehide", { persisted: true }));
      window.dispatchEvent(new Event("focus"));
      window.dispatchEvent(new Event("focus"));
    });
    await expect(page.locator("body")).not.toContainText(fact);
    expect(reads).toBe(1);
    await page.evaluate(() =>
      window.dispatchEvent(new PageTransitionEvent("pageshow", { persisted: true })),
    );
    await freshPrepared.promise;
    sendOld.resolve();
    await oldSettled.promise;
    await expect(page.locator("body")).not.toContainText(fact);
    sendFresh.resolve();
    await expect(page.locator(".case-workspace")).toContainText(fact);
  } finally {
    sendOld.resolve();
    sendFresh.resolve();
  }
});

test("replacing the browser credential leaves an old account's held result masked @engine", async ({
  page,
  browser,
  baseURL,
}) => {
  test.setTimeout(160_000);
  const replacement = await browser.newContext({
    baseURL: baseURL!,
    ignoreHTTPSErrors: true,
    storageState: { cookies: [], origins: [] },
  });
  const ready = Promise.withResolvers<void>();
  const release = Promise.withResolvers<void>();
  const settled = Promise.withResolvers<void>();
  try {
    const outsider = await replacement.newPage();
    await seedSignedOut(outsider);
    await outsider.goto("/", { waitUntil: "commit" });
    await login(outsider, "Account", "Sign in", "synthetic-outsider");
    await expect(outsider.getByText("Access not yet granted", { exact: true })).toBeVisible();

    await openAuthenticated(page);
    const fact = `PRIOR-CREDENTIAL-${randomUUID().slice(0, 8)}`;
    await openCase(page, fact);
    await expect(page.locator(".case-workspace")).toContainText(fact);

    await page.route(
      "**/api/case.get",
      async (route) => {
        try {
          const authorized = await route.fetch();
          expect(authorized.status()).toBe(200);
          expect(await authorized.text()).toContain(fact);
          ready.resolve();
          await release.promise;
          await route.fulfill({ response: authorized }).catch(() => undefined);
        } finally {
          settled.resolve();
        }
      },
      { times: 1 },
    );
    await page.evaluate(() => window.dispatchEvent(new Event("focus")));
    await ready.promise;
    await page.context().clearCookies();
    await page.context().addCookies(await replacement.cookies());
    const context = page.waitForResponse((response) => response.url().endsWith("/api/context"));
    await page.evaluate(() => window.dispatchEvent(new Event("focus")));
    await context;
    release.resolve();
    await settled.promise;
    await expect(page.locator("body")).not.toContainText(fact);
    await page.reload();
    await expect(page.getByRole("heading", { name: "Account", exact: true })).toBeVisible();
    await expect(page.getByText("Access not yet granted", { exact: true })).toBeVisible();
    await expect(page.getByRole("button", { name: "Request access", exact: true })).toBeVisible();
    await expect(page.locator("body")).not.toContainText(fact);
  } finally {
    release.resolve();
    await replacement.close();
  }
});

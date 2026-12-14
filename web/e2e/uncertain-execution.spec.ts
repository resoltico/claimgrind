import { showAccountActions } from "./workspace-navigation";
import { expectCaseReadsSettled } from "./case-readiness";
import { acceptedSubject, observedAccess } from "./work-workflow";
import type { ResponseFor, HumanDocument } from "@contracts/client";
import { settingsNavigation } from "./localization-support";
import { randomUUID } from "node:crypto";
import { expect, test, type Page } from "./fixtures";
import { openAuthenticated } from "./session-helpers";
import { openCase, startClose, reviewDraft } from "./case-workflow";
const dropFirstReply = async (
  page: Page,
  requests: (string | null)[],
  observe: (value: unknown) => void,
) => {
  await page.route("**/api/operation.execute", async (route) => {
    requests.push(route.request().postData());
    if (requests.length === 1) {
      const response = await route.fetch({
        maxRedirects: 0,
      });
      const value: unknown = await response.json();
      observe(value);
      await route.abort("connectionfailed");
    } else {
      await route.continue();
    }
  });
};
const refuseRetryBeforeDispatch = async (page: Page, requests: (string | null)[]) => {
  await page.unroute("**/api/operation.execute");
  await page.route("**/api/operation.execute", async (route) => {
    requests.push(route.request().postData());
    await route.fulfill({
      status: 409,
      contentType: "application/json",
      body: JSON.stringify({
        hostFailure: {
          code: "CONTRACT_MISMATCH",
          phase: "NOT_STARTED",
        },
      }),
    });
  });
  const refused = page.waitForResponse(
    (response) => response.url().endsWith("/api/operation.execute") && response.status() === 409,
  );
  await page
    .getByRole("button", {
      name: "Send again",
      exact: true,
    })
    .click();
  await (await refused).finished();
  await expect(
    page.getByRole("button", {
      name: "Send again",
      exact: true,
    }),
  ).toBeEnabled();
  await expect(
    page.getByRole("heading", {
      name: "We could not confirm whether this change was recorded. Send it again; it cannot be recorded twice.",
      exact: true,
    }),
  ).toBeFocused();
  const returnUrl = page.url();
  await (await settingsNavigation(page)).click();
  await expect(page.locator(".settings-panel")).toBeVisible();
  await showAccountActions(page);
  const signOut = page
    .getByRole("button", { name: "Sign out", exact: true })
    .or(page.getByRole("menuitem", { name: "Sign out", exact: true }));
  await expect(signOut).toBeEnabled();
  await signOut.click();
  const consent = page.getByRole("dialog", {
    name: "Discard these draft changes?",
  });
  await expect(consent).toBeVisible();
  await consent
    .getByRole("button", {
      name: "Keep editing",
      exact: true,
    })
    .click();
  await expect(consent).toHaveCount(0);
  await page.locator("[data-return-workspace]").click();
  await expect(page).toHaveURL(returnUrl);
  await expect(
    page.getByRole("button", {
      name: "Send again",
      exact: true,
    }),
  ).toBeEnabled();
  await page
    .getByRole("dialog")
    .getByRole("button", {
      name: "Close",
      exact: true,
    })
    .first()
    .click();
  const leave = page.getByRole("dialog", {
    name: "Discard these draft changes?",
    exact: true,
  });
  await expect(leave).toBeVisible();
  await leave
    .getByRole("button", {
      name: "Keep editing",
      exact: true,
    })
    .click();
  await expect(
    page.getByRole("button", {
      name: "Send again",
      exact: true,
    }),
  ).toBeEnabled();
  await page.unroute("**/api/operation.execute");
  await page.route("**/api/operation.execute", async (route) => {
    requests.push(route.request().postData());
    await route.continue();
  });
};
const expectUnknownOperation = async (page: Page) => {
  await expect(
    page.getByRole("heading", {
      name: "We could not confirm whether this change was recorded. Send it again; it cannot be recorded twice.",
      exact: true,
    }),
  ).toBeFocused();
  await expect(
    page.getByRole("button", {
      name: "Send again",
      exact: true,
    }),
  ).toHaveCount(1);
};
test("retries one lost accepted reply with the exact reviewed operation and bytes", async ({
  page,
}) => {
  await openAuthenticated(page);
  await openCase(page, `UNCERTAIN-${randomUUID().slice(0, 8)}`);
  await startClose(page);
  const previewed = page.waitForResponse((response) =>
    response.url().endsWith("/api/operation.preview"),
  );
  const identity = await reviewDraft(page);
  const original = (await previewed).request().postData();
  expect(original).not.toBeNull();
  const requests: (string | null)[] = [];
  let accepted: unknown;
  // The recovery scheduler has its own journeys. Hold this operation's passive
  // lookup until manual replay so its reply cannot interrupt either consent check.
  const lookupParked = Promise.withResolvers<void>();
  const releaseLookup = Promise.withResolvers<void>();
  page.once("close", () => {
    releaseLookup.resolve();
  });
  await page.route("**/api/operation.get", async (route) => {
    const request = route.request().postDataJSON() as { operationId?: string };
    if (request.operationId !== identity.operationId) {
      await route.continue();
      return;
    }
    lookupParked.resolve();
    await releaseLookup.promise;
    await route.abort("connectionfailed").catch(() => undefined);
  });
  await dropFirstReply(page, requests, (value) => {
    accepted = value;
  });
  await page.getByRole("dialog").locator("button[data-confirm-operation]").click();
  await expectUnknownOperation(page);
  const operationExecuteReply = accepted as ResponseFor<"operation.execute", "HUMAN">;
  if (operationExecuteReply.representation !== "HUMAN") {
    throw new Error("Expected an admitted accepted receipt.");
  }
  const first = operationExecuteReply.outcome;
  expect(first.kind).toBe("ACCEPTED");
  // Settings parks the same exact attempt; it does not authorize a replay or discard.
  const originalUrl = page.url();
  await (await settingsNavigation(page)).click();
  await expect(page).toHaveURL((url) => url.pathname === "/settings");
  await expect(page.locator(".settings-panel")).toBeVisible();
  await expect(
    page.getByRole("dialog", {
      name: "Discard these draft changes?",
    }),
  ).toHaveCount(0);
  await page.goBack();
  await expect(page).toHaveURL(originalUrl);
  await expect(page.locator(".settings-panel")).toHaveCount(0);
  expect(requests).toEqual([original]);
  await lookupParked.promise;
  await refuseRetryBeforeDispatch(page, requests);
  const replayed = page.waitForResponse((response) =>
    response.url().endsWith("/api/operation.execute"),
  );
  await page
    .getByRole("button", {
      name: "Send again",
      exact: true,
    })
    .click();
  const response = await replayed;
  const operationExecuteReply2 = (await response.json()) as ResponseFor<
    "operation.execute",
    "HUMAN"
  >;
  if (operationExecuteReply2.representation !== "HUMAN") {
    throw new Error("Expected an admitted replay receipt.");
  }
  const second = operationExecuteReply2.outcome;
  expect(second.kind).toBe("ALREADY_ACCEPTED");
  if (first.kind !== "ACCEPTED" || second.kind !== "ALREADY_ACCEPTED") {
    throw new Error("Expected accepted replay.");
  }
  await page.unroute("**/api/operation.get");
  releaseLookup.resolve();
  const { basis: firstBasis, ...acceptedIdentity } = first.document;
  const { basis: replayBasis, ...replayedIdentity } = second.document;
  if (
    firstBasis.kind !== "SNAPSHOT" ||
    replayBasis.kind !== "SNAPSHOT" ||
    second.document.subject.kind !== "RECEIPT"
  ) {
    throw new Error("Observed receipts required");
  }
  for (const document of [first.document, second.document]) {
    if (document.basis.kind !== "SNAPSHOT") {
      throw new Error("Receipt observation required");
    }
    const observed = document.screen.regions
      .flatMap((region) =>
        region.role === "DETAILS" && region.content.kind === "ENTRIES"
          ? region.content.entries
          : [],
      )
      .find((entry) => entry.key === "observedAt")?.value;
    expect(observed).toEqual({
      kind: "INSTANT",
      value: document.basis.observation.observedAt,
    });
  }
  const stableScreen = (document: HumanDocument) => ({
    ...document.screen,
    regions: document.screen.regions.map((region) =>
      region.role === "DETAILS" && region.content.kind === "ENTRIES"
        ? {
            ...region,
            content: {
              ...region.content,
              entries: region.content.entries.filter((entry) => entry.key !== "observedAt"),
            },
          }
        : region,
    ),
  });
  expect({
    ...replayedIdentity,
    screen: stableScreen(second.document),
  }).toEqual({
    ...acceptedIdentity,
    screen: stableScreen(first.document),
  });
  const { observedAt: firstObservedAt, ...acceptedBasis } = firstBasis.observation;
  const { observedAt: replayObservedAt, ...otherReplayBasis } = replayBasis.observation;
  expect(otherReplayBasis).toEqual(acceptedBasis);
  // ReceiptObservationTests owns fresh-snapshot time with an independently advanced server clock.
  // This transport oracle permits only that observation to advance, without extra RPCs or a client clock.
  expect(replayObservedAt).toMatch(/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{6}Z$/u);
  expect(Number.isFinite(Date.parse(replayObservedAt))).toBe(true);
  expect(replayObservedAt >= firstObservedAt).toBe(true);
  expect(operationExecuteReply2.operationId).toBe(identity.operationId);
  await expectCaseReadsSettled(page);
  const subject = await acceptedSubject(
    page,
    second.document.subject.operationId,
    observedAccess(response.request()),
  );
  expect(subject.kind === "CASE" ? subject.revision : null).toBe(2);
  expect(requests).toEqual([original, original, original]);
  await expect(page.locator("#case-detail-title")).toBeVisible();
});

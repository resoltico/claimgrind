import {
  installationActions,
  requesterLinks,
  activeRequester,
} from "../tests/support/human-requester.fixtures";
import { humanReadReply } from "../tests/support/human-read-reply.fixtures";

import type { DisplayLocale } from "../src/presentation/preferences";
import { writeFile } from "node:fs/promises";
import { expect, type Page } from "@playwright/test";
import { consumerContractIdentity } from "@contracts/client";
import { workViewsDocument } from "../tests/support/view-counts.fixtures";
export const presentationBasis = {
  observedAt: "2026-11-04T12:00:00.000000Z",
  businessDate: "2026-11-04",
  timeZone: "Etc/UTC",
};
export const captureCheckpoint = async (page: Page, path: string, resetScroll = true) => {
  if (resetScroll) {
    await page.evaluate(() => {
      window.scrollTo(0, 0);
    });
  }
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
  const camera = await page.context().newCDPSession(page);
  const result = await camera.send("Page.captureScreenshot", {
    format: "png",
    captureBeyondViewport: false,
  });
  await writeFile(path, Buffer.from(result.data, "base64"));
  await camera.detach();
};

type Violation = { directive: string; blocked: string };
type ProbeWindow = Window & { claimgrindPresentationCsp?: Violation[] };
export const observeRuntime = async (
  page: Page,
  expectedConsoleErrors: ReadonlyArray<RegExp> = [],
) => {
  const errors: string[] = [];
  const observedExpected = new Set<RegExp>();
  page.on("pageerror", (error) => {
    errors.push(error.message);
  });
  page.on("console", (message) => {
    if (message.type() === "error") {
      const allowed = expectedConsoleErrors.find((pattern) => pattern.test(message.text()));
      if (allowed === undefined) {
        errors.push(message.text());
      } else {
        observedExpected.add(allowed);
      }
    }
  });
  await page.addInitScript(() => {
    const scope = window as ProbeWindow;
    const violations: Violation[] = [];
    scope.claimgrindPresentationCsp = violations;
    document.addEventListener("securitypolicyviolation", (event) => {
      violations.push({
        directive: event.effectiveDirective,
        blocked: event.blockedURI,
      });
    });
  });
  return async () => {
    expect(errors).toEqual([]);
    for (const pattern of expectedConsoleErrors) {
      expect(observedExpected.has(pattern)).toBe(true);
    }
    expect(
      await page.evaluate(() => {
        const violations = (window as ProbeWindow).claimgrindPresentationCsp;
        if (violations === undefined) {
          throw new Error("E2E_CSP_OBSERVER_MISSING");
        }
        return violations;
      }),
    ).toEqual([]);
    expect(await page.locator("select").count()).toBe(0);
  };
};
export const observe = async (
  page: Page,
  authenticated = false,
  expectedConsoleErrors: ReadonlyArray<RegExp> = [],
) => {
  const clean = await observeRuntime(page, expectedConsoleErrors);
  await page.route("**/api/session", (route) =>
    route.fulfill({
      json: {
        outcome: {
          kind: "SUCCEEDED",
          view: { regions: [] },
          data: {
            authenticated,
            contractIdentity: consumerContractIdentity,
            antiforgeryToken: authenticated ? "synthetic-presentation" : null,
            sessionName: authenticated ? "a".repeat(64) : null,
          },
        },
      },
    }),
  );
  if (authenticated) {
    const basis = { ...presentationBasis, observedAt: "2026-11-04T00:00:00.000000Z" };
    await page.route("**/api/work.views", (route) =>
      route.fulfill({
        json: {
          ...humanReadReply("work.views", {
            ...workViewsDocument(),
            basis: { kind: "SNAPSHOT", observation: basis },
          }),
        },
      }),
    );
    await page.route("**/api/context", (route) =>
      route.fulfill({
        json: {
          ...humanReadReply("context", {
            ...activeRequester,
            screen: {
              regions: [
                {
                  role: "FACTS",
                  content: {
                    kind: "ENTRIES",
                    entries: [
                      {
                        key: "businessDate",
                        labelId: "label.businessDate",
                        prominence: "PRIMARY",
                        value: { kind: "DATE", value: "2026-11-04" },
                      },
                      {
                        key: "timeZone",
                        labelId: "label.timeZone",
                        prominence: "PRIMARY",
                        value: { kind: "TEXT", value: "Etc/UTC" },
                      },
                    ],
                  },
                },
              ],
            },
            actions: installationActions(["people.list", "people.grants", "people.history"]),
            links: requesterLinks(
              ["CASES", "PEOPLE", "OPERATIONS"],
              ["people.list", "people.grants", "people.history"],
            ),
            basis: { kind: "SNAPSHOT", observation: presentationBasis },
          }),
        },
      }),
    );
  }
  return clean;
};

export const seed = async (
  page: Page,
  options: {
    language?: "en" | "lv" | "ar" | "de";
    displayLocale?: DisplayLocale;
    mode?: "system" | "light" | "dark";
    accent?: "green" | "blue";
  } = {},
) => {
  await page.route("**/api/people.requests", (route) =>
    route.fulfill({
      json: {
        ...humanReadReply("people.requests", {
          screen: { regions: [] },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: { kind: "SNAPSHOT", observation: presentationBasis },
          disclosure: "CURRENT",
        }),
      },
    }),
  );
  await page.addInitScript((selected) => {
    if (localStorage.getItem("claimgrind.presentation.v1") !== null) {
      return;
    }
    localStorage.setItem(
      "claimgrind.presentation.v1",
      JSON.stringify({
        version: 1,
        language: selected.language ?? "en",
        displayLocale:
          selected.displayLocale ??
          ({ en: "en-GB", lv: "lv-LV", ar: "ar-EG", de: "de-DE" } as const)[
            selected.language ?? "en"
          ],
        mode: selected.mode ?? "system",
        accent: selected.accent ?? "green",
      }),
    );
  }, options);
};

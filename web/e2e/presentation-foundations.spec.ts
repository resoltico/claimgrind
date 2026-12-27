import type { RequesterDocument } from "../src/protocol/types";
import {
  installationActions,
  requesterLinks,
  activeRequester,
} from "../tests/support/human-requester.fixtures";
import { prefixedInputs } from "../tests/support/submission-inputs";
import {
  caseSubject,
  caseDocumentInput,
  caseIdentityScreen,
  registrationInputs,
} from "../tests/support/case-document.fixtures";
import { operationAffordance } from "../tests/support/affordances.fixtures";
import { pendingLookup } from "../tests/support/operation-lookup.fixtures";
import { humanReadReply } from "../tests/support/human-read-reply.fixtures";
import { humanReviewEnvelope } from "../tests/support/human-review-response.fixtures";

import { captureCheckpoint, observe, seed } from "./presentation-probe";
import { recoveryRecords } from "./recovery-storage";
import { ui } from "./localization-support";
import { writeFile } from "node:fs/promises";
import { casePath } from "../src/routing/routes";
import { timelineDocument, openedTimelineEntry } from "../tests/support/timeline-document.fixtures";
import {
  caseReference as fixtureReference,
  caseFields,
  operationId as entryOperationId,
} from "../tests/support/service-foundation.fixtures";
import { expect, test, type Page, type Locator } from "./fixtures";
import {
  presentationLanguageOptions,
  type RequestByEndpoint,
  type ResponseFor,
  type HumanDocument,
  type RegionRow,
} from "@contracts/client";
import { actorRefInput } from "../tests/support/inputs";
import { contrastRatio } from "../tests/support/themeContrast";
import {
  settledWorkspaceHeader,
  startPeopleCreation,
  chooseOption,
  settlePopupTriggerScroll,
  selectViewTab,
} from "./workspace-navigation";
import { expectAccessible, seedSignedOut } from "./session-helpers";
const presentationBasis = {
  observedAt: "2026-11-04T12:00:00.000000Z",
  businessDate: "2026-11-04",
  timeZone: "Etc/UTC",
};
const viewCountRegion = (role: "RESULTS" | "VIEW_COUNTS", rows: ReadonlyArray<RegionRow>) =>
  ({
    role,
    content: {
      kind: "TABLE",
      columns: [
        {
          key: "view",
          labelId: "label.views",
          prominence: "PRIMARY",
          joins: null,
          isMoney: false,
        },
        {
          key: "count",
          labelId: "label.total",
          prominence: "SECONDARY",
          joins: null,
          isMoney: false,
        },
      ],
      rows,
    },
  }) as const;
const expectChoiceInView = async (option: Locator) => {
  // Match the layout suite's one CSS pixel allowance for fractional scroll offsets.
  await expect
    .poll(() =>
      option.evaluate((element) => {
        const item = element.getBoundingClientRect();
        const clips = [
          element.closest('[role="listbox"]'),
          element.closest(".ui-select-popover"),
        ].map((parent) => parent!.getBoundingClientRect());
        return Math.max(
          0,
          Math.max(0, ...clips.map((rect) => rect.top)) - item.top,
          Math.max(0, ...clips.map((rect) => rect.left)) - item.left,
          item.bottom - Math.min(innerHeight, ...clips.map((rect) => rect.bottom)),
          item.right - Math.min(innerWidth, ...clips.map((rect) => rect.right)),
        );
      }),
    )
    .toBeLessThanOrEqual(1);
};
const signInSettings = async (page: Page) => {
  await seedSignedOut(page);
  await page.goto("/", {
    waitUntil: "commit",
  });
  await page.locator(".login-footer button.ui-button--secondary").click();
  await expect(page.getByRole("dialog")).toBeVisible();
};
const hexColor = (rgb: string, background?: string): string => {
  const components = /^rgba?\((\d+), (\d+), (\d+)(?:, ([\d.]+))?\)$/u.exec(rgb);
  if (components === null) {
    throw new Error("E2E_UNEXPECTED_COMPUTED_COLOR");
  }
  const alpha = Number(components[4] ?? 1);
  const channels = components.slice(1, 4).map(Number);
  if (alpha < 1) {
    if (background === undefined) {
      throw new Error("E2E_OPAQUE_BACKGROUND_REQUIRED");
    }
    const base = hexColor(background);
    channels.forEach((channel, index) => {
      channels[index] = Math.round(
        channel * alpha +
          Number.parseInt(base.slice(1 + index * 2, 3 + index * 2), 16) * (1 - alpha),
      );
    });
  }
  return `#${channels.map((channel) => channel.toString(16).padStart(2, "0")).join("")}`;
};
test("keeps presentation controls in Settings and applies persisted choices without API work", async ({
  page,
}) => {
  const clean = await observe(page);
  await seed(page);
  const requests: string[] = [];
  page.on("request", (request) => {
    const path = new URL(request.url()).pathname;
    if (path.startsWith("/api/") && path !== "/api/session") {
      requests.push(path);
    }
  });
  await seedSignedOut(page);
  await page.goto("/", {
    waitUntil: "commit",
  });
  await expect(page.locator('.login-card :is(input[type="radio"], [role="combobox"])')).toHaveCount(
    0,
  );
  const trigger = page.getByRole("button", {
    name: "Language & appearance · English",
    exact: true,
  });
  await trigger.click();
  const panel = page.locator(".settings-panel");
  await expect(panel.locator('input[name$="-language"]')).toHaveCount(
    presentationLanguageOptions.length,
  );
  expect(
    await panel
      .locator('input[name$="-language"]')
      .evaluateAll((radios) => radios.map((radio) => radio.getAttribute("value"))),
  ).toEqual(presentationLanguageOptions.map((option) => option.value));
  await expect(panel.locator('input[name$="-mode"]')).toHaveCount(3);
  await expect(panel.locator('input[name$="-accent"]')).toHaveCount(2);
  await expect(panel.locator('[aria-live="polite"]')).toBeEmpty();
  await chooseOption(
    page,
    panel.getByRole("combobox", {
      name: "Date and number format",
    }),
    "en-US",
  );
  await panel
    .getByRole("radio", {
      name: "Blue",
      exact: true,
    })
    .check();
  await panel
    .getByRole("radio", {
      name: "Dark",
      exact: true,
    })
    .check();
  await expect(page.locator("html")).toHaveAttribute("data-accent", "blue");
  await expect(page.locator("html")).toHaveAttribute("data-mode", "dark");
  await page.keyboard.press("Escape");
  await expect(trigger).toBeFocused();
  await page.reload();
  await page.locator(".login-footer button.ui-button--secondary").click();
  await expect(page.locator('.settings-panel [role="combobox"]')).toHaveAttribute("value", "en-US");
  await expect(page.locator('.settings-panel input[value="blue"]')).toBeChecked();
  await expect(page.locator('.settings-panel input[value="dark"]')).toBeChecked();
  expect(requests).toEqual([]);
  await expectAccessible(page);
  await clean();
});
test("select-only listbox supports keyboard search, commit, Escape and focus return under CSP @engine", async ({
  page,
}) => {
  const clean = await observe(page);
  await seed(page);
  await signInSettings(page);
  const picker = page.getByRole("combobox", {
    name: "Date and number format",
  });
  await picker.focus();
  await page.keyboard.press("End");
  await expect(page.getByRole("listbox")).toBeVisible();
  await expect(page.getByRole("option").last()).toBeFocused();
  await expectChoiceInView(page.getByRole("option").last());
  await page.keyboard.press("Escape");
  await expect(page.getByRole("listbox")).toHaveCount(0);
  await expect(picker).toBeFocused();
  await page.keyboard.press("ArrowDown");
  await expect(page.getByRole("listbox")).toBeVisible();
  await expect(page.getByRole("option").and(page.locator(":focus"))).toHaveCount(1);
  await page.keyboard.press("Escape");
  await expect(page.getByRole("listbox")).toHaveCount(0);
  await expect(picker).toBeFocused();
  await page.keyboard.press("Home");
  await expect(page.getByRole("listbox")).toBeVisible();
  await expect(page.getByRole("option").first()).toBeFocused();
  await expectChoiceInView(page.getByRole("option").first());
  await page.keyboard.type("Deutsch");
  await expect(
    page.getByRole("option", {
      name: "Deutsch — Deutschland",
    }),
  ).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(picker).toHaveAttribute("value", "de-DE");
  await expect(picker).toBeFocused();
  await page.keyboard.press("ArrowDown");
  await expect(page.getByRole("listbox")).toBeVisible();
  await expect(page.getByRole("option").and(page.locator(":focus"))).toHaveCount(1);
  await page.keyboard.press("Home");
  await expect(page.getByRole("option").first()).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(page.getByRole("listbox")).toHaveCount(0);
  await expect(picker).toHaveAttribute("value", "de-DE");
  await expect(picker).toBeFocused();
  await clean();
});
test("programmatic heading focus stays quiet after keyboard use and controls retain visible focus", async ({
  page,
}) => {
  const clean = await observe(page, true);
  await seed(page);
  await page.goto("/settings", {
    waitUntil: "commit",
  });
  const heading = page.getByRole("heading", {
    name: "Settings",
    exact: true,
  });
  await expect(heading).toBeFocused();
  await page.keyboard.press("Tab");
  await heading.focus();
  await expect(heading).toHaveCSS("outline-style", "none");
  const picker = page.getByRole("combobox", {
    name: "Date and number format",
  });
  await picker.focus();
  await page.keyboard.press("ArrowDown");
  await page.keyboard.press("Escape");
  await expect(picker).toHaveCSS("outline-width", "2px");
  await expect(picker).toHaveCSS("outline-offset", "2px");
  await clean();
});
test("Settings keeps the format preview and accent cards within the page at 320px and 200% text", async ({
  page,
}) => {
  const clean = await observe(page, true);
  await seed(page, {
    language: "lv",
    mode: "dark",
    accent: "blue",
  });
  await page.setViewportSize({
    width: 320,
    height: 900,
  });
  await page.goto("/settings", {
    waitUntil: "commit",
  });
  await expect(page.locator(".settings-panel")).toBeVisible();
  await settledWorkspaceHeader(page);
  await page.evaluate(() => {
    document.documentElement.style.fontSize = "200%";
  });
  await expect(page.locator("html")).toHaveCSS("font-size", "32px");
  await page.evaluate(async () => {
    await document.fonts.ready;
  });
  const previewOverflow = await page
    .locator(".settings-preview")
    .evaluate((preview) => preview.scrollWidth - preview.clientWidth);
  expect(previewOverflow).toBeLessThanOrEqual(1);
  const overflow = await page.evaluate(() => {
    const cards = [...document.querySelectorAll<HTMLElement>(".accent-card")];
    return {
      document: document.documentElement.scrollWidth - document.documentElement.clientWidth,
      cards: cards.map((card) => {
        const bound = card.getBoundingClientRect();
        return [...card.querySelectorAll<HTMLElement>("*")].some((child) => {
          const rect = child.getBoundingClientRect();
          return rect.left < bound.left - 1 || rect.right > bound.right + 1;
        });
      }),
    };
  });
  expect(overflow.document).toBeLessThanOrEqual(1);
  expect(overflow.cards).toEqual([false, false]);
  await clean();
});
for (const language of ["en", "lv", "ar"] as const) {
  test(`sign-in Settings dialog keeps choices and accents visible at 320px and 200% text in ${language}`, async ({
    page,
  }) => {
    const clean = await observe(page);
    await seed(page, {
      language,
    });
    await page.setViewportSize({
      width: 320,
      height: 900,
    });
    await signInSettings(page);
    await page.evaluate(() => {
      document.documentElement.style.fontSize = "200%";
    });
    const picker = page.locator('.settings-panel [role="combobox"][id$="-format"]');
    await settlePopupTriggerScroll(picker);
    await picker.focus();
    await page.keyboard.press("End");
    await expect(page.getByRole("option").last()).toBeFocused();
    await expectChoiceInView(page.getByRole("option").last());
    await page.keyboard.press("Home");
    await expect(page.getByRole("option").first()).toBeFocused();
    await expectChoiceInView(page.getByRole("option").first());
    await page.keyboard.press("Escape");
    await page.locator(".settings-accents").scrollIntoViewIfNeeded();
    const bounds = await page.locator(".accent-card").evaluateAll((cards) =>
      cards.map((card) => {
        const bound = card.getBoundingClientRect();
        return [...card.querySelectorAll("*")].every((child) => {
          const rect = child.getBoundingClientRect();
          return rect.left >= bound.left - 1 && rect.right <= bound.right + 1;
        });
      }),
    );
    expect(bounds).toEqual([true, true]);
    await clean();
  });
}
for (const language of ["en", "ar"] as const) {
  for (const width of [320, 800, 1440]) {
    test(`shell uses the adopted navigation without overflow at ${width}px in ${language}`, async ({
      page,
    }) => {
      const clean = await observe(page, true);
      await seed(page, {
        language,
      });
      await page.setViewportSize({
        width,
        height: 900,
      });
      await page.goto("/settings", {
        waitUntil: "commit",
      });
      await expect(page.locator(".settings-panel")).toBeVisible();
      if (width === 320) {
        await page.evaluate(() => {
          document.documentElement.style.fontSize = "200%";
        });
      }
      const mobile = width === 320;
      await expect(page.locator(".workspace-mobile-tabs")).toHaveCount(mobile ? 1 : 0);
      const sidebar = page.locator(".workspace-sidebar nav");
      if (mobile) {
        await expect(sidebar).toBeHidden();
      } else {
        await expect(sidebar).toBeVisible();
      }
      await expect(page.locator('nav a[href="/recovery"]')).toHaveCount(0);
      if (mobile) {
        await expect(
          page.locator(".workspace-mobile-tabs :is(a, button):not(:has(svg))"),
        ).toHaveCount(0);
        const trigger = page.locator("#workspace-more");
        await trigger.press("Enter");
        const sheet = page.locator(".shell-more");
        await expect(sheet.locator('a[href="/recovery"]')).toBeVisible();
        await expect(sheet.locator(":is(a, button):not(:has(svg))")).toHaveCount(0);
        await expect(sheet.locator(".shell-business-date")).toBeVisible();
        await page.keyboard.press("Escape");
        await expect(trigger).toBeFocused();
        await expect(sheet).toBeHidden();
      } else {
        await expect(page.locator(".shell-footer .shell-business-date")).toBeVisible();
        await page.locator("#workspace-account").press("Enter");
        await expect(page.locator('[data-menu-item="recovery"]')).toBeVisible();
        await page.keyboard.press("Escape");
      }
      const overflow = await page.evaluate(() => ({
        document: document.documentElement.scrollWidth > document.documentElement.clientWidth,
        main:
          document.querySelector("main")!.getBoundingClientRect().right >
          document.documentElement.clientWidth + 1,
      }));
      expect(overflow).toEqual({
        document: false,
        main: false,
      });
      await expectAccessible(page);
      await clean();
    });
  }
}
for (const language of ["de", "ar"] as const) {
  test(`compact keyboard Back restores the More trigger in ${language} @engine`, async ({
    page,
  }) => {
    await observe(page, true);
    await seed(page, { language });
    await page.setViewportSize({ width: 320, height: 900 });
    await page.route("**/api/case.list", (route) =>
      route.fulfill({
        json: humanReadReply("case.list", {
          screen: { regions: [] },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: { kind: "SNAPSHOT", observation: presentationBasis },
          disclosure: "CURRENT",
        }),
      }),
    );
    await page.goto("/cases?view=ALL");
    await expect(page.locator("html")).toHaveAttribute("lang", language);
    const menu = page.locator(".shell-more");
    const trigger = page.locator("#workspace-more");
    const recovery = menu.locator('a[href="/recovery"]');
    await trigger.press("Enter");
    await expect(recovery).toBeVisible();
    await recovery.press("Enter");
    const heading = page.getByRole("heading", { name: ui(language, "ui.recovery"), exact: true });
    await expect(heading).toBeFocused();
    await expect(recovery).toBeHidden();
    await page.goBack();
    await expect(page).toHaveURL(/\/cases\?view=ALL$/u);
    await expect(trigger).toBeFocused();
    await expect(menu).toBeHidden();
    if (language === "de") {
      await trigger.press("Enter");
      const [newTab] = await Promise.all([
        page.context().waitForEvent("page"),
        recovery.click({ modifiers: ["ControlOrMeta"] }),
      ]);
      try {
        await newTab.waitForURL(/\/recovery$/u);
        await expect(page).toHaveURL(/\/cases\?view=ALL$/u);
      } finally {
        await newTab.close();
      }
    }
  });
}

test("a busy read waits for Retry-After and retries under CSP", async ({ page, browserName }) => {
  // Chromium/WebKit report the injected HTTP error in console; Firefox does not.
  const expectedConsole =
    browserName === "firefox" ? [] : [/server responded with a status of 429/u];
  const clean = await observe(page, true, expectedConsole);
  await seed(page);
  let dispatches = 0;
  await page.clock.install();
  await page.route("**/api/context", (route) => {
    dispatches += 1;
    if (dispatches === 1) {
      return route.fulfill({
        status: 429,
        headers: {
          "Retry-After": "1",
        },
        json: {
          hostFailure: {
            code: "RATE_LIMITED",
            phase: "NOT_STARTED",
          },
        },
      });
    }
    return route.fulfill({
      json: {
        ...humanReadReply("context", {
          ...activeRequester,
          actions: installationActions([]),
          links: requesterLinks([], []),
          basis: {
            kind: "SNAPSHOT",
            observation: presentationBasis,
          },
        }),
      },
    });
  });
  await page.goto("/settings", {
    waitUntil: "commit",
  });
  await expect.poll(() => dispatches).toBe(1);
  await page.clock.runFor(250);
  expect(dispatches).toBe(1);
  await page.clock.runFor(1500);
  await expect.poll(() => dispatches).toBe(2);
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await page
    .getByRole("radio", {
      name: "Blue",
      exact: true,
    })
    .check();
  await expect(page.locator("html")).toHaveAttribute("data-accent", "blue");
  await expect(page.getByRole("alert")).toHaveCount(0);
  await clean();
});
test("renders core view ordering, counts and row semantics without reconstructing predicates", async ({
  page,
}) => {
  const clean = await observe(page, true);
  await seed(page);
  const basis = {
    observedAt: "2026-11-04T00:00:00.000000Z",
    businessDate: "2026-11-04",
    timeZone: "Etc/UTC",
  };
  const queueViewRows = [
    {
      key: "overdue",
      link: { endpoint: "case.list", input: { view: "OVERDUE", limit: 20 } },
      values: [
        { kind: "MESSAGE", messageId: "view.OVERDUE.label" },
        { kind: "COUNT", value: 7 },
      ],
    },
    {
      key: "attention",
      link: { endpoint: "case.list", input: { view: "NEEDS_ATTENTION", limit: 20 } },
      values: [
        { kind: "MESSAGE", messageId: "view.NEEDS_ATTENTION.label" },
        { kind: "COUNT", value: 2 },
      ],
    },
  ] as const satisfies ReadonlyArray<RegionRow>;
  await page.route("**/api/work.views", (route) =>
    route.fulfill({
      json: {
        ...humanReadReply("work.views", {
          screen: {
            regions: [
              viewCountRegion(
                "RESULTS",
                queueViewRows.map((row) => ({
                  ...row,
                  values: [row.values[0], { kind: "COUNT", value: 0 }],
                })),
              ),
            ],
          },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: {
            kind: "SNAPSHOT",
            observation: basis,
          },
          disclosure: "CURRENT",
        }),
      },
    }),
  );
  const requests: unknown[] = [];
  await page.route("**/api/case.list", (route) => {
    requests.push(route.request().postDataJSON());
    return route.fulfill({
      json: humanReadReply("case.list", {
        screen: {
          regions: [
            viewCountRegion("VIEW_COUNTS", queueViewRows),
            {
              role: "RESULTS",
              content: {
                kind: "TABLE",
                columns: [
                  {
                    key: "caseReference",
                    labelId: "field.caseReference.label",
                    prominence: "PRIMARY",
                    joins: null,
                    isMoney: false,
                  },
                  {
                    key: "headline",
                    labelId: "label.overview",
                    prominence: "PRIMARY",
                    joins: null,
                    isMoney: false,
                  },
                  {
                    key: "action",
                    labelId: "field.reminderAction.label",
                    prominence: "PRIMARY",
                    joins: null,
                    isMoney: false,
                  },
                  {
                    key: "person",
                    labelId: "field.responsibleActor.label",
                    prominence: "PRIMARY",
                    joins: null,
                    isMoney: false,
                  },
                ],
                rows: [
                  {
                    key: "20000000-0000-4000-8000-000000000001",
                    link: {
                      endpoint: "case.get",
                      input: {
                        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
                      },
                    },
                    values: [
                      {
                        kind: "REFERENCE",
                        value: fixtureReference,
                      },
                      {
                        kind: "STATE",
                        vocabulary: "headline",
                        token: "PAYABLE_COVERED",
                      },
                      {
                        kind: "TEXT",
                        value: "Core next reminder",
                      },
                      {
                        kind: "ACTOR",
                        value: actorRefInput({
                          displayName: {
                            kind: "NAMED",
                            value: "Responsible profile",
                          },
                        }),
                      },
                    ],
                  },
                ],
              },
            },
            {
              role: "FACTS",
              titleId: "label.exactReference",
              content: {
                kind: "ENTRIES",
                entries: [
                  {
                    key: "exactReference",
                    labelId: "field.caseReference.label",
                    prominence: "PRIMARY",
                    value: { kind: "REFERENCE", value: fixtureReference },
                  },
                ],
              },
            },
          ],
        },
        subject: { kind: "LIST" },
        actions: [],
        links: [],
        history: null,
        nextCursor: null,
        basis: {
          kind: "SNAPSHOT",
          observation: basis,
        },
        disclosure: "CURRENT",
      }),
    });
  });
  await page.route("**/api/case.summary", (route) =>
    route.fulfill({
      json: {
        ...humanReadReply("case.summary", {
          screen: {
            regions: [
              {
                role: "TOTALS",
                content: {
                  kind: "ENTRIES",
                  entries: [
                    {
                      key: "total",
                      labelId: "label.total",
                      prominence: "PRIMARY",
                      value: {
                        kind: "COUNT",
                        value: 1,
                      },
                    },
                  ],
                },
              },
            ],
          },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: {
            kind: "SNAPSHOT",
            observation: basis,
          },
          disclosure: "CURRENT",
        }),
      },
    }),
  );
  await page.goto("/cases", {
    waitUntil: "commit",
  });
  await expect(page).toHaveURL(/\/cases\?view=NEEDS_ATTENTION$/u);
  const views = page
    .getByRole("tablist", {
      name: "Case view",
    })
    .getByRole("tab");
  await expect(views).toHaveText(["Overdue 7", "Needs attention 2"]);
  await expect(views.last()).toHaveAttribute("aria-selected", "true");
  await expect(page.locator(".table-view tbody")).toContainText("Payment covered");
  await expect(page.locator(".table-view tbody")).toContainText("Core next reminder");
  await expect(page.locator(".table-view tbody")).toContainText("Responsible profile");
  await expect(page.getByRole("button", { name: "Find a case", exact: true })).toBeVisible();
  expect(requests).toEqual([
    {
      traversal: "KEEP_POSITION",
      limit: 50,
      view: "NEEDS_ATTENTION",
    },
  ]);
  await expectAccessible(page);
  await clean();
});
test("shell case creation returns to the captured core view and focus without sending a mutation", async ({
  page,
}) => {
  const clean = await observe(page, true);
  await seed(page);
  await page.route("**/api/context", (route) =>
    route.fulfill({
      json: {
        ...humanReadReply("context", {
          ...activeRequester,
          actions: installationActions(["case.open"]),
          links: requesterLinks(["CASES"], ["case.open"]),
          basis: {
            kind: "SNAPSHOT",
            observation: presentationBasis,
          },
        }),
      },
    }),
  );
  const basis = {
    observedAt: "2026-11-04T00:00:00.000000Z",
    businessDate: "2026-11-04",
    timeZone: "Etc/UTC",
  };
  await page.route("**/api/case.list", (route) =>
    route.fulfill({
      json: {
        ...humanReadReply("case.list", {
          screen: {
            regions: [],
          },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: {
            kind: "SNAPSHOT",
            observation: basis,
          },
          disclosure: "CURRENT",
        }),
      },
    }),
  );
  await page.route("**/api/case.summary", (route) =>
    route.fulfill({
      json: {
        ...humanReadReply("case.summary", {
          screen: {
            regions: [
              {
                role: "TOTALS",
                content: {
                  kind: "ENTRIES",
                  entries: [
                    {
                      key: "total",
                      labelId: "label.total",
                      prominence: "PRIMARY",
                      value: {
                        kind: "COUNT",
                        value: 0,
                      },
                    },
                  ],
                },
              },
            ],
          },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: {
            kind: "SNAPSHOT",
            observation: basis,
          },
          disclosure: "CURRENT",
        }),
      },
    }),
  );
  const writes: string[] = [];
  page.on("request", (request) => {
    if (/\/api\/operation\.(?:preview|execute)$/u.test(new URL(request.url()).pathname)) {
      writes.push(request.url());
    }
  });
  await page.goto("/cases?view=ALL&q=remember&order=RECENT", {
    waitUntil: "commit",
  });
  const origin = page.locator("#open-case");
  await expect(origin).toBeVisible();
  await expect(
    page.getByRole("button", {
      name: "Open a case",
      exact: true,
    }),
  ).toHaveCount(0);
  await origin.click();
  await expect(
    page.getByRole("heading", {
      name: "Open a case",
      exact: true,
    }),
  ).toBeVisible();
  await page
    .getByRole("dialog")
    .getByRole("button", {
      name: "Close",
      exact: true,
    })
    .first()
    .click();
  await expect(page).toHaveURL(/\/cases\?view=ALL&q=remember&order=RECENT$/u);
  await expect(origin).toBeFocused();
  expect(writes).toEqual([]);
  await clean();
});
test("reminder views keep URL state and leave implicit state predicates to the core", async ({
  page,
}) => {
  const clean = await observe(page, true);
  await seed(page);
  const requests: unknown[] = [];
  const forbidden: string[] = [];
  page.on("request", (request) => {
    if (new URL(request.url()).pathname === "/api/work.overview") {
      forbidden.push(request.url());
    }
  });
  await page.route("**/api/reminder.list", (route) => {
    requests.push(route.request().postDataJSON());
    return route.fulfill({
      json: {
        ...humanReadReply("reminder.list", {
          screen: {
            regions: [
              viewCountRegion("VIEW_COUNTS", [
                {
                  key: "pending",
                  prominence: "PRIMARY",
                  link: { endpoint: "reminder.list", input: { view: "PENDING", limit: 50 } },
                  values: [
                    { kind: "MESSAGE", messageId: "view.PENDING.label" },
                    { kind: "COUNT", value: 4 },
                  ],
                },
                {
                  key: "completed",
                  prominence: "SECONDARY",
                  link: { endpoint: "reminder.list", input: { view: "COMPLETED", limit: 50 } },
                  values: [
                    { kind: "MESSAGE", messageId: "view.COMPLETED.label" },
                    { kind: "COUNT", value: 0 },
                  ],
                },
              ]),
            ],
          },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: {
            kind: "SNAPSHOT",
            observation: {
              observedAt: "2026-11-04T00:00:00.000000Z",
              businessDate: "2026-11-04",
              timeZone: "Etc/UTC",
            },
          },
          disclosure: "CURRENT",
        }),
      },
    });
  });
  await page.goto("/reminders?view=COMPLETED&q=literal", {
    waitUntil: "commit",
  });
  const completed = page.getByRole("tab", {
    name: "Completed 0",
    exact: true,
  });
  await expect(completed).toHaveAttribute("aria-selected", "true");
  await expect.poll(() => requests.length).toBe(1);
  const filter = page.getByRole("searchbox", { name: "Filter this view", exact: true });
  await filter.fill("unsubmitted filter");
  await completed.focus();
  await page.keyboard.press("ArrowLeft");
  await expect(
    page.getByRole("tab", {
      name: "Pending 4",
      exact: true,
    }),
  ).toBeFocused();
  expect(requests).toHaveLength(1);
  await page.keyboard.press("Home");
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(/\/reminders\?view=PENDING&q=literal$/u);
  await expect.poll(() => requests.length).toBe(2);
  expect(requests).toEqual([
    {
      view: "COMPLETED",
      text: "literal",
      traversal: "KEEP_POSITION",
      limit: 50,
    },
    {
      view: "PENDING",
      text: "literal",
      traversal: "KEEP_POSITION",
      limit: 50,
    },
  ]);
  await expect(filter).toHaveValue("unsubmitted filter");
  expect(forbidden).toEqual([]);
  await expectAccessible(page);
  await clean();
});
const engine = process.env["CLAIMGRIND_WEB_E2E_ENGINE"] ?? "chromium";
if (engine === "chromium") {
  for (const accent of ["green", "blue"] as const) {
    for (const mode of ["light", "dark"] as const) {
      test(`OS contrast modes preserve ${accent}-${mode} control boundaries and focus`, async ({
        page,
      }) => {
        const clean = await observe(page);
        await seed(page, {
          accent,
          mode,
        });
        await page.emulateMedia({
          contrast: "more",
        });
        await signInSettings(page);
        const picker = page.getByRole("combobox", {
          name: "Date and number format",
        });
        const more = await picker.evaluate((element) => {
          const style = getComputedStyle(element);
          const panel = element.closest(".settings-panel")!;
          return {
            border: style.borderTopColor,
            background: style.backgroundColor,
            preview: getComputedStyle(panel.querySelector(".settings-preview")!).color,
            primary: getComputedStyle(panel).color,
          };
        });
        expect(more.preview).toBe(more.primary);
        expect(
          contrastRatio(hexColor(more.border), hexColor(more.background)),
        ).toBeGreaterThanOrEqual(3);
        await page.emulateMedia({
          contrast: "no-preference",
          forcedColors: "active",
        });
        await picker.focus();
        await page.keyboard.press("ArrowDown");
        await page.keyboard.press("Escape");
        await expect(picker).toBeFocused();
        await expect(picker).toHaveCSS("outline-width", "2px");
        const forced = await picker.evaluate((element) => {
          const style = getComputedStyle(element);
          return {
            border: style.borderTopColor,
            background: style.backgroundColor,
            borderStyle: style.borderTopStyle,
            focus: style.outlineColor,
            focusWidth: style.outlineWidth,
          };
        });
        expect(forced.borderStyle).toBe("solid");
        expect(forced.focusWidth).toBe("2px");
        expect(
          contrastRatio(hexColor(forced.border), hexColor(forced.background)),
        ).toBeGreaterThanOrEqual(3);
        expect(
          contrastRatio(hexColor(forced.focus, forced.background), hexColor(forced.background)),
        ).toBeGreaterThanOrEqual(3);
        await clean();
      });
    }
  }
}
for (const language of ["en", "ar"] as const) {
  test(`canonical timeline renders supplied money changes and names in ${language} under CSP`, async ({
    page,
    browserName,
  }, testInfo) => {
    const clean = await observe(page, true);
    await seed(page, {
      language,
      accent: language === "ar" ? "blue" : "green",
      mode: language === "ar" ? "dark" : "light",
    });
    await page.setViewportSize({
      width: language === "ar" ? 390 : 1440,
      height: language === "ar" ? 844 : 1000,
    });
    const basis = {
      observedAt: "2026-11-04T12:00:00.000000Z",
      businessDate: "2026-11-04",
      timeZone: "Etc/UTC",
    };
    const target = {
      kind: "ID" as const,
      caseId: "20000000-0000-4000-8000-000000000001",
    };
    const current = {
      ...caseDocumentInput(
        { subject: { ...caseSubject, caseId: target.caseId }, history: "FULL" },
        {
          regions: [
            ...caseIdentityScreen.regions,
            {
              role: "PROGRESS",
              content: {
                kind: "STAGES",
                current: "OPENED",
                steps: [
                  {
                    stage: "OPENED",
                    reached: true,
                    date: "2026-09-01",
                    value: {
                      kind: "MONEY",
                      amount: "12.34",
                      currency: "EUR",
                      displayScale: 2,
                    },
                  },
                  {
                    stage: "DECIDED",
                    reached: false,
                    date: null,
                    value: null,
                  },
                  {
                    stage: "PAID",
                    reached: false,
                    date: null,
                    value: null,
                  },
                  {
                    stage: "CLOSED",
                    reached: false,
                    date: null,
                    value: null,
                  },
                ],
              },
            },
          ],
        },
      ),
      basis: {
        kind: "SNAPSHOT" as const,
        observation: basis,
      },
    };
    await page.route("**/api/case.get", (route) =>
      route.fulfill({
        json: humanReadReply("case.get", current),
      }),
    );
    let reads = 0;
    await page.route("**/api/case.timeline", (route) => {
      reads += 1;
      const input = route.request().postDataJSON() as {
        filter?: string;
      };
      const entry = {
        ...openedTimelineEntry,
        summary: {
          messageId: "task.case.open.activity",
          arguments: [],
        },
        highlights: [
          {
            titleId: "field.payableAmount.label",
            entries: [
              {
                key: "before",
                labelId: "label.before",
                prominence: "SECONDARY" as const,
                value: {
                  kind: "MONEY" as const,
                  amount: "150000",
                  currency: "JPY",
                  displayScale: 0,
                },
              },
              {
                key: "after",
                labelId: "label.after",
                prominence: "PRIMARY" as const,
                value: {
                  kind: "MONEY" as const,
                  amount: "1234.56",
                  currency: "EUR",
                  displayScale: 3,
                },
              },
            ],
          },
        ],
        details: [
          {
            titleId: "label.technicalDetails",
            entries: [
              {
                key: "operationId",
                labelId: "field.operationId.label",
                prominence: "DETAIL" as const,
                value: {
                  kind: "IDENTIFIER" as const,
                  value: entryOperationId,
                },
              },
            ],
          },
        ],
      };
      const workEntry = {
        ...entry,
        summary: {
          messageId: "timeline.event.handlingSummaryAdded",
          arguments: [],
        },
        highlights: [
          {
            titleId: "field.handlingSummary.label",
            entries: [
              {
                key: "after",
                labelId: "label.after",
                prominence: "PRIMARY" as const,
                value: {
                  kind: "NARRATIVE" as const,
                  value: "Core work change",
                },
              },
            ],
          },
        ],
      };
      return route.fulfill({
        json: humanReadReply("case.timeline", {
          ...timelineDocument([input.filter === "WORK" ? workEntry : entry]),
          basis: {
            kind: "SNAPSHOT",
            observation: basis,
          },
        }),
      });
    });
    const retired: string[] = [];
    page.on("request", (request) => {
      if (/\/api\/case\.(?:history|activity)$/u.test(request.url())) {
        retired.push(request.url());
      }
    });
    await page.goto(casePath(target.caseId), {
      waitUntil: "commit",
    });
    await expect(
      page.getByText("Timeline recorder", {
        exact: true,
      }),
    ).toBeVisible();
    await expect(page.locator(".case-stage-list > li")).toHaveCount(4);
    await expect(page.locator(".case-stage-list > li").first().locator("time")).toHaveAttribute(
      "datetime",
      "2026-09-01",
    );
    const timeline = page.locator(".case-timeline-panel");
    await expect(timeline.locator(".region-timeline > li")).toHaveCount(1);
    await expect(timeline).toContainText("Timeline recorder");
    await timeline
      .getByRole("button", { name: ui(language, "ui.viewDetails"), exact: true })
      .click();
    const details = page.getByRole("dialog", { name: ui(language, "ui.viewDetails"), exact: true });
    await expect(details).toContainText(entryOperationId);
    await details
      .getByRole("button", { name: ui(language, "ui.close"), exact: true })
      .first()
      .click();
    expect(reads).toBe(1);
    expect(retired).toEqual([]);
    await expectAccessible(page);
    await clean();
    const workLabel = ui(language, "timelineFilter.WORK.label");
    const workFilter = timeline.getByRole("tab", { name: workLabel, exact: true });
    await selectViewTab(timeline, workLabel, ui(language, "ui.moreViews"));
    await expect(timeline).toContainText(ui(language, "timeline.event.handlingSummaryAdded"));
    expect(reads).toBe(2);
    await page.setViewportSize({
      width: language === "en" ? 390 : 1440,
      height: 900,
    });
    await expect(timeline).toContainText(ui(language, "timeline.event.handlingSummaryAdded"));
    await expect(workFilter).toHaveAttribute("aria-selected", "true");
    await expect.poll(() => reads).toBe(2);
    await page.setViewportSize({
      width: language === "ar" ? 390 : 1440,
      height: language === "ar" ? 844 : 1000,
    });
    await expect(timeline).toContainText(ui(language, "timeline.event.handlingSummaryAdded"));
    await expect(workFilter).toHaveAttribute("aria-selected", "true");
    await expect.poll(() => reads).toBe(2);
    await expectAccessible(page);
    await clean();
    if (browserName === "chromium") {
      await page.evaluate(() => {
        window.scrollTo(0, 0);
      });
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
      await clean();
      const camera = await page.context().newCDPSession(page);
      const capture = await camera.send("Page.captureScreenshot", {
        format: "png",
        captureBeyondViewport: false,
      });
      const path = testInfo.outputPath(`case-timeline-${language}.png`);
      await writeFile(path, Buffer.from(capture.data, "base64"));
      await testInfo.attach("case-timeline", {
        path,
        contentType: "image/png",
      });
      await camera.detach();
    }
  });
}
for (const kind of ["NOT_REGISTERED", "NO_ROLES", "DISABLED"] as const) {
  test(`caller-owned ${kind} access state does not launch resource reads under CSP`, async ({
    page,
  }) => {
    const clean = await observe(page, true);
    await seed(page);
    const requester: HumanDocument = {
      screen: {
        regions: [
          {
            role: "IDENTITY",
            content: {
              kind: "ENTRIES",
              entries: [
                {
                  key: "guidance",
                  labelId: "label.details",
                  prominence: "PRIMARY",
                  value: {
                    kind: "TEXT",
                    value: "Core caller-owned access guidance",
                  },
                },
              ],
            },
          },
        ],
      },
      subject: {
        kind: "REQUESTER",
        state: kind,
        authorityVersion: null,
        installationId: kind === "NO_ROLES" ? "90000000-0000-4000-8000-000000000001" : null,
        actorId: kind === "NOT_REGISTERED" ? null : "10000000-0000-4000-8000-000000000001",
      },
      actions: [],
      links: [],
      history: null,
      nextCursor: null,
      basis: {
        kind: "UNAVAILABLE",
      },
      disclosure: "CURRENT",
    };
    await page.route("**/api/context", (route) =>
      route.fulfill({
        json: humanReadReply("context", requester),
      }),
    );
    const resources: string[] = [];
    page.on("request", (request) => {
      if (/\/api\/(?:case|reminder|people)\./u.test(request.url())) {
        resources.push(request.url());
      }
    });
    await page.goto("/cases", {
      waitUntil: "commit",
    });
    await expect(
      page.getByRole("heading", {
        level: 1,
      }),
    ).toBeVisible();
    await expect(
      page.getByRole("button", {
        name: "Sign out",
        exact: true,
      }),
    ).toBeVisible();
    expect(resources).toEqual([]);
    await expect(page.getByText("Core caller-owned access guidance")).toBeVisible();
    await expect(page.getByText("Unused IdP hint")).toHaveCount(0);
    await expectAccessible(page);
    await clean();
  });
}
test("same-requester access loss keeps only the operation identity for authorized recovery under CSP", async ({
  page,
}) => {
  const clean = await observe(page, true);
  await seed(page);
  const active: RequesterDocument = {
    ...activeRequester,
    actions: installationActions(
      [
        "people.admit",
        "people.list",
        "people.grants",
        "people.history",
        "people.requests",
        "people.requests.dismiss",
      ],
      "https://issuer.example/",
    ),
    links: requesterLinks(
      ["PEOPLE", "OPERATIONS"],
      [
        "people.admit",
        "people.list",
        "people.grants",
        "people.history",
        "people.requests",
        "people.requests.dismiss",
      ],
    ),
    basis: {
      kind: "SNAPSHOT",
      observation: presentationBasis,
    },
  };
  let hasAccess = true;
  await page.route("**/api/context", (route) =>
    route.fulfill({
      json: {
        ...humanReadReply(
          "context",
          hasAccess
            ? active
            : {
                screen: {
                  regions: [
                    {
                      role: "IDENTITY",
                      titleId: "label.accessPending",
                      content: { kind: "ENTRIES", entries: [] },
                    },
                  ],
                },
                subject: {
                  kind: "REQUESTER",
                  state: "NO_ROLES",
                  authorityVersion: null,
                  installationId: active.subject.installationId,
                  actorId: active.subject.actorId,
                },
                actions: [],
                links: [],
                history: null,
                nextCursor: null,
                basis: {
                  kind: "UNAVAILABLE",
                },
                disclosure: "CURRENT",
              },
        ),
      },
    }),
  );
  await page.route("**/api/people.list", (route) =>
    route.fulfill({
      json: {
        ...humanReadReply("people.list", {
          screen: {
            regions: [],
          },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: {
            kind: "SNAPSHOT",
            observation: presentationBasis,
          },
          disclosure: "CURRENT",
        }),
      },
    }),
  );
  await page.route("**/api/operation.preview", (route) => {
    const operationPreviewRequest = route
      .request()
      .postDataJSON() as RequestByEndpoint["operation.preview"];
    if (
      operationPreviewRequest.binding.kind !== "PEOPLE" ||
      operationPreviewRequest.task !== "people.admit"
    ) {
      throw new Error("Expected the browser's real registration preview request.");
    }
    return route.fulfill({
      json: humanReviewEnvelope(
        operationPreviewRequest,
        {
          target: {
            kind: "PEOPLE",
            actorId: null,
            scope: {
              kind: "INSTALLATION",
            },
          },
          confirmation: {
            kind: "PRINCIPAL",
            confirmationText: "retained-person",
          },
        },
        presentationBasis,
        {
          regions: [],
        },
        {
          changes: [],
        },
      ),
    });
  });
  const bytes: string[] = [];
  const authorizedLookups: string[] = [];
  // Lookup shares this journey's synthetic requester/session instead of hitting the real host.
  await page.route("**/api/operation.get", (route) => {
    const operationGetRequest = route
      .request()
      .postDataJSON() as RequestByEndpoint["operation.get"];
    if (hasAccess) {
      authorizedLookups.push(operationGetRequest.operationId);
    }
    return route.fulfill({
      json: hasAccess
        ? pendingLookup(operationGetRequest.operationId).value
        : {
            representation: "HUMAN",
            operationId: operationGetRequest.operationId,
            outcome: {
              kind: "REJECTED",
              rejection: {
                kind: "REFUSED",
                advice: {
                  message: {
                    messageId: "diagnostic.RESOURCE_UNAVAILABLE",
                    arguments: [],
                  },
                  action: "ASK_FOR_ACCESS",
                },
              },
            },
          },
    });
  });
  // Registering an Owner needs an approval. The window for it comes back at once, as after a sign-in.
  const approvals: string[] = [];
  await page.route("**/api/approval.start", (route) => {
    const { request } = route.request().postDataJSON() as RequestByEndpoint["approval.start"];
    if (request.kind !== "CHANGE") {
      throw new Error("Expected an approval of the reviewed change.");
    }
    const { operationId } = request.submission;
    approvals.push(operationId);
    return route.fulfill({
      json: {
        outcome: {
          kind: "SUCCEEDED",
          data: {
            location: new URL(`/approval-ended.html#${operationId}`, page.url()).href,
          },
          view: { regions: [] },
        },
      },
    });
  });
  await page.route("**/api/operation.execute", (route) => {
    const input: unknown = route.request().postDataJSON();
    const body = route.request().postData();
    if (body === null) {
      throw new Error("Expected exact request bytes.");
    }
    bytes.push(body);
    const operationExecuteRequest = input as RequestByEndpoint["operation.execute"];
    const unknown = {
      representation: "HUMAN",
      operationId: operationExecuteRequest.operationId,
      outcome: {
        kind: "OUTCOME_UNKNOWN",
      },
    };
    return route.fulfill({
      json: unknown,
    });
  });
  await page.goto("/people", {
    waitUntil: "commit",
  });
  await startPeopleCreation(page);
  await expect(page.locator('[name="input:principal.issuer"]')).toHaveValue(
    "https://issuer.example/",
  );
  await page.locator('[name="input:principal.subject"]').fill("retained-person");
  await page.locator('[name="input:profile.displayName"]').fill("Retained person");
  await page
    .getByRole("radio", {
      name: "Owner",
      exact: true,
    })
    .check();
  await page.getByRole("radio", { name: "All cases", exact: true }).check();
  await page
    .getByRole("button", {
      name: "Review changes",
      exact: true,
    })
    .click();
  await page.getByRole("textbox", { name: "Enter the exact sign-in ID." }).fill("retained-person");
  await page.locator("button[data-confirm-operation]").click();
  await expect(
    page.getByRole("button", {
      name: "Send again",
      exact: true,
    }),
  ).toBeVisible();
  expect(bytes).toHaveLength(1);
  const original = JSON.parse(bytes[0]!) as RequestByEndpoint["operation.execute"];
  expect(approvals).toEqual([original.operationId]);
  hasAccess = false;
  await page.evaluate(() => {
    window.dispatchEvent(new Event("focus"));
  });
  await expect(
    page.getByRole("heading", {
      name: "You don’t have access yet",
      exact: true,
    }),
  ).toBeVisible();
  expect(bytes).toHaveLength(1);
  await expect(
    page.getByRole("button", {
      name: "Send again",
      exact: true,
    }),
  ).toHaveCount(0);
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await expect(page.locator("body")).not.toContainText("retained-person");
  await expect(page.locator("body")).not.toContainText(original.operationId);
  await expect
    .poll(() => recoveryRecords(page))
    .toEqual([expect.objectContaining({ operationId: original.operationId, act: "people.admit" })]);
  expect(JSON.stringify(await recoveryRecords(page))).not.toContain("retained-person");
  await expectAccessible(page);

  const checkAccess = page.getByRole("button", { name: "Check access", exact: true });
  await expect(checkAccess).toBeEnabled();
  authorizedLookups.length = 0;
  hasAccess = true;
  await Promise.race([checkAccess.click(), page.locator(".recovery-banner").waitFor()]);
  await expect(page.locator(".recovery-banner")).toBeVisible();
  await expect.poll(() => authorizedLookups).toContain(original.operationId);
  await expect(page.locator("body")).not.toContainText("retained-person");
  await expect(page.getByRole("button", { name: "Send again", exact: true })).toHaveCount(0);
  expect(bytes).toHaveLength(1);
  await expectAccessible(page);
  await clean();
});
test("conflict review keeps the authored draft and requires explicit re-preparation against a fresh case under CSP", async ({
  page,
}) => {
  const clean = await observe(page, true);
  await seed(page);
  const caseId = "20000000-0000-4000-8000-000000000001";
  const basis = {
    observedAt: "2026-11-04T12:00:00.000000Z",
    businessDate: "2026-11-04",
    timeZone: "Etc/UTC",
  };
  const view = (revision: number, name: string) => ({
    ...caseDocumentInput(
      {
        subject: { ...caseSubject, caseId, revision },
        actions: [
          operationAffordance(
            "case.amendRegistration",
            { kind: "CASE", target: { kind: "ID", caseId }, expectedRevision: revision },
            {
              ...prefixedInputs("field:", {
                ...caseFields.registration,
                policyNumber: name,
              }),
            },
            registrationInputs,
            {},
          ),
        ],
        history: "FULL",
      },
      {
        regions: [
          {
            role: "IDENTITY",
            content: {
              kind: "ENTRIES",
              entries: [
                {
                  key: "caseReference",
                  labelId: "field.caseReference.label",
                  prominence: "PRIMARY",
                  value: {
                    kind: "REFERENCE",
                    value: fixtureReference,
                  },
                },
                {
                  key: "policyNumber",
                  labelId: "field.policyNumber.label",
                  prominence: "PRIMARY",
                  value: {
                    kind: "PARTY",
                    value: name,
                  },
                },
              ],
            },
          },
        ],
      },
    ),
    basis: {
      kind: "SNAPSHOT" as const,
      observation: basis,
    },
  });
  let reads = 0;
  await page.route("**/api/case.get", (route) => {
    reads += 1;
    return route.fulfill({
      json: {
        ...humanReadReply(
          "case.get",
          reads === 1 ? view(1, "Original name") : view(3, "Latest stored name"),
        ),
      },
    });
  });
  await page.route("**/api/case.timeline", (route) =>
    route.fulfill({
      json: humanReadReply("case.timeline", {
        ...timelineDocument([]),
        subject: { ...caseSubject, caseId, revision: reads <= 1 ? 1 : 3 },
        basis: { kind: "SNAPSHOT", observation: basis },
      }),
    }),
  );
  const drafts: RequestByEndpoint["operation.preview"][] = [];
  await page.route("**/api/operation.preview", (route) => {
    const operationPreviewRequest = route
      .request()
      .postDataJSON() as RequestByEndpoint["operation.preview"];
    if (operationPreviewRequest.binding.kind !== "CASE") {
      throw new Error("Expected the browser case preview frame.");
    }
    drafts.push(operationPreviewRequest);
    if (drafts.length === 1) {
      return route.fulfill({
        json: {
          representation: "HUMAN",
          operationId: operationPreviewRequest.operationId,
          outcome: {
            kind: "REJECTED",
            rejection: {
              kind: "CONFLICT",
              advice: {
                message: {
                  messageId: "diagnostic.REVISION_CONFLICT",
                  arguments: [],
                },
                action: "REVIEW_LATEST",
              },
              actualRevision: 2,
              document: {
                screen: {
                  regions: (
                    [
                      {
                        titleId: "label.changes",
                        entries: [
                          {
                            key: "recordedBy",
                            labelId: "label.recordedBy",
                            prominence: "PRIMARY",
                            value: {
                              kind: "ACTOR",
                              value: actorRefInput({
                                displayName: {
                                  kind: "NAMED",
                                  value: "Laila Haddad",
                                },
                              }),
                            },
                          },
                          {
                            key: "before",
                            labelId: "label.before",
                            prominence: "SECONDARY",
                            value: {
                              kind: "PARTY",
                              value: "Original name",
                            },
                          },
                          {
                            key: "after",
                            labelId: "label.after",
                            prominence: "PRIMARY",
                            value: {
                              kind: "PARTY",
                              value: "Another stored name",
                            },
                          },
                          {
                            key: "future-conflict-presentation",
                            labelId: "label.changes",
                            prominence: "PRIMARY",
                            value: {
                              kind: "TEXT",
                              value: "SUPPLIED INITIAL CONFLICT VIEW",
                            },
                          },
                        ],
                      },
                    ] as const
                  ).map((section) => ({
                    role: "FACTS" as const,
                    titleId: section.titleId,
                    content: {
                      kind: "ENTRIES" as const,
                      entries: section.entries,
                    },
                  })),
                },
                subject: { kind: "LIST" },
                actions: [],
                links: [
                  {
                    rel: "OPEN_CASE",
                    labelId: "field.caseReference.label",
                    link: {
                      endpoint: "case.get",
                      input: { target: { kind: "ID", caseId } },
                    },
                  },
                ],
                history: null,
                nextCursor: null,
                basis: {
                  kind: "SNAPSHOT",
                  observation: basis,
                },
                disclosure: "FULL",
              },
            },
          },
        } satisfies ResponseFor<"operation.preview", "HUMAN">,
      });
    }
    return route.fulfill({
      json: humanReviewEnvelope(
        operationPreviewRequest,
        {
          target: {
            kind: "CASE",
            caseId,
            beforeRevision: 3,
          },
          confirmation: { kind: "ACKNOWLEDGEMENT" },
        },
        basis,
        {
          regions: [],
        },
        {
          changes: [
            {
              key: "claimant",
              labelId: "field.policyNumber.label",
              before: {
                kind: "PARTY",
                value: "Latest stored name",
              },
              after: {
                kind: "PARTY",
                value: "My retained draft",
              },
            },
          ],
        },
      ),
    });
  });
  const writes: string[] = [];
  page.on("request", (request) => {
    if (request.url().endsWith("/api/operation.execute")) {
      writes.push(request.url());
    }
  });
  await page.goto(`${casePath(caseId)}/acts/case.amendRegistration`, {
    waitUntil: "commit",
  });

  const field = page.locator('[name="field:policyNumber"]');
  await field.fill("My retained draft");
  await page
    .getByRole("button", {
      name: "Review changes",
      exact: true,
    })
    .click();
  await expect(
    page.getByRole("heading", {
      name: "This record has changed",
      exact: true,
    }),
  ).toBeVisible();
  await expect(
    page.getByText("Laila Haddad", {
      exact: true,
    }),
  ).toBeVisible();
  await expect(
    page.getByText("SUPPLIED INITIAL CONFLICT VIEW", {
      exact: true,
    }),
  ).toBeVisible();
  await expect(page.locator(".case-detail")).toContainText("Latest stored name");
  await expect(field).toHaveValue("My retained draft");
  expect(drafts).toHaveLength(1);
  expect(writes).toEqual([]);
  await expectAccessible(page);
  await page
    .getByRole("button", {
      name: "Review against latest",
      exact: true,
    })
    .click();
  await expect(page.getByRole("dialog")).toBeVisible();
  expect(drafts).toHaveLength(2);
  expect(drafts[1]).toMatchObject({
    task: "case.amendRegistration",
    binding: { expectedRevision: 3 },
    inputs: { "field:policyNumber": "My retained draft" },
  });
  expect(drafts[1]!.operationId).not.toBe(drafts[0]!.operationId);
  expect(writes).toEqual([]);
  await expectAccessible(page);
  await clean();
});
for (const reviewLanguage of ["en", "ar"] as const) {
  test(`atomic admission edits independent grant rows and reviews every core effect under CSP in ${reviewLanguage}`, async ({
    page,
    browserName,
  }, testInfo) => {
    const clean = await observe(page, true);
    await seed(page, {
      language: "en",
      mode: "light",
      accent: "green",
    });
    await page.setViewportSize({
      width: 1440,
      height: 1000,
    });
    await page.route("**/api/context", (route) =>
      route.fulfill({
        json: {
          ...humanReadReply("context", {
            ...activeRequester,
            actions: installationActions([
              "people.register",
              "people.admit",
              "people.list",
              "people.grants",
              "people.history",
              "people.requests",
              "people.requests.dismiss",
            ]),
            links: requesterLinks(
              ["PEOPLE", "OPERATIONS"],
              [
                "people.register",
                "people.admit",
                "people.list",
                "people.grants",
                "people.history",
                "people.requests",
                "people.requests.dismiss",
              ],
            ),
            basis: {
              kind: "SNAPSHOT",
              observation: presentationBasis,
            },
          }),
        },
      }),
    );
    await page.route("**/api/people.list", (route) =>
      route.fulfill({
        json: {
          ...humanReadReply("people.list", {
            screen: {
              regions: [],
            },
            subject: { kind: "LIST" },
            actions: [],
            links: [],
            history: null,
            nextCursor: null,
            basis: {
              kind: "SNAPSHOT",
              observation: presentationBasis,
            },
            disclosure: "CURRENT",
          }),
        },
      }),
    );
    const reads: string[] = [];
    page.on("request", (request) => {
      if (
        request.url().includes("/api/") &&
        !request.url().endsWith("/api/operation.preview") &&
        !request.url().endsWith("/api/operation.execute")
      ) {
        reads.push(request.url());
      }
    });
    const issuer = "https://issuer.example/";
    let previews = 0;
    let writes = 0;
    page.on("request", (request) => {
      if (request.url().endsWith("/api/operation.execute")) {
        writes += 1;
      }
    });
    await page.route("**/api/operation.preview", (route) => {
      const operationPreviewRequest = route
        .request()
        .postDataJSON() as RequestByEndpoint["operation.preview"];
      if (
        operationPreviewRequest.binding.kind !== "PEOPLE" ||
        operationPreviewRequest.task !== "people.admit"
      ) {
        throw new Error("Expected actual atomic admission.");
      }
      previews += 1;
      expect(operationPreviewRequest.inputs).toMatchObject({
        "input:principal.kind": "HUMAN",
        "input:principal.issuer": issuer,
        "input:principal.subject": "admission-person",
      });
      expect(operationPreviewRequest.inputs["input:grants"]).toEqual([
        { "input:role": "OWNER", "input:scope": { kind: "INSTALLATION" } },
        {
          "input:role": "CASE_READER",
          "input:scope": {
            kind: "CASE",
            target: { kind: "REFERENCE", caseReference: fixtureReference },
          },
        },
      ]);
      const reply = humanReviewEnvelope(
        operationPreviewRequest,
        {
          target: {
            kind: "PEOPLE",
            actorId: null,
            scope: {
              kind: "INSTALLATION",
            },
          },
          confirmation: {
            kind: "PRINCIPAL",
            confirmationText: "admission-person",
          },
        },
        presentationBasis,
        { regions: [] },
        {
          changes: [
            {
              key: "enabled",
              mode: "AFTER",
              labelId: "label.enabled",
              before: {
                kind: "CODE",
                vocabulary: "boolean",
                token: "FALSE",
              },
              after: {
                kind: "CODE",
                vocabulary: "boolean",
                token: "TRUE",
              },
            },
            {
              key: "profileName",
              mode: "AFTER",
              labelId: "field.profile.displayName.label",
              before: {
                kind: "ABSENT",
                reasonId: "label.notRecorded",
              },
              after: {
                kind: "PARTY",
                value: "Admission person",
              },
            },
            {
              key: "owner.role",
              mode: "AFTER",
              labelId: "field.role.label",
              before: {
                kind: "ABSENT",
                reasonId: "label.notRecorded",
              },
              after: {
                kind: "CODE",
                vocabulary: "role",
                token: "OWNER",
              },
            },
            {
              key: "owner.scope",
              mode: "AFTER",
              labelId: "input.scope.label",
              before: {
                kind: "ABSENT",
                reasonId: "label.notRecorded",
              },
              after: {
                kind: "CODE",
                vocabulary: "scope",
                token: "INSTALLATION",
              },
            },
            {
              key: "reader.role",
              mode: "AFTER",
              labelId: "field.role.label",
              before: {
                kind: "ABSENT",
                reasonId: "label.notRecorded",
              },
              after: {
                kind: "CODE",
                vocabulary: "role",
                token: "CASE_READER",
              },
            },
            {
              key: "reader.scope",
              mode: "AFTER",
              labelId: "input.scope.label",
              before: {
                kind: "ABSENT",
                reasonId: "label.notRecorded",
              },
              after: {
                kind: "CODE",
                vocabulary: "scope",
                token: "CASE",
              },
            },
            {
              key: "reader.reference",
              mode: "AFTER",
              labelId: "field.caseReference.label",
              before: {
                kind: "ABSENT",
                reasonId: "label.notRecorded",
              },
              after: {
                kind: "REFERENCE",
                value: fixtureReference,
              },
            },
          ],
        },
      );
      return route.fulfill({
        json: reply,
      });
    });
    await page.goto("/people", {
      waitUntil: "commit",
    });
    await startPeopleCreation(page);
    await expect(page.locator('[name="input:principal.issuer"]')).toBeEnabled();
    await page.locator('[name="input:principal.issuer"]').fill(issuer);
    await page.locator('[name="input:principal.subject"]').fill("admission-person");
    await page.locator('[name="input:profile.displayName"]').fill("Admission person");
    const owner = page.getByRole("radio", { name: "Owner", exact: true });
    await owner.click();
    await expect(owner).toBeChecked();
    await page.getByRole("radio", { name: "All cases", exact: true }).check();
    await page
      .getByRole("button", {
        name: "Add role",
        exact: true,
      })
      .click();
    const second = page.getByRole("group", {
      name: "Role 2",
      exact: true,
    });
    await second
      .getByRole("radio", {
        name: "Case reader",
        exact: true,
      })
      .check();
    await second
      .getByRole("radio", {
        name: "One case",
        exact: true,
      })
      .check();
    await second
      .getByRole("textbox", {
        name: /Case reference/u,
      })
      .fill(fixtureReference);
    await expectAccessible(page);
    expect(reads.filter((url) => url.endsWith("/api/context"))).toHaveLength(1);
    expect(reads.filter((url) => url.endsWith("/api/people.list"))).toHaveLength(1);
    expect(reads.filter((url) => url.endsWith("/api/people.requests"))).toHaveLength(1);
    expect(reads.filter((url) => url.endsWith("/api/session"))).toHaveLength(1);
    expect(
      reads.filter(
        (url) =>
          !["session", "context", "people.list", "people.requests", "work.views"].some((endpoint) =>
            url.endsWith(`/api/${endpoint}`),
          ),
      ),
    ).toEqual([]);
    expect(reads.filter((url) => url.endsWith("/api/work.views")).length).toBeLessThanOrEqual(1);
    const beforeSettingsReads = [...reads];
    await page
      .getByRole("button", {
        name: "Settings",
        exact: true,
      })
      .click();
    await expect(page).toHaveURL(/\/settings$/u);
    await expect(page.getByRole("dialog")).toHaveCount(0);
    await chooseOption(
      page,
      page.getByRole("combobox", {
        name: "Date and number format",
      }),
      "lv-LV",
    );
    await page.locator("[data-return-workspace]").click();
    await expect(page).toHaveURL(/\/people$/u);
    await expect(page.locator('[name="input:principal.subject"]')).toHaveValue("admission-person");
    await expect(
      page
        .getByRole("group", {
          name: "Role 2",
          exact: true,
        })
        .getByRole("textbox", {
          name: /Case reference/u,
        }),
    ).toHaveValue(fixtureReference);
    expect(reads).toEqual(beforeSettingsReads);
    expect(previews).toBe(0);
    expect(writes).toBe(0);
    await page
      .getByRole("button", {
        name: "Review changes",
        exact: true,
      })
      .click();
    const review = page.getByRole("dialog");
    await expect(review.locator(".review-values dd")).toHaveText([
      "Yes",
      "Admission person",
      "Owner",
      "All cases",
      "Case reader",
      "One case",
      fixtureReference,
    ]);
    await expect(review.locator("[data-region=FACTS]")).toHaveCount(0);
    if (reviewLanguage === "ar") {
      await review.locator("[data-open-settings]").click();
      await page
        .locator('.settings-panel input[type="radio"][name$="-language"][value="ar"]')
        .check();
      await expect(page.locator("html")).toHaveAttribute("lang", "ar");
      await page
        .locator('.settings-panel input[type="radio"][name$="-mode"][value="dark"]')
        .check();
      await page
        .locator('.settings-panel input[type="radio"][name$="-accent"][value="blue"]')
        .check();
      await chooseOption(
        page,
        page.locator('.settings-panel [role="combobox"][id$="-format"]'),
        "ar-EG",
      );
      await page.locator("[data-return-workspace]").click();
      await page.setViewportSize({
        width: 390,
        height: 844,
      });
      await expect(page.getByRole("dialog")).toHaveCount(1);
      await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
    }
    expect(previews).toBe(1);
    expect(writes).toBe(0);
    expect(reads).toEqual(beforeSettingsReads);
    await expectAccessible(page);
    await clean();
    if (browserName === "chromium") {
      await captureCheckpoint(
        page,
        testInfo.outputPath(
          reviewLanguage === "en"
            ? "review-admission-en-desktop-green-light.png"
            : "review-admission-ar-mobile-blue-dark.png",
        ),
      );
    }
  });
}
test("case panels follow compact reading order while a work draft survives responsive reflow", async ({
  page,
}) => {
  const clean = await observe(page, true);
  await seed(page);
  await page.setViewportSize({
    width: 390,
    height: 844,
  });
  const current = {
    ...caseDocumentInput(
      {
        actions: [
          operationAffordance(
            "work.update",
            {
              kind: "WORK",
              target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
              expectedRevision: 1,
            },
            {},
            ["field:handlingSummary", "field:responsibleActor"],
            {},
          ),
        ],
        history: "NONE",
      },
      {
        regions: [
          ...caseIdentityScreen.regions,
          {
            role: "FACTS",
            titleId: "group.registration.label",
            content: {
              kind: "ENTRIES",
              entries: [
                {
                  key: "description",
                  labelId: "field.incidentDescription.label",
                  prominence: "PRIMARY",
                  value: {
                    kind: "NARRATIVE",
                    value: "Supplied case description",
                  },
                },
              ],
            },
          },
          {
            role: "WORK",
            titleId: "section.work.label",
            content: {
              kind: "ENTRIES",
              entries: [
                {
                  key: "summary",
                  labelId: "field.handlingSummary.label",
                  prominence: "PRIMARY",
                  value: {
                    kind: "ABSENT",
                    reasonId: "label.none",
                  },
                },
              ],
            },
          },
          {
            role: "NEXT_REMINDERS",
            content: {
              kind: "TABLE",
              columns: [],
              rows: [],
            },
          },
        ],
      },
    ),
    basis: {
      kind: "SNAPSHOT" as const,
      observation: presentationBasis,
    },
  };
  await page.route("**/api/case.assignees", (route) =>
    route.fulfill({
      json: humanReadReply("case.assignees", {
        screen: { regions: [] },
        subject: { kind: "LIST" },
        actions: [],
        links: [],
        history: null,
        nextCursor: null,
        basis: { kind: "SNAPSHOT", observation: presentationBasis },
        disclosure: "CURRENT",
      }),
    }),
  );
  let reads = 0;
  let writes = 0;
  await page.route("**/api/case.get", (route) => {
    reads += 1;
    return route.fulfill({
      json: {
        ...humanReadReply("case.get", current),
      },
    });
  });
  page.on("request", (request) => {
    if (request.url().endsWith("/api/operation.execute")) {
      writes += 1;
    }
  });
  await page.goto(casePath(current.subject.caseId), {
    waitUntil: "commit",
  });
  await expect(
    page.getByRole("heading", {
      name: "Reminders",
      exact: true,
    }),
  ).toBeVisible();
  expect(
    await page
      .locator(".case-workspace")
      .evaluate((node) => [...node.children].map((child) => child.className)),
  ).toEqual(["case-work-panels", "case-record-panels", "case-area-related"]);
  await expect(page.locator(".case-work-panels > .case-area-next + .case-area-work")).toHaveCount(
    1,
  );
  await expect(
    page.locator(
      ".case-record-panels > .case-area-claim + .case-area-notes + .case-area-attachments",
    ),
  ).toHaveCount(1);
  await expect(page.locator(".case-area-next .case-reminders")).toBeVisible();
  await expect(page.locator(".case-area-work .case-work")).toBeVisible();
  await expect(page.locator('.case-area-claim [data-region="FACTS"]')).toHaveCount(1);
  await expectAccessible(page);
  await page.locator("#case-work-summary").click();

  const field = page.getByRole("textbox", {
    name: "Handling summary",
    exact: true,
  });
  await field.fill("Keep exact draft\nثانٍ 😀");
  const retained = await field.elementHandle();
  expect(retained).not.toBeNull();
  await page.setViewportSize({
    width: 1440,
    height: 1000,
  });
  await expect(page.locator(".case-workspace")).toHaveCount(1);
  expect(await retained.evaluate((node) => node.isConnected)).toBe(true);
  await expect(field).toHaveValue("Keep exact draft\nثانٍ 😀");
  await page.setViewportSize({
    width: 390,
    height: 844,
  });
  await expect(page.locator(".case-workspace")).toHaveCount(1);
  expect(await retained.evaluate((node) => node.isConnected)).toBe(true);
  await expect(field).toHaveValue("Keep exact draft\nثانٍ 😀");
  expect(reads).toBe(1);
  expect(writes).toBe(0);
  await expectAccessible(page);
  await clean();
});
test("People uses core roles and state without row reads and forwards known-zero responsibility", async ({
  page,
  browserName,
}, testInfo) => {
  const clean = await observe(page, true);
  await seed(page, {
    language: "en",
    mode: "light",
    accent: "green",
  });
  await page.setViewportSize({
    width: 1440,
    height: 1000,
  });
  const actorId = "10000000-0000-4000-8000-000000000001";
  let listing = 0;
  let grants = 0;
  await page.route("**/api/people.list", (route) => {
    listing += 1;
    return route.fulfill({
      json: {
        ...humanReadReply("people.list", {
          screen: {
            regions: [
              {
                role: "RESULTS",
                content: {
                  kind: "TABLE",
                  columns: [
                    {
                      key: "actor",
                      labelId: "field.profile.displayName.label",
                      prominence: "PRIMARY",
                      joins: null,
                      isMoney: false,
                    },
                    {
                      key: "state",
                      labelId: "label.accountState",
                      prominence: "PRIMARY",
                      joins: null,
                      isMoney: false,
                    },
                    {
                      key: "role",
                      labelId: "field.role.label",
                      prominence: "PRIMARY",
                      joins: null,
                      isMoney: false,
                    },
                  ],
                  rows: [
                    {
                      key: actorId,
                      link: { endpoint: "people.grants", input: { actorId, limit: 20 } },
                      values: [
                        {
                          kind: "ACTOR",
                          value: actorRefInput({
                            actorId,
                            displayName: {
                              kind: "NAMED",
                              value: "People owner",
                            },
                            availability: "NOT_ELIGIBLE",
                          }),
                        },
                        {
                          kind: "CODE",
                          vocabulary: "accountState",
                          token: "ACTIVE",
                        },
                        {
                          kind: "CODE",
                          vocabulary: "role",
                          token: "OWNER",
                        },
                      ],
                    },
                    {
                      key: "10000000-0000-4000-8000-000000000002",
                      values: [
                        {
                          kind: "ACTOR",
                          value: actorRefInput({
                            actorId: "10000000-0000-4000-8000-000000000002",
                            displayName: {
                              kind: "NAMED",
                              value: "Disabled person",
                            },
                            availability: "DISABLED",
                          }),
                        },
                        {
                          kind: "CODE",
                          vocabulary: "accountState",
                          token: "DISABLED",
                        },
                        {
                          kind: "ABSENT",
                          reasonId: "label.none",
                        },
                      ],
                    },
                  ],
                },
              },
            ],
          },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: {
            kind: "SNAPSHOT",
            observation: presentationBasis,
          },
          disclosure: "CURRENT",
        }),
      },
    });
  });
  await page.route("**/api/people.grants", (route) => {
    grants += 1;
    return route.fulfill({
      json: {
        ...humanReadReply("people.grants", {
          screen: {
            regions: [
              {
                role: "ACCOUNT",
                content: {
                  kind: "ENTRIES",
                  entries: [
                    {
                      key: "responsibleCases",
                      labelId: "label.responsibleCases",
                      prominence: "PRIMARY",
                      value: {
                        kind: "COUNT",
                        value: 0,
                      },
                    },
                    {
                      key: "actor",
                      labelId: "field.profile.displayName.label",
                      prominence: "PRIMARY",
                      value: {
                        kind: "ACTOR",
                        value: actorRefInput({
                          actorId,
                          displayName: {
                            kind: "NAMED",
                            value: "People owner",
                          },
                          availability: "NOT_ELIGIBLE",
                        }),
                      },
                    },
                  ],
                },
              },
            ],
          },
          subject: { kind: "PERSON", actorId },
          actions: [],
          links: [
            {
              rel: "VIEW",
              labelId: "field.responsibleActor.label",
              link: {
                endpoint: "case.list",
                input: {
                  limit: 20,
                  view: "ALL",
                  lifecycle: ["ACTIVE"],
                  status: ["OPENED"],
                  responsibleActor: actorId,
                },
              },
            },
          ],
          history: null,
          nextCursor: null,
          basis: {
            kind: "SNAPSHOT",
            observation: presentationBasis,
          },
          disclosure: "CURRENT",
        }),
      },
    });
  });
  const listInputs: unknown[] = [];
  const summaryInputs: unknown[] = [];
  const basis = {
    observedAt: "2026-11-04T12:00:00.000000Z",
    businessDate: "2026-11-04",
    timeZone: "Etc/UTC",
  };
  await page.route("**/api/case.list", (route) => {
    listInputs.push(route.request().postDataJSON());
    return route.fulfill({
      json: {
        ...humanReadReply("case.list", {
          screen: {
            regions: [],
          },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: {
            kind: "SNAPSHOT",
            observation: basis,
          },
          disclosure: "CURRENT",
        }),
      },
    });
  });
  await page.route("**/api/case.summary", (route) => {
    summaryInputs.push(route.request().postDataJSON());
    return route.fulfill({
      json: {
        ...humanReadReply("case.summary", {
          screen: {
            regions: [
              {
                role: "TOTALS",
                content: {
                  kind: "ENTRIES",
                  entries: [
                    {
                      key: "total",
                      labelId: "label.total",
                      prominence: "PRIMARY",
                      value: {
                        kind: "COUNT",
                        value: 0,
                      },
                    },
                  ],
                },
              },
            ],
          },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: {
            kind: "SNAPSHOT",
            observation: basis,
          },
          disclosure: "CURRENT",
        }),
      },
    });
  });
  await page.goto("/people", {
    waitUntil: "commit",
  });
  const table = page.getByRole("table", {
    name: "Accounts and access",
  });
  const row = table.getByRole("row").filter({
    hasText: "People owner",
  });
  await expect(row).toContainText("Enabled with roles");
  await expect(row).toContainText("Owner");
  await expect(table).not.toContainText("do-not-use-subject");
  await expect(
    table.getByRole("row").filter({
      hasText: "Disabled person",
    }),
  ).toContainText("Disabled");
  expect(listing).toBe(1);
  expect(grants).toBe(0);
  await expectAccessible(page);
  await row.getByRole("link").click();
  const profile = page.getByRole("dialog");
  await expect(
    profile.getByRole("link", {
      name: "Responsible open cases: 0",
      exact: true,
    }),
  ).toHaveAttribute(
    "href",
    `/cases?view=ALL&status=OPENED&lifecycle=ACTIVE&responsibleActor=${actorId}`,
  );
  expect(grants).toBe(1);
  await expectAccessible(page);
  await clean();
  if (browserName === "chromium") {
    await captureCheckpoint(page, testInfo.outputPath("people-en-desktop-green-light.png"));
  }
  await profile
    .getByRole("link", {
      name: "Responsible open cases: 0",
      exact: true,
    })
    .click();
  await expect.poll(() => listInputs.length).toBe(1);
  expect(summaryInputs).toEqual([]);
  await page.getByRole("button", { name: "Export", exact: true }).click();
  await page.getByRole("menuitem", { name: "Case report", exact: true }).click();
  await expect.poll(() => summaryInputs.length).toBe(1);
  expect(listInputs).toEqual([
    {
      traversal: "KEEP_POSITION",
      limit: 50,
      view: "ALL",
      status: ["OPENED"],
      lifecycle: ["ACTIVE"],
      responsibleActor: actorId,
    },
  ]);
  expect(summaryInputs).toEqual([
    {
      limit: 50,
      view: "ALL",
      status: ["OPENED"],
      lifecycle: ["ACTIVE"],
      responsibleActor: actorId,
    },
  ]);
  await expectAccessible(page);
  await clean();
});
for (const [language, displayLocale, dismiss, separator] of [
  ["en", "lv-LV", "Dismiss", "."],
  ["ar", "en-GB", "تجاهل", "/"],
] as const) {
  test(`interface interactions stay ${language} while date entry uses ${displayLocale} under CSP`, async ({
    page,
  }, testInfo) => {
    const clean = await observe(page, true);
    await seed(page, {
      language,
      displayLocale,
    });
    await page.setViewportSize({
      width: 1000,
      height: 900,
    });
    await page.route("**/api/context", (route) =>
      route.fulfill({
        json: {
          ...humanReadReply("context", {
            ...activeRequester,
            actions: installationActions(["case.open"]),
            links: requesterLinks(["CASES"], ["case.open"]),
            basis: {
              kind: "SNAPSHOT",
              observation: presentationBasis,
            },
          }),
        },
      }),
    );
    await page.route("**/api/case.list", (route) =>
      route.fulfill({
        json: humanReadReply("case.list", {
          screen: { regions: [] },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: { kind: "SNAPSHOT", observation: presentationBasis },
          disclosure: "CURRENT",
        }),
      }),
    );
    let writes = 0;
    page.on("request", (request) => {
      if (request.url().endsWith("/api/operation.execute")) {
        writes += 1;
      }
    });
    await page.goto("/cases/new", {
      waitUntil: "commit",
    });
    await expect(page.getByRole("dialog")).toHaveCount(1);
    expect(await page.locator(`button[aria-label="${dismiss}"]`).count()).toBeGreaterThan(0);
    await expect(page.locator('button[aria-label="Nerādīt"]')).toHaveCount(0);
    const field = page.locator('[data-field-name="incidentDate"]');
    await expect(field.locator(".react-aria-DateInput")).toHaveAttribute("lang", displayLocale);
    expect(
      await field
        .locator('[role="spinbutton"]')
        .evaluateAll((nodes) => nodes.map((node) => node.getAttribute("data-type"))),
    ).toEqual(["day", "month", "year"]);
    expect((await field.locator('[data-type="literal"]').allTextContents()).join("")).toContain(
      separator,
    );
    await field.locator("..").locator("button[aria-label]").last().click();
    const calendar = page.locator(".calendar-popover");
    await expect(calendar).toBeVisible();
    await expect(
      calendar.getByRole("button", {
        name: ui(language, "ui.nextMonth"),
        exact: true,
      }),
    ).toBeVisible();
    await expect(
      calendar.getByRole("button", {
        name: ui(language, "ui.previousMonth"),
        exact: true,
      }),
    ).toBeVisible();
    expect(await calendar.evaluate((node) => getComputedStyle(node).direction)).toBe(
      language === "ar" ? "rtl" : "ltr",
    );
    expect(await calendar.locator(`button[aria-label="${dismiss}"]`).count()).toBeGreaterThan(0);
    await expect(page.locator('button[aria-label="Nerādīt"]')).toHaveCount(0);
    const labels = await field.locator('[role="spinbutton"]').evaluateAll((nodes) =>
      nodes.map((node) => ({
        part: node.getAttribute("data-type"),
        label: node.getAttribute("aria-label"),
        labelledBy: node.getAttribute("aria-labelledby"),
      })),
    );
    const labelEvidence = testInfo.outputPath("date-segment-interface-labels.json");
    await writeFile(
      labelEvidence,
      JSON.stringify(
        {
          language,
          displayLocale,
          labels,
          accessibleDate: await field.ariaSnapshot(),
        },
        null,
        2,
      ),
    );
    await testInfo.attach("date-segment-interface-labels", {
      path: labelEvidence,
      contentType: "application/json",
    });
    await page.keyboard.press("Escape");
    await expect(calendar).toHaveCount(0);
    await expect
      .poll(() =>
        page.getByRole("dialog").evaluate((node) => node.contains(document.activeElement)),
      )
      .toBe(true);
    expect(writes).toBe(0);
    await expectAccessible(page);
    await clean();
  });
}

import { expect, test } from "./fixtures";
import { configureDimension } from "./design-matrix-checks";
import { geometryReport, isWideTable, tableLayoutState } from "./design-geometry";
import { prepareWorklistDensity } from "./design-matrix-fixtures";
import { noHorizontalOverflow } from "./layout-support";
import { chooseOption, settleOpenedDialog } from "./workspace-navigation";

test("case overview stays compact without repeating assignment at 1280 and 375", async ({
  browser,
  page,
  baseURL,
}) => {
  test.setTimeout(120_000);
  const { marker, cookies } = await prepareWorklistDensity(browser, baseURL!);
  await page.context().addCookies(cookies);

  for (const width of [1280, 375]) {
    await configureDimension(page, { width, language: "en", mode: "light", accent: "blue" });
    await page.goto(`/cases?view=ALL&q=${encodeURIComponent(marker)}`);
    const groups = page.locator(".worklist .chip-list[data-condensed]:visible");
    await expect(groups).toHaveCount(6);
    if (width === 375) {
      await page.getByRole("button", { name: "Filters", exact: true }).click();
    }
    await expect(page.getByRole("combobox", { name: /order/iu })).toContainText("Recently changed");
    if (width === 375) {
      await page.keyboard.press("Escape");
      await expect(page.getByRole("dialog")).toHaveCount(0);
    }
    for (const group of await groups.all()) {
      await expect(group.locator("li")).toHaveCount(2);
      await expect(group).not.toContainText("Unassigned");
    }
    await expect(
      page.getByText("Sample claimant", { exact: true }).filter({ visible: true }),
    ).toHaveCount(1);
    if (width === 1280) {
      await expect(
        page.locator('.worklist .data-table-stack [data-stacked-column="claimants"]:visible'),
      ).toContainText("Sample claimant");
      expect(
        await groups.evaluateAll((lists) =>
          lists.map((list) => {
            const tops = [...list.querySelectorAll(".chip")].map((chip) =>
              Math.round(chip.getBoundingClientRect().top),
            );
            return new Set(tops).size;
          }),
        ),
      ).toEqual([1, 1, 1, 1, 1, 1]);

      const lines = await page.locator(".worklist tbody tr:not(.table-group)").evaluateAll((rows) =>
        rows.map((row) => {
          const text = document.createTreeWalker(row, NodeFilter.SHOW_TEXT);
          const range = document.createRange();
          const centres: number[] = [];
          let node = text.nextNode();
          while (node !== null) {
            const content = node.textContent;
            if (
              content !== null &&
              content.trim() !== "" &&
              node.parentElement?.closest(".sr-only") === null
            ) {
              range.selectNodeContents(node);
              for (const box of range.getClientRects()) {
                const centre = box.top + box.height / 2;
                if (box.width > 0 && !centres.some((line) => Math.abs(line - centre) < 5)) {
                  centres.push(centre);
                }
              }
            }
            node = text.nextNode();
          }
          return centres.length;
        }),
      );
      expect(Math.max(...lines), JSON.stringify(lines)).toBeLessThanOrEqual(2);
    }
    await noHorizontalOverflow(page, width === 375 ? "narrow" : "cases");
    if (width === 375) {
      expect(
        await page
          .locator(".worklist .data-table")
          .evaluate((table) => table.scrollWidth <= table.clientWidth + 1),
      ).toBe(true);
    }
  }
});

test("worklist claimant names wrap between words at wide and narrow widths", async ({
  browser,
  page,
  baseURL,
}) => {
  test.setTimeout(120_000);
  const claimant = "Synthetic claimant 12453";
  const { marker, cookies } = await prepareWorklistDensity(browser, baseURL!, claimant);
  await page.context().addCookies(cookies);

  for (const width of [1280, 375]) {
    await configureDimension(page, { width, language: "en", mode: "light", accent: "blue" });
    await page.goto(`/cases?view=ALL&q=${encodeURIComponent(marker)}`);
    await expect(page.getByText(claimant, { exact: true }).filter({ visible: true })).toHaveCount(
      1,
    );
    const { splitWords } = await geometryReport(page);
    for (const token of claimant.split(" ")) {
      expect(splitWords).not.toContain(token);
    }
    await noHorizontalOverflow(page, width === 375 ? "narrow" : "cases");
  }
});

test("ordinary wide worklists meet row and chip density", async ({ browser, page, baseURL }) => {
  test.setTimeout(120_000);
  const { marker, references, cookies } = await prepareWorklistDensity(browser, baseURL!);
  await page.context().addCookies(cookies);
  const query = `q=${encodeURIComponent(marker)}`;
  for (const width of [1440, 1366]) {
    await configureDimension(page, { width, language: "en", mode: "light", accent: "blue" });
    for (const [path, count] of [
      [`/cases?${query}`, 6],
      [`/cases?view=ALL&${query}`, 6],
      [`/cases?view=MINE&${query}`, 1],
      [`/reminders?${query}`, 2],
      [`/reminders?view=MINE&${query}`, 1],
      [`/people?${query}`, 1],
    ] as const) {
      await page.goto(path);
      const list = page.locator("main .data-table");
      const rows = list.locator("tbody tr:not(.table-group)");
      const cases = path.startsWith("/cases");
      const seededRows = cases ? rows : rows.filter({ hasText: marker });
      await expect(seededRows, path).toHaveCount(count);
      if (cases) {
        const actual = await rows.locator("a .identifier-value").allTextContents();
        expect(actual).toHaveLength(count);
        for (const reference of actual) {
          expect(references).toContain(reference);
        }
      }
      expect(isWideTable(await tableLayoutState(page)), path).toBe(true);
      if (path === `/cases?view=ALL&${query}`) {
        await expect(
          seededRows.filter({
            has: page.locator(".chip-list:has(li:nth-child(2)):not(:has(li:nth-child(3)))"),
          }),
        ).toHaveCount(6);
      }
      const { violations } = await geometryReport(page, {
        densityMarker: marker,
        caseReferences: references,
      });
      const failures = violations.filter((id) => ["G4", "G5", "G5b", "G5c", "G18"].includes(id));
      const rowsWithChips = failures.includes("G5b")
        ? await seededRows.locator(".chip-list").evaluateAll((groups) =>
            groups.map((group) => ({
              width: group.getBoundingClientRect().width,
              chips: [...group.querySelectorAll(".chip")].map((chip) => {
                const bounds = chip.getBoundingClientRect();
                return { top: bounds.top, width: bounds.width };
              }),
            })),
          )
        : [];
      expect(failures, `${path} at ${width}px ${JSON.stringify(rowsWithChips)}`).toEqual([]);
    }
  }
});

test("compact filters preserve view defaults and an explicit order", async ({
  browser,
  page,
  baseURL,
}) => {
  test.setTimeout(120_000);
  const { marker, cookies } = await prepareWorklistDensity(browser, baseURL!);
  await page.context().addCookies(cookies);
  await configureDimension(page, { width: 375, language: "en", mode: "light", accent: "blue" });

  const report = `/cases/report?view=ALL&q=${encodeURIComponent(marker)}`;
  const order = page.getByRole("combobox", { name: /order/iu });
  const openDraft = async () => {
    await page.goto(report);
    await page.getByRole("button", { name: /^(?:Filters|Filters \(\d+\))$/u }).click();
    await settleOpenedDialog(page.getByRole("dialog"));
    await page
      .getByRole("button", { name: /^(?:More filters|Filters \(\d+\))$/u })
      .last()
      .click();
  };
  const applyAndOpenCases = async () => {
    await page.getByRole("button", { name: "Apply filters" }).click();
    await expect(page).toHaveURL(/[?&]view=NEEDS_ATTENTION(?:&|$)/u);
    await page.keyboard.press("Escape");
    await page.getByRole("link", { name: "Cases", exact: true }).last().click();
    await page.getByRole("button", { name: /^(?:Filters|Filters \(\d+\))$/u }).click();
  };

  await openDraft();
  await chooseOption(page, page.getByRole("combobox", { name: /case view/iu }), "NEEDS_ATTENTION");
  await expect(order).toContainText("View default");
  await applyAndOpenCases();
  await expect(order).toContainText("Next reminder");

  await openDraft();
  await chooseOption(page, order, "REFERENCE");
  await chooseOption(page, page.getByRole("combobox", { name: /case view/iu }), "NEEDS_ATTENTION");
  await expect(order).toContainText("Case reference");
  await applyAndOpenCases();
  await expect(order).toContainText("Case reference");
});

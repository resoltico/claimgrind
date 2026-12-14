import { expect, test } from "./fixtures";
import { configureDimension, headingOffsetFailures, visitRoute } from "./design-matrix-checks";
import { prepareDesignDataset, type DesignDataset } from "./design-matrix-fixtures";
import type { Dimension } from "./design-matrix-plan";

let dataset: DesignDataset;
test.beforeAll(async ({ browser, baseURL }) => {
  test.setTimeout(120_000);
  dataset = await prepareDesignDataset(browser, baseURL!);
});
test.afterAll(async () => {
  await dataset?.close();
});

const registerShellGeometry = (language: "en" | "ar" | "de") => {
  test(`desktop shell, joined values and language hint retain their geometry in ${language} @engine`, async ({
    page,
  }) => {
    test.setTimeout(90_000);
    const dimension: Dimension = { language, width: 1024, mode: "light", accent: "green" };
    await page.context().addCookies(dataset.cookies);
    await configureDimension(page, dimension);
    const widths = [1024, 1280, 1366, 1440, 1600, 1920];
    const starts = widths.map((): number[] => []);
    const tops = widths.map((): number[] => []);
    for (const id of [
      "cases-all",
      "case-undecided",
      "people-list",
      "cases-summary",
      "editor-case.decide",
    ]) {
      const route = dataset.routes.find((candidate) => candidate.id === id)!;
      await page.setViewportSize({ width: dimension.width, height: 900 });
      await visitRoute(page, route, dimension);
      for (const [index, width] of widths.entries()) {
        await page.setViewportSize({ width, height: 900 });
        const hasBreadcrumb = ["case-undecided", "cases-summary", "editor-case.decide"].includes(
          id,
        );
        const anchor = page.locator(
          hasBreadcrumb ? ".workspace-main .cases-breadcrumb" : ".workspace-main h1",
        );
        const geometry = await anchor.evaluate((heading) => {
          const sidebar = document.querySelector(".workspace-sidebar")!.getBoundingClientRect();
          const title = heading.getBoundingClientRect();
          const rootSize = parseFloat(getComputedStyle(document.documentElement).fontSize);
          return {
            sidebarRem: sidebar.width / rootSize,
            titleStart: getComputedStyle(heading).direction === "rtl" ? title.right : title.left,
            top: title.top,
            edges: [title.left, title.right],
          };
        });
        expect.soft(geometry.sidebarRem, `${id} sidebar at ${width}px`).toBeCloseTo(15, 2);
        starts[index]!.push(geometry.titleStart);
        if (hasBreadcrumb) {
          tops[index]!.push(geometry.top);
        }
        if (id === "case-undecided") {
          const card = page.locator(".case-header-card");
          const cardEdges = await card.evaluate((element) => {
            const { left, right } = element.getBoundingClientRect();
            return [left, right];
          });
          const lowerEdges = await page.locator(".case-workspace").evaluate((element) => {
            const { left, right } = element.getBoundingClientRect();
            return [left, right];
          });
          expect
            .soft(cardEdges, `Case header and lower card edges at ${width}px`)
            .toEqual(lowerEdges);
          expect
            .soft(cardEdges, `Case header and breadcrumb edges at ${width}px`)
            .toEqual(geometry.edges);
          const padding = await card.evaluate((element) => {
            const style = getComputedStyle(element);
            return [
              style.paddingBlockStart,
              style.paddingBlockEnd,
              style.paddingInlineStart,
              style.paddingInlineEnd,
            ];
          });
          expect
            .soft(padding, `Four equal 12px card insets at ${width}px`)
            .toEqual(["12px", "12px", "12px", "12px"]);
        }
        if (id === "cases-all") {
          const reminder = page.getByText("Dup", { exact: true });
          await expect(reminder).toBeVisible();
          const placement = await reminder.evaluate((action) => {
            const cell = action.closest('[data-column="headline"]')!;
            const status = cell.querySelector('[data-kind="STATE"]')!.getBoundingClientRect();
            const date = cell.querySelector('[data-kind="DATE"]')!.getBoundingClientRect();
            const value = action.closest('[data-kind="TEXT"]')!.getBoundingClientRect();
            return {
              below: value.top - status.bottom,
              lineDifference: Math.abs(value.top - date.top),
            };
          });
          expect
            .soft(placement.below, `Action starts below status at ${width}px`)
            .toBeGreaterThanOrEqual(-1);
          expect
            .soft(placement.lineDifference, `Action and date share a line at ${width}px`)
            .toBeLessThanOrEqual(1);

          const secondary = page.locator('.worklist th[data-prominence="SECONDARY"]').first();
          if (width >= 1600) {
            await expect(secondary).toBeVisible();
          } else {
            await expect(secondary).toBeHidden();
          }
        }
      }
    }
    for (const [index, offsets] of starts.entries()) {
      expect
        .soft(headingOffsetFailures(offsets), `${widths[index]}px ${JSON.stringify(offsets)}`)
        .toEqual([]);
      expect
        .soft(
          headingOffsetFailures(tops[index]!),
          `Breadcrumb top at ${widths[index]}px ${JSON.stringify(tops[index])}`,
        )
        .toEqual([]);
    }
    await visitRoute(
      page,
      dataset.routes.find(({ id }) => id === "settings")!,
      dimension,
    );
    const arabic = page
      .locator(".settings-option")
      .filter({ has: page.getByRole("radio", { name: "العربية", exact: true }) });
    const hint = arabic.locator(".field-hint");
    await expect(hint).toBeVisible();
    const hintLayout = await hint.evaluate((element) => {
      const name = element.closest("label")!.querySelector("[dir=rtl]")!;
      const range = document.createRange();
      range.selectNode(name.firstChild!);
      return {
        separateLine:
          element.getBoundingClientRect().top >= range.getBoundingClientRect().bottom - 1,
        underNameLanguage: element.closest("[lang]") === name.closest("[lang]"),
        underNameDirection: name.contains(element),
      };
    });
    expect(hintLayout).toEqual({
      separateLine: true,
      underNameLanguage: false,
      underNameDirection: false,
    });
  });
};

(["en", "ar", "de"] as const).forEach(registerShellGeometry);

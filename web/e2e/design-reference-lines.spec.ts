import { expect, test } from "./fixtures";
import { configureDimension } from "./design-matrix-checks";
import { geometryReport } from "./design-geometry";
import { prepareReferenceLines } from "./design-matrix-fixtures";
import { noHorizontalOverflow } from "./layout-support";
import { referencePath } from "../src/routing/routes";

// X2 gate: no case reference renders on more than one line in Cases, Reminders or the case page's
// Related cases at 1280 and 1440. Cases and Reminders are wide tables there, so this also exercises
// G37 (wide data tables keep references on one line); Related cases sits in the side column.
test("case references stay on one line in wide Cases, Reminders and Related cases tables @engine", async ({
  browser,
  page,
  baseURL,
}) => {
  test.setTimeout(180_000);
  const { marker, related, cookies } = await prepareReferenceLines(browser, baseURL!);
  await page.context().addCookies(cookies);
  const measured: string[] = [];
  for (const width of [1280, 1440]) {
    await configureDimension(page, { width, language: "en", mode: "light", accent: "blue" });
    for (const [name, path, ready, wideTable] of [
      ["Cases", `/cases?view=ALL&q=${encodeURIComponent(marker)}`, ".worklist .data-table", true],
      ["Reminders", "/reminders", ".reminder-list .data-table", true],
      ["Related cases", referencePath(related), '[data-region="RELATED_CASES"] .data-table', false],
    ] as const) {
      await page.goto(path);
      await expect(page.locator(ready).first()).toBeVisible();
      await expect(
        page.locator(`${ready} .data-table-value[data-kind="REFERENCE"]`).first(),
      ).toBeVisible();
      const wide = await page
        .locator(ready)
        .first()
        .evaluate((table) => {
          const rem = parseFloat(getComputedStyle(document.documentElement).fontSize);
          const style = getComputedStyle(table);
          const content =
            table.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
          return {
            rem: content / rem,
            references: table.querySelectorAll('.data-table-value[data-kind="REFERENCE"]').length,
          };
        });
      const { wrappedReferences, multiLineReferences, violations } = await geometryReport(page, {
        rowDensity: false,
        chipDensity: false,
      });
      measured.push(
        `${name} ${width}px: ${wide.references} references, ${wide.rem.toFixed(1)}rem, ${multiLineReferences} on more than one line`,
      );
      if (wideTable) {
        expect(wide.rem, `${name} at ${width}px is a wide table`).toBeGreaterThanOrEqual(50);
      }
      expect(multiLineReferences, `${name} at ${width}px`).toBe(0);
      expect(wrappedReferences, `${name} at ${width}px`).toBe(0);
      expect(violations, `${name} at ${width}px`).not.toContain("G37");
      await noHorizontalOverflow(page, "cases");
    }
  }
  test.info().annotations.push({ type: "measured", description: measured.join("; ") });
});

import { expect, test } from "./fixtures";
import { configureDimension, visitRoute } from "./design-matrix-checks";
import { prepareDesignDataset } from "./design-matrix-fixtures";
import type { Locator } from "@playwright/test";

const paintedLines = (value: Locator) =>
  value.evaluate((element) => {
    const range = document.createRange();
    const walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT);
    const lines: { top: number; text: string }[] = [];
    while (walker.nextNode() !== null) {
      const node = walker.currentNode;
      const content = node.textContent ?? "";
      let offset = 0;
      for (const character of content) {
        range.setStart(node, offset);
        offset += character.length;
        range.setEnd(node, offset);
        const box = range.getBoundingClientRect();
        if (box.width === 0) {
          continue;
        }
        const line = lines.find(({ top }) => Math.abs(top - box.top) < 1);
        if (line === undefined) {
          lines.push({ top: box.top, text: character });
        } else {
          line.text += character;
        }
      }
    }
    return lines.map(({ text }) => text.trim());
  });

test("report keeps the largest fixture total together wherever it fits @engine", async ({
  baseURL,
  browser,
  page,
}) => {
  test.setTimeout(120_000);
  const dataset = await prepareDesignDataset(browser, baseURL!, "limits");
  try {
    await page.context().addCookies(dataset.cookies);
    const dimension = { language: "en", width: 1280, mode: "light", accent: "green" } as const;
    await configureDimension(page, dimension);
    const cases = dataset.routes.find(({ id }) => id === "cases-all")!;
    await visitRoute(
      page,
      {
        id: "cases-summary",
        path: cases.path.replace("/cases?", "/cases/report?"),
        ready: ".summary-band",
        endpoint: "case.summary",
      },
      dimension,
    );
    const display = "1,999,999,999,999,999,999.98 EUR";
    const value = page.locator(".summary-band .money-value:visible").filter({ hasText: display });
    await expect(value).toHaveCount(1);
    expect.soft(await paintedLines(value), "report at 1280px").toEqual([display]);

    const wrapper = value.locator("..");
    await wrapper.evaluate((element) => {
      element.style.inlineSize = "96px";
    });
    try {
      const lines = await paintedLines(value);
      expect(lines.length).toBeGreaterThan(1);
      expect(lines.join("")).toBe(display);
      expect(lines.at(-1)).toMatch(/999\.98 EUR$/u);
      expect(lines.slice(0, -1).every((line) => line.endsWith(","))).toBe(true);
    } finally {
      await wrapper.evaluate((element) => {
        element.style.removeProperty("inline-size");
      });
    }
  } finally {
    await dataset.close();
  }
});

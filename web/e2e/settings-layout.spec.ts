import { expect, test } from "./fixtures";
import { observe, seed } from "./presentation-probe";

for (const [language, direction, name] of [
  ["en", "ltr", "Match device"],
  ["ar", "rtl", "مطابقة الجهاز"],
] as const) {
  for (const colorScheme of ["light", "dark"] as const) {
    test(`system theme hint has its own line in ${language} with ${colorScheme} preference @engine`, async ({
      page,
    }) => {
      const clean = await observe(page, true);
      await seed(page, { language, mode: "system" });
      // Published Firefox does not always apply Playwright's color preference override.
      // Supply the device preference to the app and leave viewport media queries native.
      await page.addInitScript((dark) => {
        const nativeMatchMedia = window.matchMedia.bind(window);
        window.matchMedia = (query) => {
          const media = nativeMatchMedia(query);
          if (query === "(prefers-color-scheme: dark)") {
            Object.defineProperty(media, "matches", { value: dark });
          }
          return media;
        };
      }, colorScheme === "dark");
      await page.setViewportSize({ width: direction === "rtl" ? 375 : 1280, height: 900 });
      await page.goto("/settings");
      await expect(page.locator("html")).toHaveAttribute("dir", direction);
      const label = page
        .locator(".settings-option")
        .filter({ has: page.locator('input[value="system"]') });
      const radio = label.getByRole("radio", { name, exact: true });
      await expect(radio).toBeChecked();
      const hint = label.locator(".field-hint");
      const wording = {
        en: { light: "Currently Light", dark: "Currently Dark" },
        ar: { light: "حاليًا فاتح", dark: "حاليًا داكن" },
      }[language][colorScheme];
      await expect
        .poll(async () => (await hint.textContent())?.replace(/[\u2068\u2069]/gu, ""))
        .toBe(wording);
      await expect(radio).toHaveAccessibleDescription(
        new RegExp(`^${wording.replace(" ", " \u2068?")}\u2069?$`, "u"),
      );
      const gap = await hint.evaluate((element) => {
        const labelText = element.parentElement!.firstChild!;
        const range = document.createRange();
        range.selectNodeContents(labelText);
        return element.getBoundingClientRect().top - range.getBoundingClientRect().bottom;
      });
      expect(gap).toBeGreaterThanOrEqual(-1);
      await clean();
    });
  }
}

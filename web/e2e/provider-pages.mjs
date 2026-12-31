// The identity provider's sign-in page in every language: form, direction, theme, mark and passkey step.
import process from "node:process";
import { expect } from "@playwright/test";
import { verifyMarkResponse, verifyRenderedMark } from "./rendered-mark.mjs";
import { passkeyContext } from "./virtual-passkey.mjs";

const openProvider = async (page, origin, language) => {
  const address = new URL("/auth/login", origin);
  if (language !== undefined) {
    address.searchParams.set("language", language);
  }
  let response = await page.goto(address.href);
  if (response?.status() === 429) {
    // The evaluation image allows five challenges per one-minute window.
    // Keep the production limiter in the test path.
    await new Promise((resolve) => {
      setTimeout(resolve, 61_000);
    });
    response = await page.goto(address.href);
  }
  if (response?.status() !== 200) {
    throw new Error("A new provider challenge must reach its credential form.");
  }
};
// Every system has its own font. A wide one shows on each of them what does not fit a narrow screen.
// Browsers draw a lone `monospace` smaller, but not when it is named twice.
const verifyProviderWidth = async (page) => {
  const beyond = () =>
    page.evaluate(() => Math.max(0, document.documentElement.scrollWidth - innerWidth));
  expect(await beyond()).toBe(0);
  const wide = await page.addStyleTag({
    content: "* { font-family: monospace, monospace !important; }",
  });
  expect(await beyond()).toBe(0);
  await wide.evaluate((style) => {
    style.remove();
  });
};
const verifyProviderAppearance = async (page, dark) => {
  await page.keyboard.press("Tab");
  const username = page.locator("#username");
  await username.focus();
  await expect(username).toBeFocused();
  const appearance = await page.locator("#kc-login").evaluate((button) => ({
    token: getComputedStyle(document.documentElement).getPropertyValue("--cc-accent-solid").trim(),
    background: getComputedStyle(button).backgroundColor,
    font: getComputedStyle(button).fontFamily,
    headingFont: getComputedStyle(document.querySelector("#kc-header-wrapper")).fontFamily,
    focus: (() => {
      const field = document.querySelector("#username");
      const style = getComputedStyle(field);
      return [
        field.matches(":focus-visible"),
        style.outlineStyle,
        style.outlineWidth,
        style.outlineColor,
      ];
    })(),
    sheets: [...document.styleSheets].map(({ href }) => href),
  }));
  expect(appearance.token).toBe(dark ? "#a0c6fe" : "#0f52ab");
  expect(appearance.background).toBe(dark ? "rgb(160, 198, 254)" : "rgb(15, 82, 171)");
  expect(appearance.font).toMatch(/^system-ui,.*Noto Sans Arabic/u);
  expect(appearance.headingFont).toMatch(/^system-ui,.*Noto Sans Arabic/u);
  expect(appearance.focus).toEqual([
    true,
    "solid",
    "2px",
    dark ? "rgb(160, 198, 254)" : "rgb(32, 104, 203)",
  ]);
  if (
    appearance.sheets.findIndex((url) => url?.endsWith("/css/styles.css")) < 0 ||
    appearance.sheets.findIndex((url) => url?.endsWith("/css/styles.css")) >=
      appearance.sheets.findIndex((url) => url?.endsWith("/css/claimgrind.css"))
  ) {
    throw new Error("The inherited and branded provider styles must render in order.");
  }
};
const verifyProviderBrand = async (page, language) => {
  if (language === "en" || language === "ar") {
    const header = page.locator("#kc-header-wrapper");
    await expect(header).toHaveText("ClaimGrind");
    await verifyRenderedMark(page, header, "::before", language === "ar" ? "dark" : "light");
    if (language === "en") {
      await page.emulateMedia({ forcedColors: "active" });
      await verifyRenderedMark(page, header, "::before", "forced");
      await page.emulateMedia({ forcedColors: "none" });
    }
  }
  if (language === "en") {
    await expect(page.locator("#kc-page-title")).toHaveText("Sign in to ClaimGrind");
    await expect(page.locator("#kc-login")).toHaveAccessibleName("Sign in");
    const top = await page
      .locator(".pf-v5-c-login__main")
      .evaluate((card) => getComputedStyle(card).borderTopWidth);
    expect(top).toBe("0px");
  }
};

// The passkey step must be one press away from the first page, by keyboard too, and under a name.
const verifyPasskeyButton = async (page) => {
  const languageNames = await page.locator("#login-select-toggle option").allInnerTexts();
  expect(languageNames.filter((name) => /^[a-z]{2}(-|$)/u.test(name.trim()))).toEqual([]);
  const button = page.locator("#claimgrind-passkey-button");
  const label = (await button.innerText()).trim();
  expect(label).not.toMatch(/^$|doAuthenticate/u);
  await page.locator("#username").focus();
  await page.keyboard.press("Shift+Tab");
  await expect(button).toBeFocused();
  await Promise.all([page.waitForEvent("load"), page.keyboard.press("Enter")]);
  await expect(page.locator("#authenticateWebAuthnButton")).toBeVisible();
  return label;
};
export const verifyProviderTheme = async (browser, origin, provider, languages) => {
  const passkeyLabels = new Set();
  for (const [index, language] of languages.entries()) {
    // Do not overrun the real five-per-minute app challenge window in a clean installation.
    if (index === 5) {
      await new Promise((resolve) => {
        setTimeout(resolve, 61_000);
      });
    }
    const context = await passkeyContext(browser, {
      ignoreHTTPSErrors: true,
      locale: "en-US",
      viewport: { width: 320, height: 720 },
      colorScheme: language === "ar" ? "dark" : "light",
    });
    try {
      const page = await context.newPage();
      let brandedStyles = false;
      const brandedMark = page.waitForResponse((response) => {
        const url = new URL(response.url());
        return url.origin === provider && url.pathname.endsWith("/img/brand.svg");
      });
      page.on("response", (response) => {
        const url = new URL(response.url());
        if (url.origin === provider && url.pathname.endsWith("/css/claimgrind.css")) {
          brandedStyles = response.ok();
        }
      });
      // English in a fresh context is the no-hint control.
      await openProvider(page, origin, language === "en" ? undefined : language);
      if (!brandedStyles || new URL(page.url()).origin !== provider) {
        throw new Error(
          "The configured identity provider must serve the ClaimGrind login stylesheet.",
        );
      }
      await expect(page.locator("html")).toHaveAttribute("lang", language);
      await expect(page.locator("html")).toHaveAttribute("dir", language === "ar" ? "rtl" : "ltr");
      await expect(page.locator("#login-select-toggle option")).toHaveCount(9);
      await expect(page.locator("#username")).toHaveAttribute("autocomplete", "username");
      await expect(page.locator("#password")).toHaveAttribute("autocomplete", "current-password");
      await expect(page.locator("#kc-login")).toBeVisible();
      await verifyProviderAppearance(page, language === "ar");
      await verifyProviderWidth(page);
      await verifyMarkResponse(await brandedMark);
      await verifyProviderBrand(page, language);
      passkeyLabels.add(await verifyPasskeyButton(page));
      process.stdout.write(
        `Rendered provider locale ${language} (form, direction, inherited and branded styles).\n`,
      );
    } catch (error) {
      process.stderr.write(
        `Provider theme check failed in ${language}: ${error.message.split("\n")[0]}.\n`,
      );
      throw error;
    } finally {
      await context.close();
    }
  }
  if (passkeyLabels.size !== languages.length) {
    throw new Error("The passkey button must be named in every language of its own.");
  }
  process.stdout.write(`Rendered identity provider locales: ${languages.join(", ")}.\n`);
};

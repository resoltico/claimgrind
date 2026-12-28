import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { chooseOption } from "../support/choice-entry";
import { renderHook } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useEffect, useRef } from "react";
import { afterEach, expect, it, vi } from "vitest";
import { chromeCatalogs, coreCatalogs } from "../support/authored-catalogs";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { SettingsPanel } from "../../src/features/settings/SettingsPanel";
import { usePresentation } from "../../src/presentation/context";
import { Message } from "../../src/presentation/Message";
import {
  defaults,
  loadPreferenceState,
  parsePreferences,
  preferenceKey,
  resolveDisplayLocale,
  resolveLanguage,
  savePreferences,
  type Preferences,
} from "../../src/presentation/preferences";

afterEach(() => vi.restoreAllMocks());

it("resolves explicit language and display-format preferences independently with deterministic fallbacks", () => {
  for (const input of [undefined, null, 42, "", "invalid_tag", "x".repeat(65), "it-IT"]) {
    expect(resolveLanguage(input)).toBe("en");
  }
  expect(resolveLanguage("LV-lv")).toBe("lv");
  expect(resolveLanguage("ar-EG")).toBe("ar");
  expect(resolveLanguage("en-xa")).toBe("en-XA");
  expect(resolveDisplayLocale("lv-lv")).toBe("lv-LV");
  expect(resolveDisplayLocale("ar-EG-u-ca-islamic")).toBe("en-GB");
  expect(resolveDisplayLocale("ar-EG")).toBe("ar-EG");
  expect(resolveDisplayLocale("de-DE")).toBe("de-DE");
  expect(
    parsePreferences(
      JSON.stringify({
        version: 1,
        language: "lv",
        displayLocale: "ar-EG",
        mode: "system" as const,
        accent: "green" as const,
      }),
    ),
  ).toEqual({
    language: "lv",
    displayLocale: "ar-EG",
    mode: "system" as const,
    accent: "green" as const,
  });
});

it("refuses corrupt, oversized and unknown preference records without interpreting arbitrary data", () => {
  for (const text of [
    null,
    "",
    "{",
    "null",
    "[]",
    "42",
    '"secret"',
    "x".repeat(257),
    '{"version":1,"language":"ar","displayLocale":"ar-EG"}',
    '{"version":1,"language":"ar"}',
    '{"version":1,"language":"ar","displayLocale":"ar-EG","claimant":"secret"}',
  ]) {
    expect(parsePreferences(text)).toBeNull();
  }
  expect(
    parsePreferences(
      '{"version":1,"language":null,"displayLocale":42,"mode":"system","accent":"green"}',
    ),
  ).toBeNull();
  localStorage.setItem(preferenceKey, "private-invalid-text");
  expect(loadPreferenceState().persistence.kind).toBe("incompatible");
  expect(loadPreferenceState().preferences).toEqual(defaults);
});

it("persists only presentation preferences and remains usable when storage is denied", () => {
  const next = {
    language: "lv" as const,
    displayLocale: "ar-EG" as const,
    mode: "system" as const,
    accent: "green" as const,
  };
  expect(savePreferences(next).kind).toBe("available");
  expect(JSON.parse(localStorage.getItem(preferenceKey)!)).toEqual({ version: 1, ...next });
  expect(loadPreferenceState().preferences).toEqual(next);
  vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => {
    throw new Error("denied");
  });
  vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
    throw new Error("denied");
  });
  expect(loadPreferenceState().preferences).toEqual(defaults);
  expect(savePreferences(next).kind).toBe("unavailable");
});

it("projects owned preference fields from typed width subtypes", () => {
  const extended: Preferences & { readonly version: 1; readonly extra: string } = {
    language: "lv",
    displayLocale: "ar-EG",
    version: 1,
    extra: "synthetic-extension",
    mode: "system" as const,
    accent: "green" as const,
  };
  expect(savePreferences(extended).kind).toBe("available");
  expect(JSON.parse(localStorage.getItem(preferenceKey)!)).toEqual({
    version: 1,
    language: "lv",
    displayLocale: "ar-EG",
    mode: "system" as const,
    accent: "green" as const,
  });
  expect(loadPreferenceState().preferences).toEqual({
    language: "lv",
    displayLocale: "ar-EG",
    mode: "system" as const,
    accent: "green" as const,
  });
});

const Probe = ({ mount }: { mount: () => void }) => {
  const ref = useRef<HTMLInputElement>(null);
  useEffect(mount, [mount]);
  return (
    <>
      <input ref={ref} aria-label="unchanged draft" defaultValue="2026-02-30 / 1.0000" />
      <p>
        <Message
          id="ui.actDescription"
          values={{ label: "Synthetic label", meaning: "EXACT-123" }}
        />
      </p>
    </>
  );
};

it("switches language and display formats without remounting children or rewriting a draft", async () => {
  const mount = vi.fn();
  const user = userEvent.setup();
  render(
    <>
      <SettingsPanel />
      <Probe mount={mount} />
    </>,
  );
  const language = screen.getByRole("radio", { name: "العربية" });
  const format = screen.getByRole("combobox", { name: "Date and number format" });
  const input = screen.getByRole("textbox", { name: "unchanged draft" });
  await chooseOption(user, format, "lv-LV");
  await user.click(language);
  expect(document.documentElement).toHaveAttribute("lang", "ar");
  expect(document.documentElement).toHaveAttribute("dir", "rtl");
  expect(input).toBe(screen.getByRole("textbox", { name: "unchanged draft" }));
  expect(input).toHaveValue("2026-02-30 / 1.0000");
  expect(format).toHaveValue("lv-LV");
  expect(language).toHaveFocus();
  expect(document.querySelector('input[value="en-XA"]')).toBeNull();
  await user.click(screen.getByRole("radio", { name: "English" }));
  expect(document.documentElement).toHaveAttribute("lang", "en");
  expect(document.documentElement).toHaveAttribute("dir", "ltr");
  expect(mount).toHaveBeenCalledOnce();
  expect(localStorage.length).toBe(1);
});

it("announces unsaved preferences in the chosen language without blocking the switch", async () => {
  vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
    throw new Error("denied-secret");
  });
  render(<SettingsPanel />);
  await userEvent.setup().click(screen.getByRole("radio", { name: "Latviešu" }));
  expect(document.documentElement.lang).toBe("lv");
  expect(document.querySelector('[aria-live="polite"]')).not.toHaveTextContent("denied-secret");
  expect(document.querySelector('[aria-live="polite"]')?.textContent).not.toBe("");
});

/** Runs the page's script anew, with the language's authored texts in place of the service's. */
const signInRecovery = async (language: "en" | "lv") => {
  const page = new DOMParser().parseFromString(
    readFileSync(resolve(import.meta.dirname, "../../auth-recovery.html"), "utf8"),
    "text/html",
  );
  document.body.replaceChildren(...page.body.childNodes);
  vi.resetModules();
  const { installLanguage } = await import("../../src/presentation/languageCatalog");
  installLanguage(language, coreCatalogs[language], chromeCatalogs[language]);
  await import("../../src/authRecovery");
};

it("reports incompatible preferences even on the standalone sign-in recovery page", async () => {
  const unreadable = '{"version":2}';
  localStorage.setItem(preferenceKey, unreadable);
  await signInRecovery("en");
  expect(await screen.findByRole("status")).toHaveTextContent("cannot read your saved preferences");
  expect(localStorage.getItem(preferenceKey)).toBe(unreadable);
});

it("translates every text of the standalone sign-in recovery page", async () => {
  localStorage.setItem(
    preferenceKey,
    JSON.stringify({
      version: 1,
      language: "lv",
      displayLocale: "en-GB",
      mode: "system",
      accent: "blue",
    }),
  );
  await signInRecovery("lv");
  await waitFor(() => {
    expect(document.documentElement.lang).toBe("lv");
  });
  const shown = [...document.querySelectorAll("main > *")].map(({ textContent }) => textContent);
  expect(shown).toEqual([
    chromeCatalogs.lv["ui.signInIncomplete"],
    chromeCatalogs.lv["ui.restartSignIn"],
    coreCatalogs.lv["host.recoveryReload"],
  ]);
});

it("requires an explicit presentation provider instead of silently using ambient locale", () => {
  vi.spyOn(console, "error").mockImplementation(() => undefined);
  expect(() => renderHook(usePresentation)).toThrow("A stable presentation provider is required.");
});

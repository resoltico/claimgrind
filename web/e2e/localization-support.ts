import {
  type ResponseFor,
  type EndpointId,
  endpoints,
  presentationLanguageOptions,
} from "@contracts/client";
import { test, expect, type Page, type Locator, type APIResponse } from "@playwright/test";
import { chooseOption, workspaceSettingsNavigation } from "./workspace-navigation";
import type { ServiceResponse } from "../src/protocol/types";
import { admitBytes } from "../src/protocol/schema";
import { isHostFailure, isObject } from "../src/protocol/client";
import {
  installLanguage,
  catalogFor,
  type CatalogLanguage,
} from "../src/presentation/languageCatalog";
import {
  preferenceKey,
  type Language,
  type DisplayLocale,
  type Preferences,
} from "../src/presentation/preferences";

import type { MessageKey } from "../src/presentation/types";

import type { ReviewIdentity } from "./case-workflow";
export const seedPresentation = async (
  page: Page,
  language: Language,
  displayLocale: DisplayLocale,
): Promise<void> => {
  await page.addInitScript(
    ({ key, preferences }) => {
      localStorage.setItem(key, JSON.stringify(preferences));
    },
    {
      key: preferenceKey,
      preferences: {
        version: 1,
        language,
        displayLocale,
        mode: "system",
        accent: "green" as const,
      },
    },
  );
};
// Browser expectations consume served words; the independent hash/fallback controls live in native tests.
let installed = false;
test.beforeEach(async ({ page }) => {
  if (installed) {
    return;
  }
  for (const { value: language } of presentationLanguageOptions) {
    const inventory = await page.request.get("/catalog-manifest.json");
    expect(inventory.ok()).toBe(true);
    const assets: unknown = await inventory.json();
    if (!isObject(assets) || typeof assets[language] !== "string") {
      throw new Error("Expected a build-bound catalog path");
    }
    const response = await page.request.get(assets[language]);
    expect(response.status()).toBe(200);
    const catalog: unknown = await response.json();
    if (!isObject(catalog)) {
      throw new Error("Expected served language catalog");
    }
    installLanguage(language, catalog["core"], catalog["chrome"]);
  }
  installed = true;
});
export const ui = (language: CatalogLanguage, key: MessageKey): string =>
  catalogFor(language)[key]!;
export const openLabel = (language: CatalogLanguage): string =>
  ui(language, "task.case.open.label");
type PreferenceVisit =
  | {
      kind: "CURRENT";
    }
  | {
      kind: "DIALOG";
    }
  | {
      kind: "PAGE";
      returnUrl: string;
    };
/** Expose the real Settings navigation without accepting a draft/uncertainty guard. */
export { workspaceSettingsNavigation as settingsNavigation };

const openPreferences = async (page: Page): Promise<PreferenceVisit> => {
  const panel = page.locator(".settings-panel");
  if (await panel.isVisible()) {
    return {
      kind: "CURRENT",
    };
  }
  const footer = page.locator(".login-footer button.ui-button--secondary");
  if (await footer.isVisible()) {
    await footer.click();
    await expect(panel).toBeVisible();
    return {
      kind: "DIALOG",
    };
  }
  const navigation = await workspaceSettingsNavigation(page);
  const returnUrl = page.url();
  await navigation.click();
  await expect(page).toHaveURL((url) => url.pathname === "/settings");
  await expect(panel).toBeVisible();
  return {
    kind: "PAGE",
    returnUrl,
  };
};
const closePreferences = async (page: Page, visit: PreferenceVisit): Promise<void> => {
  if (visit.kind === "DIALOG") {
    await page.keyboard.press("Escape");
  }
  if (visit.kind === "PAGE") {
    const back = page.locator("[data-return-workspace]");
    if (await back.isVisible()) {
      await back.click();
    } else {
      await page.goBack();
    }
    await expect(page).toHaveURL(visit.returnUrl);
  }
};
/** Request through Settings; callers may hold a language asset before awaiting activation. */
export const requestLanguage = async (page: Page, language: Language): Promise<void> => {
  const visit = await openPreferences(page);
  const control = page.locator(
    `.settings-panel input[type="radio"][name$="-language"][value="${language}"]`,
  );
  await control.check();
  await expect(control).toBeChecked();
  await closePreferences(page, visit);
};
export const selectLanguage = async (page: Page, language: Language): Promise<void> => {
  await requestLanguage(page, language);
  await expect(page.locator("html")).toHaveAttribute(
    "lang",
    language === "en-XA" ? "en" : language,
  );
  await expect(page.locator("html")).toHaveAttribute("dir", language === "ar" ? "rtl" : "ltr");
};
export const selectFormat = async (page: Page, locale: DisplayLocale): Promise<void> => {
  const visit = await openPreferences(page);
  const control = page.locator('.settings-panel [role="combobox"][id$="-format"]');
  await chooseOption(page, control, locale);
  await expect(control).toHaveAttribute("value", locale);
  await closePreferences(page, visit);
};
export const selectMode = async (page: Page, mode: Preferences["mode"]): Promise<void> => {
  const visit = await openPreferences(page);
  const control = page.locator(
    `.settings-panel input[type="radio"][name$="-mode"][value="${mode}"]`,
  );
  await control.check();
  await expect(control).toBeChecked();
  await closePreferences(page, visit);
};
export const expectPreferences = async (
  page: Page,
  expected: {
    language?: Language;
    displayLocale?: DisplayLocale;
  },
) => {
  const visit = await openPreferences(page);
  if (expected.language !== undefined) {
    await expect(
      page.locator(
        `.settings-panel input[type="radio"][name$="-language"][value="${expected.language}"]`,
      ),
    ).toBeChecked();
  }
  if (expected.displayLocale !== undefined) {
    await expect(page.locator('.settings-panel [role="combobox"][id$="-format"]')).toHaveAttribute(
      "value",
      expected.displayLocale,
    );
  }
  await closePreferences(page, visit);
};
// Session checks run independently of foreground editing.
// Keep every other endpoint, including all mutations, in exact request-count assertions.
export const trackForegroundRequests = (page: Page) => {
  const requests: string[] = [];
  page.on("request", (request) => {
    const path = new URL(request.url()).pathname;
    if (endpoints.some((endpoint) => endpoint.id !== "session" && endpoint.path === path)) {
      requests.push(`${request.method()} ${path}`);
    }
  });
  return requests;
};
export const reviewFrom = (
  value: ServiceResponse<"operation.preview">,
  bytes: Buffer,
): ReviewIdentity => {
  if (value.outcome.kind !== "REVIEWED") {
    throw new Error("E2E_LOCALIZATION_PREPARATION_REFUSED");
  }
  const draft: unknown = JSON.parse(bytes.toString("utf8"));
  if (
    typeof draft !== "object" ||
    draft === null ||
    !("operationId" in draft) ||
    typeof draft.operationId !== "string"
  ) {
    throw new Error("Missing operation identity.");
  }
  const { operationId } = draft;
  return {
    operationId,
  };
};
const deferred = <T>() => {
  let resolve: (value: T) => void = () => undefined;
  let reject: (reason: Error) => void = () => undefined;
  const promise = new Promise<T>((yes, no) => {
    resolve = yes;
    reject = no;
  });
  return {
    promise,
    resolve,
    reject,
  };
};
type Captured<T> = {
  reply: T;
  bytes: Buffer;
};
const replyCategory = (endpoint: EndpointId, status: number, payload: unknown): string => {
  if (isHostFailure(payload, status)) {
    return `HOST_${payload.hostFailure.code}_${payload.hostFailure.phase ?? "UNSPECIFIED"}`;
  }
  const endpointReply = payload as ResponseFor<typeof endpoint, "HUMAN">;
  return !("representation" in endpointReply) || endpointReply.representation === "HUMAN"
    ? endpointReply.outcome.kind
    : "UNRECOGNIZED";
};
const readReply = async (response: APIResponse): Promise<unknown> => {
  if (
    response.headers()["content-type"]?.split(";", 1)[0]?.trim().toLowerCase() !==
    "application/json"
  ) {
    throw new Error("Unsupported response media type.");
  }
  return admitBytes(await response.body());
};
const pauseReply = async <T>(
  page: Page,
  endpoint: EndpointId,
  admit: (value: unknown, status: number) => T,
  drop: boolean,
) => {
  const path = endpoints.find((entry) => entry.id === endpoint)?.path;
  if (path === undefined) {
    throw new Error("E2E_LOCALIZATION_ENDPOINT_MISSING");
  }
  const ready = deferred<Captured<T>>();
  const released = deferred<void>();
  await page.route(
    `**${path}`,
    async (route) => {
      let category = "TRANSPORT";
      try {
        const response = await route.fetch({
          maxRedirects: 0,
        });
        const status = response.status();
        category = `STATUS_${status}_INVALID_JSON`;
        const payload = await readReply(response);
        category = `STATUS_${status}_${replyCategory(endpoint, status, payload)}`;
        const reply = admit(payload, status);
        const bytes = route.request().postDataBuffer();
        if (bytes === null) {
          throw new Error("Missing request bytes.");
        }
        ready.resolve({
          reply,
          bytes,
        });
        await released.promise;
        if (drop) {
          await route.abort("connectionfailed");
        } else {
          await route.fulfill({
            response,
          });
        }
      } catch {
        ready.reject(new Error(`E2E_LOCALIZATION_PAUSED_REQUEST_FAILED_${category}`));
      }
    },
    {
      times: 1,
    },
  );
  return {
    ready: ready.promise,
    release: () => {
      released.resolve();
    },
  };
};
export const pauseJsonReply = <K extends EndpointId>(page: Page, endpoint: K, drop = false) =>
  pauseReply(
    page,
    endpoint,
    (payload, status): ServiceResponse<K> => {
      const endpointReply = payload as ResponseFor<typeof endpoint, "HUMAN">;
      if (
        status !== 200 ||
        !(!("representation" in endpointReply) || endpointReply.representation === "HUMAN")
      ) {
        throw new Error("Expected a typed endpoint reply.");
      }
      return endpointReply;
    },
    drop,
  );
export { noHorizontalOverflow } from "./layout-support";
export const expectKeyboardContained = async (page: Page, dialog: Locator): Promise<void> => {
  const challenge = dialog.locator(".irreversible-confirmation input");
  const start =
    (await challenge.count()) === 1 ? challenge : dialog.locator("button[data-confirm-operation]");
  await start.focus();
  for (let index = 0; index < 12; index += 1) {
    await page.keyboard.press("Tab");
    expect(await dialog.evaluate((element) => element.contains(document.activeElement))).toBe(true);
  }
};

/** Assert the actual consent surface without submitting; callers explicitly press the act button. */
export const confirmReview = async (page: Page): Promise<void> => {
  const dialog = page.getByRole("dialog");
  const action = dialog.locator("button[data-confirm-operation]");
  await expect(action).toHaveCount(1);
  await expect(action).toBeVisible();
  const challenge = dialog.locator(".irreversible-confirmation input");
  if ((await challenge.count()) === 1) {
    // A destructive caller must author the known exact target itself; a generic helper cannot consent to it.
    await expect(challenge).toBeVisible();
    await expect(action).toBeDisabled();
    await challenge.focus();
    return;
  }
  await expect(dialog.getByRole("checkbox")).toHaveCount(0);
  await expect(action).toBeEnabled();
  await action.focus();
};
export const businessFormatRefusalText = {
  CALENDAR_DATE_REQUIRED: {
    en: "Use one valid calendar date in YYYY-MM-DD format.",
    lv: "Izmantojiet vienu derīgu datumu formātā YYYY-MM-DD.",
    ar: "استخدم تاريخًا تقويميًا صالحًا واحدًا بالصيغة YYYY-MM-DD.",
  },
  DECIMAL_FORMAT: {
    en: "Use non-negative decimal text: up to 18 integer digits and 3 fractional digits; no sign, exponent or redundant leading zeros: 0.10 is valid; 00.10 is invalid.",
    lv: "Izmantojiet nenegatīvu decimālskaitli: līdz 18 veseliem cipariem un 3 daļas cipariem; bez zīmes vai eksponenta. Bez liekām sākuma nullēm: 0.10 ir derīgs; 00.10 nav derīgs.",
    ar: "استخدم نصًا عشريًا غير سالب: حتى \u206818\u2069 رقمًا صحيحًا و\u20683\u2069 أرقام كسرية؛ دون إشارة أو أس. دون أصفار بادئة زائدة: 0.10 صحيح؛ 00.10 غير صحيح.",
  },
  CURRENCY_FORMAT: {
    en: "Use three uppercase ASCII letters (A–Z) for the currency identifier.",
    lv: "Izmantojiet trīs lielos ASCII burtus (A–Z) valūtas apzīmējumam.",
    ar: "استخدم ثلاثة أحرف ASCII كبيرة من A إلى Z لمعرّف العملة.",
  },
} as const;
export const expectBusinessFormatRefusal = async (
  page: Page,
  field: string,
  diagnostic: keyof typeof businessFormatRefusalText,
  submit: () => Promise<void>,
) => {
  const pending = await pauseJsonReply(page, "operation.preview");
  try {
    await submit();
    const { outcome } = (await pending.ready).reply;
    expect(outcome.kind).toBe("REJECTED");
    if (outcome.kind !== "REJECTED") {
      throw new Error("Expected a typed business format refusal.");
    }
    if (outcome.rejection.kind !== "INPUT") {
      throw new Error("Expected authoritative semantic input issues.");
    }
    expect(outcome.rejection.advice.action).toBe("CORRECT_INPUT");
    expect(
      outcome.rejection.issues.map((issue) => ({
        input: issue.input,
        row: issue.row,
        messageId: issue.message.messageId,
        arguments: Object.fromEntries(
          issue.message.arguments.map((argument) => [argument.key, argument.value]),
        ),
      })),
    ).toEqual([
      {
        input: `field:${field}`,
        row: null,
        messageId: `diagnostic.${diagnostic}`,
        arguments:
          diagnostic === "DECIMAL_FORMAT"
            ? {
                maximumIntegerDigits: {
                  kind: "COUNT",
                  value: 18,
                },
                maximumFractionalDigits: {
                  kind: "COUNT",
                  value: 3,
                },
              }
            : {},
      },
    ]);
  } finally {
    pending.release();
  }
};

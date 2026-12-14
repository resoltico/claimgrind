import coreEnglish from "../../../src/ClaimGrind.Presentation/Messages/Localization/en.json" with { type: "json" };
import coreLatvian from "../../../src/ClaimGrind.Presentation/Messages/Localization/lv.json" with { type: "json" };
import coreArabic from "../../../src/ClaimGrind.Presentation/Messages/Localization/ar.json" with { type: "json" };
import chromeEnglish from "../../locales/en.json" with { type: "json" };
import chromeLatvian from "../../locales/lv.json" with { type: "json" };
import chromeArabic from "../../locales/ar.json" with { type: "json" };

// Authored texts are renderer inputs. These fixtures do not resolve or emulate source-hash fallback.
export const texts = <T extends Readonly<Record<string, { text: string }>>>(input: T) =>
  Object.fromEntries(Object.entries(input).map(([key, value]) => [key, value.text])) as {
    [K in keyof T]: string;
  };
export const coreCatalogs = {
  en: texts(coreEnglish),
  lv: texts(coreLatvian),
  ar: texts(coreArabic),
};
export const chromeCatalogs = {
  en: texts(chromeEnglish),
  lv: texts(chromeLatvian),
  ar: texts(chromeArabic),
};

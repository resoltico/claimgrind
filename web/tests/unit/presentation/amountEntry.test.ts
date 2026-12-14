import { presentationDisplayLocales } from "@contracts/client";
import { expect, it } from "vitest";
import { exactAmount } from "../../../src/presentation/format";
import { normalizeAmountEntry } from "../../../src/presentation/amountEntry";
it.each([
  ["1,234.50", "en-GB", "1234.50"],
  ["1,234.50", "en-US", "1234.50"],
  ["1,234.50", "ar-AE", "1234.50"],
  ["1.234,50", "de-DE", "1234.50"],
  ["1.234", "de-DE", "1234"],
  ["12.34,50", "de-DE", null],
  ["1\u202f234,50", "fr-FR", "1234.50"],
  ["1\u00a0234,50", "lv-LV", "1234.50"],
  ["١٬٢٣٤٫٥٠", "ar-EG", "1234.50"],
  ["1.0000", "lv-LV", null],
  ["1,23.45", "en-GB", null],
  [" 12", "en-GB", null],
  ["1,234.12345", "en-GB", null],
  ["12,345.670", "ko-KR", "12345.670"],
  ["12,345.670", "zh-CN", "12345.670"],
  ["12,345.670", "zh-TW", "12345.670"],
  ["12,345.670", "zh-HK", "12345.670"],
  ["12,345.670", "ja-JP", "12345.670"],
  ["12.345,670", "es-ES", "12345.670"],
  ["12,345.670", "es-MX", "12345.670"],
  ["12.345,670", "es-AR", "12345.670"],
  ["12\u00a0345,670", "de-AT", "12345.670"],
  ["12'345.670", "de-CH", "12345.670"],
  ["999'999'999'999'999'999.010", "de-CH", "999999999999999999.010"],
  ["0,001", "es-AR", "0.001"],
  ["12'34.50", "de-CH", null],
  ["12\u2019345.67", "de-CH", null],
  ["12 345,67", "de-AT", "12345.67"],
  ["12,345.6789", "es-ES", null],
  ["12.345,67", "es-MX", null],
  ["12'345.67890", "de-CH", null],
  ["+12,345.67", "ja-JP", null],
  ["-12.345,67", "es-AR", null],
  ["01,50", "de-AT", null],
  ["1e3", "ko-KR", null],
  ["1.2345", "de-DE", null],
  ["1.234.567", "de-DE", "1234567"],
  ["1.234", "lv-LV", null],
  ["1,234", "lv-LV", "1.234"],
  ["10 000", "lv-LV", "10000"],
  ["10\u00a0000", "lv-LV", "10000"],
  ["10\u202f000", "lv-LV", "10000"],
  ["1.5", "es-ES", null],
  ["1,234", "ar-EG", "1234"],
  ["1.234", "ar-EG", "1.234"],
  ["١٬٢٣٤", "ar-EG", "1234"],
  ["12.5", "ar-EG", "12.5"],
  ["1,234.5", "ar-EG", "1234.5"],
  ["1,234٫5", "ar-EG", null],
  ["1.2345", "ar-EG", null],
])("normalizes only unambiguous %s in %s", (raw, locale, expected) => {
  expect(normalizeAmountEntry(raw, locale)).toBe(expected);
});

it("covers the curated display-locale vocabulary", () => {
  expect([...presentationDisplayLocales]).toEqual([
    "en-GB",
    "en-US",
    "lv-LV",
    "ar-EG",
    "ar-AE",
    "de-DE",
    "fr-FR",
    "ko-KR",
    "zh-CN",
    "zh-TW",
    "zh-HK",
    "ja-JP",
    "es-ES",
    "es-MX",
    "es-AR",
    "de-AT",
    "de-CH",
  ]);
});

it.each(presentationDisplayLocales)("round trips exact amounts in %s", (locale) => {
  for (const amount of ["0", "0.01", "1.234", "1000", "123456789012345678.123"]) {
    expect(normalizeAmountEntry(exactAmount(amount, locale), locale)).toBe(amount);
  }
});

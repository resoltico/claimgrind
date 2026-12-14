import { taskInput } from "../../src/protocol/taskCatalog";
import { renderCatalogKey } from "../../src/presentation/messages";
import { isTerm } from "../../src/presentation/terms";
import { expect, it } from "vitest";
import {
  calendarDate,
  displayField,
  exactAmount,
  exactInteger,
  exactMoney,
} from "../../src/presentation/format";
import { createPresenter } from "../../src/presentation/presenter";
import { defaults, displayLocales } from "../../src/presentation/preferences";
import { definition } from "../support/service-ui.fixtures";

it("preserves every permitted amount digit and trailing zero in independent display locales", () => {
  const value = "999999999999999999.010";
  expect(exactAmount(value, "en-GB")).toBe("999,999,999,999,999,999.010");
  expect(exactAmount(value, "lv-LV")).toBe("999 999 999 999 999 999,010");
  expect(exactAmount(value, "ar-EG")).toBe("٩٩٩٬٩٩٩٬٩٩٩٬٩٩٩٬٩٩٩٬٩٩٩٫٠١٠");
  for (const locale of displayLocales) {
    expect(exactAmount("0", locale)).toBe(new Intl.NumberFormat(locale).format(0));
    expect(exactAmount("1.000", locale)).not.toBe(exactAmount("1", locale));
    expect(exactAmount("0.001", locale)).not.toBe(exactAmount("0", locale));
  }
});

it("leaves invalid authored decimal and integer text unchanged for core validation", () => {
  for (const value of [
    "",
    "01",
    "1,5",
    "١٢٫٣",
    "1.12345",
    "-1",
    "1e2",
    " 1",
    "1.",
    "1000000000000000000",
  ]) {
    expect(exactAmount(value, "ar-EG")).toBe(value);
  }
  for (const value of ["", "01", "-1", "1.5", "1e3", "10000000000000000000"]) {
    expect(exactInteger(value, "lv-LV")).toBe(value);
  }
  expect(exactInteger("9223372036854775807", "en-GB")).toBe("9,223,372,036,854,775,807");
});

it("formats Gregorian date-only values without shifting days or truncating early years", () => {
  expect(calendarDate("0001-01-01", "en-GB")).toBe("1 Jan 0001");
  expect(calendarDate("0099-12-31", "lv-LV")).toBe("0099. gada 31. dec.");
  expect(calendarDate("9999-12-31", "en-GB")).toBe("31 Dec 9999");
  expect(calendarDate("2024-02-29", "ar-EG")).toContain("٢٩");
  expect(calendarDate("2026-03-29", "en-GB")).toBe("29 Mar 2026");
  expect(calendarDate("2026-10-25", "en-GB")).toBe("25 Oct 2026");
  for (const value of [
    "",
    "0000-01-01",
    "2026-02-30",
    "2025-02-29",
    "2026-00-01",
    "2026-13-01",
    "2026-01-00",
    "1-01-01",
    "2026-01-01T00:00:00Z",
  ]) {
    expect(calendarDate(value, "ar-EG")).toBe(value);
  }
});

it("formats only read-only scalar displays and leaves technical text and currency invariant", () => {
  const { fields } = definition.catalog;
  const field = (name: string) => fields.find((item) => item.name === name)!;
  expect(displayField("12.500", field("claimedAmount"), "lv-LV")).toBe("12,500");
  expect(displayField("2026-09-22", field("incidentDate"), "en-GB")).toBe("22 Sept 2026");
  expect(displayField("EUR", field("claimedCurrency"), "ar-EG")).toBe("EUR");
  const p = createPresenter({
    language: "ar",
    displayLocale: "lv-LV",
    mode: "system" as const,
    accent: "green" as const,
  });
  expect(p.fieldValue(null, field("claimedAmount"))).not.toBe(
    p.fieldValue("0", field("claimedAmount")),
  );
  expect(p.fieldValue("OPENED", field("status"))).not.toBe("OPENED");
  expect(p.fieldValue("12.500", field("claimedAmount"))).toBe("12,500");
});

it("uses stable metadata identity rather than supplied English labels as catalog people", () => {
  const p = createPresenter(defaults);
  expect(p.fieldLabel("policyNumber")).toBe("Policy number");
  expect(p.fieldHint("policyNumber")).not.toBe("");
  expect(p.actLabel("case.close")).toBe("Close the case");
  expect(p.actMeaning("case.close")).not.toBe("");
  expect(renderCatalogKey(defaults, taskInput("group:registration").labelId)).not.toBe("");
  expect(renderCatalogKey(defaults, taskInput("group:registration").hintId!)).not.toBe("");
  expect(p.fieldLabel("FUTURE_TECHNICAL_FIELD")).toBe("FUTURE_TECHNICAL_FIELD");
  expect(p.fieldHint("FUTURE_TECHNICAL_FIELD")).toBe("");
  expect(p.term("task", "case.close")).toBe(p.actLabel("case.close"));
  expect(isTerm("task", "opaque-identifier")).toBe(false);
  expect(p.integer("42")).toBe("42");
  expect(p.amount("42.000")).toBe("42.000");
  expect(p.date("2026-09-22")).toBe("22 Sept 2026");
  for (const field of definition.catalog.fields) {
    expect(p.hint(field)).not.toBe("");
  }
});

it("pads known currency digits without removing authored precision and preserves unknown currencies", () => {
  expect(exactMoney("1200.5", "EUR", "en-GB")).toBe("1,200.50 EUR");
  expect(exactMoney("1.234", "JPY", "en-GB")).toBe("1.234 JPY");
  expect(exactMoney("1.2", "KWD", "en-GB")).toBe("1.200 KWD");
  expect(exactMoney("1.20", "ZZZ", "en-GB")).toBe("1.20 ZZZ");
  expect(exactMoney("9999999999999999999999999999999999999999.999", "EUR", "en-GB")).toBe(
    "9,999,999,999,999,999,999,999,999,999,999,999,999,999.999 EUR",
  );
});

it.each([
  ["en-GB", "12,345.670 EUR"],
  ["en-US", "12,345.670 EUR"],
  ["lv-LV", "12\u00a0345,670 EUR"],
  ["ar-EG", "١٢٬٣٤٥٫٦٧٠ EUR"],
  ["ar-AE", "12,345.670 EUR"],
  ["de-DE", "12.345,670 EUR"],
  ["fr-FR", "12\u202f345,670 EUR"],
  ["ko-KR", "12,345.670 EUR"],
  ["zh-CN", "12,345.670 EUR"],
  ["zh-TW", "12,345.670 EUR"],
  ["zh-HK", "12,345.670 EUR"],
  ["ja-JP", "12,345.670 EUR"],
  ["es-ES", "12.345,670 EUR"],
  ["es-MX", "12,345.670 EUR"],
  ["es-AR", "12.345,670 EUR"],
  ["de-AT", "12\u00a0345,670 EUR"],
  ["de-CH", "12'345.670 EUR"],
] as const)("preserves independently authored three-place output in %s", (locale, expected) => {
  expect(exactMoney("12345.670", "EUR", locale)).toBe(expected);
});

it("preserves a forty-digit aggregate through reused numeric resources", () => {
  expect(exactMoney("1234567890123456789012345678901234567890.123", "EUR", "en-GB")).toBe(
    "1,234,567,890,123,456,789,012,345,678,901,234,567,890.123 EUR",
  );
});

import dates from "../../../tests/fixtures/display-locale-dates.json";
import { presentationDisplayLocales } from "@contracts/client";
import { expect, it } from "vitest";
import { calendarDate, calendarDateParts } from "../../src/presentation/format";
import { createPresenter } from "../../src/presentation/presenter";
import { defaults } from "../../src/presentation/preferences";

it.each(presentationDisplayLocales)("renders the shared medium date in %s", (locale) => {
  const presenter = createPresenter({ ...defaults, displayLocale: locale });
  expect(presenter.date(dates.date)).toBe(dates.expected[locale]);
  expect(
    presenter
      .dateParts(dates.date)
      .map(({ value }) => value)
      .join(""),
  ).toBe(dates.expected[locale]);
});

it("retains years without wrapping and leaves invalid values untouched", () => {
  expect(calendarDateParts("0001-01-01", "ar-EG")).toEqual([
    { type: "day", value: "٠١" },
    { type: "literal", value: "\u200f/" },
    { type: "month", value: "٠١" },
    { type: "literal", value: "\u200f/" },
    { type: "year", value: "٠٠٠١" },
  ]);
  expect(calendarDate("0099-12-31", "lv-LV")).toBe("0099. gada 31. dec.");
  expect(calendarDate("9999-12-31", "en-GB")).toBe("31 Dec 9999");
  for (const value of ["", "0000-01-01", "2025-02-29", "2026-02-30", "1-01-01"]) {
    expect(calendarDateParts(value, "ar-EG")).toEqual([{ type: "literal", value }]);
    expect(calendarDate(value, "ar-EG")).toBe(value);
  }
});

import { expect, it, vi } from "vitest";

it("reuses supported fixed number/date profiles without losing exact values", async () => {
  vi.resetModules();
  const { exactMoney, calendarDate } = await import("../../src/presentation/format");
  const { normalizeAmountEntry } = await import("../../src/presentation/amountEntry");
  const numbers = vi.spyOn(Intl, "NumberFormat");
  const dates = vi.spyOn(Intl, "DateTimeFormat");
  try {
    expect(exactMoney("12345.670", "EUR", "de-CH")).toBe("12'345.670 EUR");
    expect(normalizeAmountEntry("12'345.670", "de-CH")).toBe("12345.670");
    expect(calendarDate("0001-01-01", "en-GB")).toBe("1 Jan 0001");
    expect(calendarDate("2026-11-06", "en-GB")).toBe("6 Nov 2026");
    expect(numbers.mock.calls.length).toBeGreaterThan(0);
    expect(dates).toHaveBeenCalledTimes(1);
    numbers.mockClear();
    dates.mockClear();
    for (let index = 0; index < 10; index++) {
      expect(exactMoney("999999999999999999.010", "EUR", "de-CH")).toBe(
        "999'999'999'999'999'999.010 EUR",
      );
      expect(normalizeAmountEntry("12'34.50", "de-CH")).toBeNull();
      expect(calendarDate("0001-01-01", "en-GB")).toBe("1 Jan 0001");
      expect(calendarDate("2026-11-06", "en-GB")).toBe("6 Nov 2026");
    }
    expect(numbers).not.toHaveBeenCalled();
    expect(dates).not.toHaveBeenCalled();
  } finally {
    vi.restoreAllMocks();
  }
});

it("does not retain arbitrary Intl locale inputs or change malformed-locale treatment", async () => {
  vi.resetModules();
  const { normalizeAmountEntry } = await import("../../src/presentation/amountEntry");
  const numbers = vi.spyOn(Intl, "NumberFormat");
  try {
    expect(normalizeAmountEntry("1.234,50", "it-IT")).toBe("1234.50");
    numbers.mockClear();
    expect(normalizeAmountEntry("1.234,50", "it-IT")).toBe("1234.50");
    expect(numbers.mock.calls.length).toBeGreaterThan(0);
    expect(() => normalizeAmountEntry("1", "not_a_locale")).toThrow(RangeError);
  } finally {
    vi.restoreAllMocks();
  }
});

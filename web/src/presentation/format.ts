import { productMetadata } from "../protocol/productMetadata";
import { isAmountText, isGregorianDate } from "../protocol/scalars";
import type { FieldCatalogEntry } from "../api/service";
import { displayLocales, type DisplayLocale } from "./preferences";
import { localeNumbers } from "./localeNumbers";

export const exactInteger = (value: string, locale: DisplayLocale): string => {
  if (!/^(0|[1-9][0-9]{0,18})$/u.test(value)) {
    return value;
  }
  return localeNumbers(locale).integer.format(BigInt(value));
};
const currencyMinorUnits = new Map(
  productMetadata.catalog.moneyMinorUnits.map(({ currency, minorUnits }) => [currency, minorUnits]),
);
export const moneyMinorUnits = (currency: string): number | undefined =>
  currencyMinorUnits.get(currency);
const canonicalTotal = /^-?(0|[1-9][0-9]{0,39})(\.[0-9]{1,4})?$/u;
const fractionDigits = (currency: string | undefined, own: number): number =>
  Math.max(own, currency === undefined ? 0 : (moneyMinorUnits(currency) ?? 0));

/** Integer and fractional text stay exact; Intl supplies grouping and digits; currency padding comes from the core catalog. */
const decimalParts = (
  value: string,
  locale: DisplayLocale,
  minimumFractionDigits: number,
): ReadonlyArray<Intl.NumberFormatPart> => {
  const [whole = "", own = ""] = value.split(".");
  const fraction = own.padEnd(minimumFractionDigits, "0");
  const numbers = localeNumbers(locale);
  const integer = numbers.integer.formatToParts(whole === "-0" ? -0 : BigInt(whole));
  if (fraction === "") {
    return integer;
  }
  const { decimal: separator, digits } = numbers;
  return [
    ...integer,
    { type: "decimal", value: separator },
    {
      type: "fraction",
      value: Array.from(fraction, (digit) => digits[digit.charCodeAt(0) - 48]).join(""),
    },
  ];
};

const decimalText = (value: string, locale: DisplayLocale, scale: number): string =>
  decimalParts(value, locale, scale)
    .map((part) => part.value)
    .join("");

export const exactAmount = (value: string, locale: DisplayLocale, currency?: string): string =>
  isAmountText(value)
    ? decimalText(value, locale, fractionDigits(currency, value.split(".")[1]?.length ?? 0))
    : value;

export const exactMoney = (value: string, currency: string, locale: DisplayLocale): string =>
  `${canonicalTotal.test(value) ? decimalText(value, locale, fractionDigits(currency, value.split(".")[1]?.length ?? 0)) : value} ${currency}`;

/** The review's supplied display scale controls padding; exact fractional text is never truncated. */
export const moneyGroups = (
  value: string,
  displayScale: number,
  locale: DisplayLocale,
): ReadonlyArray<string> => {
  const groups = [];
  let group = "";
  for (const part of decimalParts(value, locale, displayScale)) {
    group += part.value;
    if (part.type === "group") {
      groups.push(group);
      group = "";
    }
  }
  groups.push(group);
  return groups;
};

export const recordedTime = (
  value: string,
  zone: string,
  locale: DisplayLocale,
  seconds = false,
): string =>
  new Intl.DateTimeFormat(locale, {
    dateStyle: "medium",
    timeStyle: seconds ? "medium" : "short",
    timeZone: zone,
  }).format(new Date(value));

/** A moment of today, as the person's own clock shows it. */
export const clockTime = (wall: number, locale: DisplayLocale): string =>
  new Intl.DateTimeFormat(locale, { timeStyle: "short" }).format(wall);

const displayDates = new Map<DisplayLocale, Intl.DateTimeFormat>();
const calendarFormatter = (locale: DisplayLocale): Intl.DateTimeFormat => {
  const existing = displayDates.get(locale);
  if (existing !== undefined) {
    return existing;
  }
  const formatter = new Intl.DateTimeFormat(locale, {
    dateStyle: "medium",
    calendar: "gregory",
    timeZone: "UTC",
  });
  if (displayLocales.includes(locale)) {
    displayDates.set(locale, formatter);
  }
  return formatter;
};

const calendarCarrier = (value: string): Date | null =>
  isGregorianDate(value) ? new Date(`${value}T00:00:00.000Z`) : null;
export const calendarDateParts = (
  value: string,
  locale: DisplayLocale,
): ReadonlyArray<Intl.DateTimeFormatPart> => {
  const date = calendarCarrier(value);
  if (date === null) {
    return [{ type: "literal", value }];
  }
  const { digits } = localeNumbers(locale);
  const year = Array.from(value.slice(0, 4), (d) => digits[d.charCodeAt(0) - 48]).join("");
  return calendarFormatter(locale)
    .formatToParts(date)
    .map((part) => ({ type: part.type, value: part.type === "year" ? year : part.value }));
};
export const calendarDate = (value: string, locale: DisplayLocale): string =>
  calendarDateParts(value, locale)
    .map((part) => part.value)
    .join("");
export const displayField = (
  value: string,
  field: FieldCatalogEntry,
  locale: DisplayLocale,
): string => {
  if (field.scalar.kind === "AMOUNT") {
    return exactAmount(value, locale);
  }
  if (field.scalar.kind === "CALENDAR_DATE" || field.scalar.kind === "PLANNED_DATE") {
    return calendarDate(value, locale);
  }
  return value;
};

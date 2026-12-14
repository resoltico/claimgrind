import { localeNumbers } from "./localeNumbers";
import { InvalidAmountEntry } from "../operation/submissionAssembly";
import { isAmountText } from "../protocol/scalars";
import { productMetadata } from "../protocol/productMetadata";
import {
  isLocalizedAmount,
  type FormValues,
  type FormValue,
  type LocalizedAmount,
} from "../protocol/forms";
import type { OperationTaskDefinition } from "@contracts/client";
import { taskInput } from "../protocol/taskCatalog";

const groupSpaces = /[ \u00a0\u202f]/u;

const parseAmount = (text: string, decimal: string, group: string | undefined) => {
  const pieces = text.split(decimal);
  if (pieces.length > 2) {
    return null;
  }
  const whole = pieces[0]!;
  const groups =
    group === undefined ? [whole] : whole.split(groupSpaces.test(group) ? groupSpaces : group);
  if (
    groups.length > 1 &&
    (!/^[0-9]{1,3}$/u.test(groups[0]!) ||
      groups.slice(1).some((value) => !/^[0-9]{3}$/u.test(value)))
  ) {
    return null;
  }
  const integer = groups.join("");
  const [, fraction] = pieces;
  if (!/^[0-9]+$/u.test(integer) || (fraction !== undefined && !/^[0-9]+$/u.test(fraction))) {
    return null;
  }
  const normalized = integer + (fraction === undefined ? "" : `.${fraction}`);
  return isAmountText(normalized) ? normalized : null;
};

/** Use ASCII separators as a pair when neither conflicts with the locale. */
export const normalizeAmountEntry = (raw: string, locale: string): string | null => {
  const { decimal, group, digitValues: digits } = localeNumbers(locale);
  const text = Array.from(raw, (value) => digits.get(value) ?? value).join("");
  const local = parseAmount(text, decimal, group);
  const asciiSeparatorsAreFree = ![decimal, group].some(
    (separator) => separator === "." || separator === ",",
  );
  return local ?? (asciiSeparatorsAreFree ? parseAmount(text, ".", ",") : null);
};

const amountPaths = (entry: OperationTaskDefinition): ReadonlySet<string> => {
  const fields = new Set<string>(
    productMetadata.catalog.fields
      .filter((field) => field.scalar.kind === "AMOUNT")
      .map((field) => field.name),
  );
  return new Set(
    entry.inputs.filter((input) => fields.has(taskInput(input.id).key)).map((input) => input.id),
  );
};

export const captureAmountEntry = (
  path: string,
  value: FormValue,
  entry: OperationTaskDefinition,
  locale: LocalizedAmount["locale"],
): FormValue =>
  typeof value === "string" && amountPaths(entry).has(path)
    ? { kind: "LOCALIZED_AMOUNT", text: value, locale }
    : value;

/** Prefills are already canonical strings. Only authored entries need their captured locale. */
export const normalizeAmountValues = (
  values: FormValues,
  entry: OperationTaskDefinition,
): FormValues => {
  const paths = amountPaths(entry);
  return Object.fromEntries(
    Object.entries(values).map(([path, value]) => {
      if (!paths.has(path) || !isLocalizedAmount(value)) {
        return [path, value];
      }
      if (value.text === "") {
        return [path, value.text];
      }
      const amount = normalizeAmountEntry(value.text, value.locale);
      if (amount === null) {
        throw new InvalidAmountEntry(path);
      }
      return [path, amount];
    }),
  );
};

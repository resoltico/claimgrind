import { operationAffordance } from "../support/affordances.fixtures";
import { expect, it } from "vitest";
import { createPresenter } from "../../src/presentation/presenter";
import { initialOperationValues, assembleOperation } from "../../src/operation/operationForm";
import { operationEntry } from "../../src/protocol/operationCatalog";
import { prepareRequest } from "../../src/protocol/preparedRequest";
import { definition, operationId } from "../support/service-ui.fixtures";
const arabicDigits = (value: string) =>
  value.replace(/[0-9]/gu, (digit) => "٠١٢٣٤٥٦٧٨٩"[Number(digit)]!);
const amountOracle = (whole: string, fraction: string, locale: string) => {
  const groups = whole.replace(/\B(?=(?:[0-9]{3})+(?![0-9]))/gu, "|");
  if (locale === "ar-EG") {
    return arabicDigits(`${groups.replaceAll("|", "٬")}٫${fraction}`);
  }
  return locale === "lv-LV"
    ? `${groups.replaceAll("|", " ")},${fraction}`
    : `${groups.replaceAll("|", ",")}.${fraction}`;
};
const dateOracle = (year: string, month: string, day: string, locale: string) => {
  const iso = `${year}-${month}-${day}`;
  const localizedYear = locale === "ar-EG" ? arabicDigits(year) : year;
  return new Intl.DateTimeFormat(locale, {
    dateStyle: "medium",
    calendar: "gregory",
    timeZone: "UTC",
  })
    .formatToParts(new Date(`${iso}T00:00:00.000Z`))
    .map((part) => (part.type === "year" ? localizedYear : part.value))
    .join("");
};
it("preserves canonical values and frozen request identity over 500 seeded display vectors", () => {
  let seed = 739101;
  const next = () => {
    seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0;
    return seed;
  };
  const field = (name: string) => definition.catalog.fields.find((item) => item.name === name)!;
  for (let index = 0; index < 500; index += 1) {
    const whole =
      String(1 + (next() % 9)) +
      String(next())
        .padStart(10, "0")
        .slice(0, next() % 10);
    const fraction = String(next() % 1000).padStart(3, "0");
    const year = String(1 + (next() % 9999)).padStart(4, "0");
    const month = String(1 + (next() % 12)).padStart(2, "0");
    const day = String(1 + (next() % 28)).padStart(2, "0");
    const reference = `CASE-${next()} A\u0308 العربية\u200D\u202E`;
    const values = {
      claimedAmount: `${whole}.${fraction}`,
      incidentDate: `${year}-${month}-${day}`,
    };
    const source = assembleOperation(
      operationEntry({
        subject: "CASE",
        kind: "case.open",
      }),
      {
        ...initialOperationValues(
          operationAffordance("case.open", {
            kind: "CASE",
            expectedRevision: 0,
          }),
        ),
        "field:caseReference": reference,
        "field:claimedAmount": values.claimedAmount,
        "field:incidentDate": values.incidentDate,
      },
      { kind: "CASE", target: { kind: "REFERENCE", caseReference: "" }, expectedRevision: 0 },
      operationId,
    ).command;
    const frozen = prepareRequest("operation.execute", source).input;
    const bytes = JSON.stringify(frozen);
    for (const choice of [index % 12, (index + 5) % 12]) {
      const language = (["en", "lv", "ar", "en-XA"] as const)[choice % 4]!;
      const displayLocale = (["en-GB", "lv-LV", "ar-EG"] as const)[Math.floor(choice / 4)]!;
      const p = createPresenter({
        language,
        displayLocale,
        mode: "system",
        accent: "green" as const,
      });
      expect(p.fieldValue(values.claimedAmount, field("claimedAmount"))).toBe(
        amountOracle(whole, fraction, displayLocale),
      );
      expect(p.fieldValue(values.incidentDate, field("incidentDate"))).toBe(
        dateOracle(year, month, day, displayLocale),
      );
      expect(p.fieldValue(reference, field("caseReference"))).toBe(reference);
    }
    expect(JSON.stringify(frozen)).toBe(bytes);
    expect(source).toEqual(frozen);
  }
});

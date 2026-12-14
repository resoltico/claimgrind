import { expect, test } from "vitest";
import fixture from "../../../../tests/fixtures/integer-plurals.json";

test.each(fixture.languages)(
  "matches the core's independent ICU plural fixture in %s",
  (language) => {
    const index = fixture.languages.indexOf(language);
    const rules = new Intl.PluralRules(language);
    expect(fixture.samples.length).toBeGreaterThan(400);
    for (const [count, ...categories] of fixture.samples) {
      expect(rules.select(Number(count)), `count ${count}`).toBe(categories[index]);
    }
  },
);

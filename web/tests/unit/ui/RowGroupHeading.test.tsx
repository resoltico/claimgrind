import { afterEach, expect, it } from "vitest";
import { render, waitFor } from "../../support/presentation-test-support";
import { ScreenView } from "../../../src/ui/ScreenView";
import { preferenceKey } from "../../../src/presentation/preferences";

afterEach(() => {
  localStorage.removeItem(preferenceKey);
});

// X4: hand-written counted wording for 3 and 11 rows. The unit setup installs the three
// required renderer languages; the CLI catalog test covers the wording in all nine.
const expected = {
  en: {
    reminders: ["3 reminders", "11 reminders"],
    links: ["3 related cases", "11 related cases"],
  },
  lv: {
    reminders: ["3 atgādinājumi", "11 atgādinājumu"],
    links: ["3 saistītās lietas", "11 saistīto lietu"],
  },
  ar: { reminders: ["3 تذكيرات", "11 تذكيرًا"], links: ["3 ملفات مرتبطة", "11 ملفًا مرتبطًا"] },
} as const;

const withoutIsolation = (text: string | null) => (text ?? "").replace(/[⁦-⁩]/gu, "");

for (const [language, kinds] of Object.entries(expected)) {
  for (const [countKind, wording] of Object.entries(kinds) as [
    "reminders" | "links",
    ReadonlyArray<string>,
  ][]) {
    it(`counts ${countKind} in ${language} row group headings`, async () => {
      localStorage.setItem(
        preferenceKey,
        JSON.stringify({
          version: 1,
          language,
          displayLocale: "en-GB",
          mode: "system",
          accent: "green",
        }),
      );
      const view = render(
        <ScreenView
          view={{
            regions: [
              {
                role: "RESULTS",
                content: {
                  kind: "TABLE",
                  columns: [
                    {
                      key: "value",
                      labelId: "label.details",
                      prominence: "PRIMARY",
                      joins: null,
                      isMoney: false,
                    },
                  ],
                  rows: [
                    { key: "a", values: [{ kind: "TEXT", value: "First" }] },
                    { key: "b", values: [{ kind: "TEXT", value: "Second" }] },
                  ],
                  groups: [
                    {
                      title: { kind: "IDENTIFIER", value: "G3" },
                      count: 3,
                      countKind,
                      rowKeys: ["a"],
                    },
                    {
                      title: { kind: "IDENTIFIER", value: "G11" },
                      count: 11,
                      countKind,
                      rowKeys: ["b"],
                    },
                  ],
                },
              },
            ],
          }}
        />,
      );
      await waitFor(() => {
        const headings = [
          ...view.container.querySelectorAll(
            "tbody tr.table-group:not(.table-group-column-label-row)",
          ),
        ].map((row) => withoutIsolation(row.textContent));
        expect(headings).toHaveLength(2);
        expect(headings[0]).toContain(wording[0]);
        expect(headings[1]).toContain(wording[1]);
      });
    });
  }
}

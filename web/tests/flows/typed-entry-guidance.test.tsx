import { expect, it, vi } from "vitest";
import { within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { render, screen } from "../support/presentation-test-support";
import { CatalogField } from "../../src/components/CatalogField";
import { productMetadata } from "../../src/protocol/productMetadata";
import { preferenceKey } from "../../src/presentation/preferences";
it("keeps typed rules associated before, during and after focus", async () => {
  localStorage.setItem(
    preferenceKey,
    JSON.stringify({
      version: 1,
      language: "en",
      displayLocale: "lv-LV",
      mode: "light",
      accent: "green",
    }),
  );
  const amount = productMetadata.catalog.fields.find((field) => field.name === "claimedAmount")!;
  const date = productMetadata.catalog.fields.find((field) => field.name === "incidentDate")!;
  render(
    <>
      <CatalogField
        field={amount}
        inputName="amount"
        value="1,25"
        disabled={false}
        onChange={vi.fn()}
      />
      <CatalogField
        field={date}
        inputName="date"
        value="2026-09-01"
        disabled={false}
        onChange={vi.fn()}
      />
    </>,
  );
  const input = screen.getByRole("textbox", { name: "Claimed amount" });
  expect(input).toHaveValue("1,25");
  const guidance =
    /How much the claimant is asking for\..*up to 18 digits before the decimal point and as many decimal places as the currency allows/u;
  expect(input).toHaveAccessibleDescription(guidance);
  const segment = within(screen.getByRole("group", { name: "Incident date" })).getAllByRole(
    "spinbutton",
  )[0]!;
  expect(segment).toHaveAccessibleDescription(/When the incident happened/u);
  expect(segment).not.toHaveAccessibleDescription(/ASCII|YYYY/u);
  expect(screen.queryByLabelText("Explain fields: Claimed amount")).toBeNull();
  await userEvent.click(input);
  expect(input).toHaveAccessibleDescription(guidance);
  await userEvent.tab();
  expect(input).toHaveAccessibleDescription(guidance);
});

import { expect, it, vi } from "vitest";
import { render, screen, fireEvent } from "../../support/presentation-test-support";
import { CatalogField } from "../../../src/components/CatalogField";
import { definition } from "../../support/service-ui.fixtures";
import { preferenceKey } from "../../../src/presentation/preferences";

const country = definition.catalog.fields.find((field) => field.name === "incidentCountry")!;
it.each([
  ["en", "Latvia"],
  ["lv", "Latvija"],
  ["ar", "لاتفيا"],
] as const)("shows a localized country name in %s without changing its code", (language, name) => {
  localStorage.setItem(
    preferenceKey,
    JSON.stringify({
      version: 1,
      language,
      displayLocale: "en-GB",
      mode: "system" as const,
      accent: "green" as const,
    }),
  );
  render(<CatalogField field={country} value="LV" onChange={vi.fn()} />);
  expect(screen.getByRole("combobox")).toHaveValue("LV");
  expect(screen.getByText(new RegExp(name, "u"))).toBeVisible();
});
it("warns for an unassigned code without blocking it", () => {
  const view = render(<CatalogField field={country} value="QQ" onChange={vi.fn()} />);
  expect(screen.getByText("QQ is not a known country code. Check it.")).toBeVisible();
  expect(screen.getByRole("combobox")).not.toHaveAttribute("aria-invalid", "true");
  view.rerender(<CatalogField field={country} value="ZZ" onChange={vi.fn()} />);
  expect(screen.getByText("ZZ is not a known country code. Check it.")).toBeVisible();
});

it("uses LF textarea and scalar guidance without UTF16 maxlength or truncation", () => {
  const field = definition.catalog.fields.find((item) => item.name === "incidentDescription")!;
  const value = "😀".repeat(600);
  const onChange = vi.fn();
  const view = render(<CatalogField field={field} value={value} onChange={onChange} />);
  const control = screen.getByRole("textbox");
  expect(control.tagName).toBe("TEXTAREA");
  expect(control).toHaveValue(value);
  expect(control).not.toHaveAttribute("maxlength");
  expect(screen.getByText("Characters: 600/600")).toBeVisible();
  view.rerender(<CatalogField field={field} value={`${value}a`} onChange={onChange} />);
  expect(control).toHaveValue(`${value}a`);
  expect(screen.getByText("Characters: 601/600")).toHaveAttribute("data-over-limit", "true");
  expect(onChange).not.toHaveBeenCalled();
});
it("uses distinct one-line action controls with their generated 200-scalar rule", () => {
  const field = definition.catalog.inputFields.find((item) => item.name === "reminderAction")!;
  if (field.scalar === null) {
    throw new Error("Missing action scalar owner");
  }
  render(
    <CatalogField
      field={{ ...field, scalar: field.scalar }}
      value={"😀".repeat(200)}
      onChange={vi.fn()}
    />,
  );
  const control = screen.getByRole("textbox");
  expect(control.tagName).toBe("TEXTAREA");
  expect(control).toHaveAttribute("rows", "1");
  expect(control).not.toHaveAttribute("maxlength");
  expect(screen.getByText("Characters: 200/200")).toBeVisible();
});

it("does not silently strip LF from an authored single-line action", () => {
  const field = definition.catalog.inputFields.find((item) => item.name === "reminderAction")!;
  if (field.scalar === null) {
    throw new Error("Missing action scalar owner");
  }
  const changed = vi.fn();
  render(<CatalogField field={{ ...field, scalar: field.scalar }} value="" onChange={changed} />);
  fireEvent.change(screen.getByRole("textbox"), { target: { value: "first\nsecond" } });
  expect(changed).toHaveBeenCalledWith("first\nsecond");
});

it("offers country choices without a typing rule", () => {
  render(<CatalogField field={country} value="LV" onChange={vi.fn()} />);
  const input = screen.getByRole("combobox");
  fireEvent.focus(input);
  expect(screen.queryByText("Use an officially assigned ISO 3166-1 code or XK.")).toBeNull();
});

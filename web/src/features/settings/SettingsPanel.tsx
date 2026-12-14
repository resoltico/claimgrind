import { PresentedValue } from "../../components/PresentedValue";
import { renderIsolatedValues } from "../../presentation/messages";
import { guardedDeparture } from "../../routing/navigation";
import { ChoiceControl } from "../../ui/TextField";
import { Select } from "../../ui/Select";
import { Section } from "../../ui/Section";
import { Button } from "../../ui/Button";
import { useSystemMode } from "../../theme/useSystemMode";
import "./settings.css";
import { useId } from "react";
import {
  presentationLanguageOptions,
  presentationDisplayOptions,
  presentationPseudolanguage,
} from "@contracts/client";
import { usePresentation } from "../../presentation/context";
import {
  resolveDisplayLocale,
  resolveLanguage,
  modes,
  accents,
  defaults,
} from "../../presentation/preferences";

const modeLabels = {
  system: "ui.themeSystem",
  light: "ui.themeLight",
  dark: "ui.themeDark",
} as const;
const accentLabels = { green: "ui.accentGreen", blue: "ui.accentBlue" } as const;
const preferencesStatus = (p: ReturnType<typeof usePresentation>): string => {
  if (p.persistenceFailed) {
    return p.text("ui.preferencesNotSaved");
  }
  const change = p.changed;
  if (change === null) {
    return "";
  }
  switch (change.kind) {
    case "LANGUAGE":
      return p.text("ui.languageSet", {
        value:
          presentationLanguageOptions.find((option) => option.value === change.language)?.label ??
          change.language,
      });
    case "DISPLAY_LOCALE":
      return p.text("ui.displayLocaleSet", {
        value:
          presentationDisplayOptions.find((option) => option.value === change.displayLocale)
            ?.label ?? change.displayLocale,
      });
    case "MODE":
      return p.text("ui.modeSet", { value: p.text(modeLabels[change.mode]) });
    case "ACCENT":
      return p.text("ui.accentSet", { value: p.text(accentLabels[change.accent]) });
  }
};
export const SettingsPanel = ({ idPrefix }: { idPrefix?: string } = {}) => {
  const p = usePresentation();
  const generatedId = useId();
  const id = idPrefix ?? generatedId;
  const systemMode = useSystemMode();
  const options =
    p.language === presentationPseudolanguage
      ? [
          ...presentationLanguageOptions,
          { value: presentationPseudolanguage, label: p.text("ui.pseudo"), direction: "ltr" },
        ]
      : presentationLanguageOptions;
  return (
    <section className="settings-panel" aria-label={p.text("ui.settings")}>
      <p>{p.text("ui.settingsIntroduction")}</p>
      <Section id={`${id}-language-region`} title={p.text("ui.languageRegion")}>
        <fieldset className="settings-options">
          <legend>{p.text("ui.language")}</legend>
          {options.map((option) => (
            <label key={option.value} className="settings-option">
              <ChoiceControl
                type="radio"
                name={`${id}-language`}
                value={option.value}
                checked={(p.requestedLanguage ?? p.language) === option.value}
                onChange={() => {
                  p.setPreferences({ kind: "LANGUAGE", language: resolveLanguage(option.value) });
                }}
              />
              <span className="settings-option-caption">
                <span lang={option.value} dir={option.direction}>
                  {option.label}
                </span>
                {p.detectedLanguage && p.language === option.value ? (
                  <span className="field-hint" aria-hidden="true">
                    {p.text("ui.detectedLanguage")}
                  </span>
                ) : null}
                {option.direction === "rtl" ? (
                  <span className="field-hint" aria-hidden="true">
                    {p.text("ui.rightToLeft")}
                  </span>
                ) : null}
              </span>
            </label>
          ))}
        </fieldset>
        {p.requestedLanguage === null ? null : <p role="status">{p.text("ui.loadingLanguage")}</p>}
        {p.languageFailure === null ? null : (
          <div role="alert">
            <p>{p.text("ui.languageLoadFailed")}</p>
            <Button variant="secondary" onPress={p.retryLanguage}>
              {p.text("ui.retryLanguage")}
            </Button>
            <Button
              variant="secondary"
              onPress={() => {
                guardedDeparture(() => {
                  window.location.reload();
                });
              }}
            >
              {p.text("ui.reloadInterface")}
            </Button>
          </div>
        )}
        <Select
          id={`${id}-format`}
          label={p.text("ui.displayLocale")}
          value={p.displayLocale}
          options={presentationDisplayOptions.map((option) => ({
            value: option.value,
            label: option.label,
            lang: option.language,
          }))}
          onChange={(value) => {
            p.setPreferences({
              kind: "DISPLAY_LOCALE",
              displayLocale: resolveDisplayLocale(value),
            });
          }}
        />
        <p className="settings-preview">
          {renderIsolatedValues(
            p,
            "ui.formatPreview",
            { date: p.date("2026-11-04"), amount: p.money("1234.50", "EUR") },
            {
              amount: (
                <PresentedValue
                  key="amount"
                  value={{ kind: "MONEY", amount: "1234.50", currency: "EUR", displayScale: 2 }}
                  timeZone="UTC"
                />
              ),
            },
          )}
        </p>
      </Section>
      <Section id={`${id}-appearance`} title={p.text("ui.appearance")}>
        <fieldset className="settings-options">
          <legend>{p.text("ui.theme")}</legend>
          {modes.map((mode) => (
            <label key={mode} className="settings-option">
              <ChoiceControl
                type="radio"
                name={`${id}-mode`}
                value={mode}
                aria-labelledby={`${id}-${mode}-theme-name`}
                aria-describedby={mode === "system" ? `${id}-system-theme-hint` : undefined}
                checked={p.mode === mode}
                onChange={() => {
                  p.setPreferences({ kind: "MODE", mode });
                }}
              />
              <span className="settings-option-caption">
                <span id={`${id}-${mode}-theme-name`}>{p.text(modeLabels[mode])}</span>
                {mode === "system" ? (
                  <span className="field-hint" id={`${id}-system-theme-hint`}>
                    {p.text("ui.currentMode", { value: p.text(modeLabels[systemMode]) })}
                  </span>
                ) : null}
              </span>
            </label>
          ))}
        </fieldset>
        <fieldset className="settings-options settings-accents">
          <legend>{p.text("ui.accent")}</legend>
          {accents.map((accent) => (
            <label key={accent} className="settings-option accent-card">
              <span className="accent-preview" data-accent={accent} aria-hidden="true">
                <span />
                <i />
                <i />
              </span>
              <span className="accent-choice">
                <ChoiceControl
                  type="radio"
                  name={`${id}-accent`}
                  value={accent}
                  aria-describedby={accent === defaults.accent ? `${id}-default-accent` : undefined}
                  checked={p.accent === accent}
                  onChange={() => {
                    p.setPreferences({ kind: "ACCENT", accent });
                  }}
                />
                <span>{p.text(accentLabels[accent])}</span>
              </span>
              {accent === defaults.accent ? (
                <span className="field-hint" id={`${id}-default-accent`} aria-hidden="true">
                  {p.text("ui.defaultAccent")}
                </span>
              ) : null}
            </label>
          ))}
        </fieldset>
        <p>{p.text("ui.themeAccessibility")}</p>
      </Section>
      <span aria-live="polite" className="presentation-status">
        {preferencesStatus(p)}
      </span>
    </section>
  );
};

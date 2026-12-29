import { useId, type ReactNode } from "react";
import { FieldGroup } from "./Field";
import { ControlInput } from "./TextField";
import { ComboBox } from "./ComboBox";
import "./money-field.css";

export const MoneyField = ({
  label,
  groupLabel,
  optional,
  presence,
  hint,
  rule,
  amount,
  currency,
  error,
  disabled,
}: {
  label: string;
  groupLabel: string;
  optional: string | null;
  presence: string;
  hint: string;
  rule: string;
  amount: {
    id: string;
    readOnlyReason: string | undefined;
    fieldName: string;
    value: string;
    onChange: (value: string) => void;
  };
  currency: {
    id: string;
    readOnlyReason: string | undefined;
    label: string;
    hint: string;
    value: string;
    fieldName: string;
    options: ReadonlyArray<{ id: string; label: string }>;
    onChange: (value: string) => void;
  };
  error?: ReactNode;
  disabled: boolean;
}) => {
  const id = useId();
  const hintId = `${id}-hint`;
  const errorId = `${id}-error`;
  const currencyHintId = `${id}-currency-hint`;
  const presenceId = `${id}-presence`;
  const invalid = error !== undefined;
  const describedBy = (ownHintId: string, readOnlyReason: string | undefined) =>
    [ownHintId, presenceId, invalid ? errorId : undefined, readOnlyReason]
      .filter((part) => part !== undefined)
      .join(" ");
  return (
    <FieldGroup>
      <div
        className="text-field"
        role="group"
        aria-label={groupLabel}
        aria-describedby={presenceId}
      >
        <div className="field-label-row">
          <label htmlFor={amount.id}>{label}</label>
          {optional === null ? null : <span className="field-hint">{optional}</span>}
        </div>
        <div className="control-box field-control-group money-field">
          <ControlInput
            id={amount.id}
            name={amount.id}
            value={amount.value}
            data-field-name={amount.fieldName}
            inputMode="decimal"
            autoComplete="off"
            dir="ltr"
            disabled={disabled}
            aria-invalid={invalid || undefined}
            readOnly={amount.readOnlyReason !== undefined}
            aria-describedby={describedBy(hintId, amount.readOnlyReason)}
            onChange={(event) => {
              amount.onChange(event.currentTarget.value);
            }}
          />
          <ComboBox
            compact
            id={currency.id}
            inputName={currency.id}
            label={currency.label}
            invalid={invalid}
            readOnly={currency.readOnlyReason !== undefined}
            describedBy={describedBy(currencyHintId, currency.readOnlyReason)}
            value={currency.value}
            items={currency.options.filter(
              (item) =>
                currency.value.length === 3 || item.id.startsWith(currency.value.toUpperCase()),
            )}
            disabled={disabled}
            fieldName={currency.fieldName}
            onChange={currency.onChange}
            onSelect={currency.onChange}
          />
        </div>
        <div id={hintId} className="field-description">
          {hint} {rule === "" ? null : <span className="field-rule">{rule}</span>}
        </div>
        <div id={currencyHintId} className="field-description">
          {currency.hint}
        </div>
        <div id={presenceId} className="field-description">
          {presence}
        </div>
        {invalid ? (
          <div id={errorId} className="field-error">
            {error}
          </div>
        ) : null}
      </div>
    </FieldGroup>
  );
};

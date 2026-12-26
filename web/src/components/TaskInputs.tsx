import { useState } from "react";
import { exactAmount, moneyMinorUnits } from "../presentation/format";
import { RadioGroup } from "../ui/RadioGroup";
import { codeSuggestions } from "../presentation/codeSuggestions";
import { TextInput } from "../ui/TextField";
import { MoneyField } from "../ui/MoneyField";
import { Select } from "../ui/Select";
import { grantFields, grantScope, grantTarget } from "../operation/grantTargetDraft";
import { affordanceSeed, type OperationAffordance } from "../operation/affordances";
import { usePresentation } from "../presentation/context";
import { renderCatalogKey } from "../presentation/messages";
import { isTerm, isVocabulary } from "../presentation/terms";
import { CatalogField } from "./CatalogField";
import { LookupInput } from "./LookupInput";
import { editGrantInput } from "../operation/operationDraft";
import { inputChoiceRestriction } from "../operation/inputChoices";
import { CorrectionInputs } from "./CorrectionInputs";
import { NoticeView } from "../presentation/Message";
import { productMetadata } from "../protocol/productMetadata";
import { taskInput, taskScalar } from "../protocol/taskCatalog";
import {
  relatedCaseDraft,
  isFormCollection,
  isLocalizedAmount,
  formValueText,
  type FormValues,
  type FormValue,
} from "../protocol/forms";
import type { CurrentCase } from "../protocol/types";
import type { Notice } from "../protocol/notices";
import type { OperationTaskDefinition, TaskInputId, OperationBinding } from "@contracts/client";

type Input = OperationTaskDefinition["inputs"][number];
type Props = {
  affordance?: OperationAffordance | undefined;
  task: OperationTaskDefinition;
  binding: OperationBinding;
  /** Null while access is checked. */
  current: CurrentCase | null;
  caseId: string | null;
  values: FormValues;
  disabled: boolean;
  /** Inputs whose value is hidden while access is checked, and the text that says so. */
  hidden?: { inputs: ReadonlySet<string>; reasonId: string } | undefined;
  errors: Readonly<Record<string, Notice>>;
  constraintValues?: FormValues | undefined;
  onChange: (input: string, value: FormValue) => void;
  onFieldsChange: (values: FormValues, remove?: ReadonlyArray<string>) => void;
};
import { taskRowInputKey } from "../operation/taskIssues";
const caption = (p: ReturnType<typeof usePresentation>, id: TaskInputId, value: string): string => {
  const { vocabulary } = taskInput(id);
  if (vocabulary === null || !isVocabulary(vocabulary) || !isTerm(vocabulary, value)) {
    throw new Error("The declared choice has no Core presentation term.");
  }
  return p.term(vocabulary, value);
};
const choicesFor = (
  input: Input,
  affordance: OperationAffordance | undefined,
): ReadonlyArray<string> => {
  const narrowed: Readonly<Record<string, ReadonlyArray<string>>> | undefined = affordance?.choices;
  return narrowed?.[input.id] ?? input.choices;
};
const seed = (affordance: OperationAffordance | undefined, id: TaskInputId): string =>
  formValueText(affordanceSeed(affordance, id));
const ErrorText = ({ value, id }: { value: Notice | undefined; id?: string }) =>
  value === undefined ? null : (
    <p role="alert" id={id}>
      <NoticeView value={value} />
    </p>
  );
const hiddenReason = ({ hidden }: Pick<Props, "hidden">, input: Input) =>
  hidden?.inputs.has(input.id) === true ? hidden.reasonId : undefined;
const describedBy = (...ids: ReadonlyArray<string | null | undefined>) =>
  ids.filter((id) => id !== null && id !== undefined).join(" ") || undefined;
const helpIds = (hintId: string | null, error: Notice | undefined, key: string) =>
  [hintId === null ? null : `${key}-hint`, error === undefined ? null : `${key}-error`]
    .filter((id) => id !== null)
    .join(" ") || undefined;
const TaskInputHelp = ({
  metadata,
  error,
  control,
}: {
  metadata: { hintId: ReturnType<typeof taskInput>["hintId"] };
  error: Notice | undefined;
  control: string;
}) => {
  const p = usePresentation();
  return (
    <>
      {metadata.hintId === null ? null : (
        <p id={`${control}-hint`} className="field-description">
          {renderCatalogKey(p, metadata.hintId)}
        </p>
      )}
      <ErrorText value={error} id={`${control}-error`} />
    </>
  );
};
type InputProps = Props & { defaults: FormValues };
type ControlProps = InputProps & {
  input: Input;
  errorKey?: string;
  sharedErrorId?: string;
  required?: boolean;
};
const choiceHint = (input: Input, props: Props, offered: ReadonlyArray<string>, value: string) => {
  if (!offered.includes(value)) {
    return "ui.choiceNotOffered";
  }
  const restriction = inputChoiceRestriction(input, value, {
    ...props.constraintValues,
    ...grantFields(props.values),
  });
  return restriction === undefined ? null : (restriction.messageId ?? "ui.choiceNotOffered");
};
const ChoiceInput = ({ input, errorKey = input.id, ...props }: ControlProps) => {
  const p = usePresentation();
  const metadata = taskInput(input.id);
  const label = renderCatalogKey(p, metadata.labelId);
  const error = props.errors[errorKey];
  const offered = choicesFor(input, props.affordance);
  const selected = formValueText(
    Object.hasOwn(props.values, input.id) ? props.values[input.id] : props.defaults[input.id],
  );
  const options =
    offered.includes(selected) || !input.choices.some((value) => value === selected)
      ? offered
      : [...offered, selected];
  const optional = input.mode === "OPTIONAL";
  const radioOptions = options.map((value) => {
    const hint = choiceHint(input, props, offered, value);
    return {
      value,
      label: caption(p, input.id, value),
      unavailable: hint === null ? undefined : renderCatalogKey(p, hint),
    };
  });
  return (
    <RadioGroup
      id={`field-${errorKey}`}
      name={errorKey}
      label={label}
      disabled={props.disabled}
      invalid={error !== undefined}
      describedBy={describedBy(
        helpIds(metadata.hintId, error, errorKey),
        hiddenReason(props, input),
      )}
      readOnly={hiddenReason(props, input) !== undefined}
      value={selected}
      options={
        optional
          ? [{ value: "", label: p.text("ui.leaveUnchanged") }, ...radioOptions]
          : radioOptions
      }
      onChange={(value) => {
        if (metadata.kind === "GROUP" && value === "") {
          props.onFieldsChange({}, [input.id]);
        } else {
          props.onChange(input.id, value);
        }
      }}
    >
      <TaskInputHelp metadata={metadata} error={error} control={errorKey} />
    </RadioGroup>
  );
};
const isPeopleReference = (task: Props["task"], input: Input) =>
  task.subject === "PEOPLE" && input.id === "field:caseReference";

const catalogField = (input: Input) =>
  productMetadata.catalog.fields.find((field) => field.name === taskInput(input.id).key);

const amountRule = (p: ReturnType<typeof usePresentation>, currency: string): string => {
  const minorUnits = moneyMinorUnits(currency);
  const example = exactAmount(
    minorUnits === undefined ? "1234.56" : "1234",
    p.displayLocale,
    currency,
  );
  return minorUnits === undefined
    ? p.text("ui.amountEntryExample", { example })
    : p.text("ui.amountEntryCurrencyExample", { example, digits: p.integer(minorUnits) });
};

const matchingCurrency = (task: OperationTaskDefinition, input: Input) => {
  const section = catalogField(input)?.section;
  if (section === undefined || section === null) {
    return undefined;
  }
  return task.inputs.find((member) => {
    const candidate = catalogField(member);
    return candidate?.section === section && candidate.scalar.kind === "CURRENCY";
  });
};

const retainedChoice = (input: Input, affordance: ControlProps["affordance"]) =>
  input.retainedChoiceLabel === null
    ? {}
    : { retainedChoice: { value: seed(affordance, input.id), labelId: input.retainedChoiceLabel } };

const scalarInput = (
  p: ReturnType<typeof usePresentation>,
  input: Input,
  { task, values }: Pick<ControlProps, "task" | "values">,
) => {
  const field = taskScalar(input.id);
  const original = values[input.id];
  const text = formValueText(original);
  if (field?.scalar.kind !== "AMOUNT") {
    return { field, value: text, rule: undefined };
  }
  const currency = matchingCurrency(task, input);
  const value = isLocalizedAmount(original) ? text : exactAmount(text, p.displayLocale);
  const rule = amountRule(
    p,
    formValueText(currency === undefined ? undefined : values[currency.id]),
  );
  return { field, value, rule };
};

const InputControl = ({
  input,
  errorKey = input.id,
  sharedErrorId,
  required,
  ...props
}: ControlProps) => {
  const p = usePresentation();
  const peopleReference = isPeopleReference(props.task, input);
  const metadata = peopleReference ? { ...taskInput(input.id), hintId: null } : taskInput(input.id);
  const label = renderCatalogKey(p, metadata.labelId);
  const error = props.errors[errorKey];
  if (input.choices.length > 0) {
    return <ChoiceInput input={input} errorKey={errorKey} {...props} />;
  }
  const { field, value, rule } = scalarInput(p, input, props);
  const optional = input.mode === "OPTIONAL" && required !== true;
  const common = {
    optional,
    inputName: errorKey,
    value,
    disabled: props.disabled,
    readOnlyReason: hiddenReason(props, input),
    error,
    sharedErrorId,
    onChange: (next: string) => {
      if (optional && next === "" && !input.clearable) {
        props.onFieldsChange({}, [input.id]);
      } else {
        props.onChange(input.id, next);
      }
    },
  };
  if (input.choicesFrom !== null && props.caseId !== null) {
    return (
      <LookupInput
        {...common}
        optional={optional || input.clearable}
        metadata={metadata}
        checking={props.hidden !== undefined}
        caseId={props.caseId}
        lookup={input.choicesFrom}
        {...retainedChoice(input, props.affordance)}
      />
    );
  }
  if (field !== undefined) {
    return (
      <CatalogField
        {...common}
        field={field}
        {...(rule === undefined ? {} : { rule })}
        {...(peopleReference ? { description: p.text("label.existingCaseSelectionHint") } : {})}
      />
    );
  }
  return (
    <div className="text-field">
      <label className="field-label-row" htmlFor={errorKey}>
        {label}
      </label>
      <TextInput
        id={errorKey}
        name={errorKey}
        type="text"
        autoComplete="off"
        dir="auto"
        value={formValueText(props.values[input.id])}
        disabled={props.disabled}
        readOnly={hiddenReason(props, input) !== undefined}
        aria-invalid={error !== undefined || undefined}
        aria-describedby={describedBy(
          helpIds(metadata.hintId, error, errorKey),
          hiddenReason(props, input),
        )}
        onChange={(event) => {
          props.onChange(input.id, event.target.value);
        }}
      />
      <TaskInputHelp metadata={metadata} error={error} control={errorKey} />
    </div>
  );
};

const PairedInputs = ({ input, peer, ...props }: InputProps & { input: Input; peer: Input }) => {
  const p = usePresentation();
  const amountField = catalogField(input);
  const currencyField = catalogField(peer);
  if (amountField === undefined || currencyField === undefined) {
    throw new Error("Money fields require both catalog members.");
  }
  const amountError = props.errors[input.id];
  const currencyError = props.errors[peer.id];
  const currencies = codeSuggestions(p.language === "en-XA" ? "en" : p.language, true);
  const label = renderCatalogKey(p, taskInput(input.id).labelId);
  const currencyLabel = renderCatalogKey(p, taskInput(peer.id).labelId);
  const currency = formValueText(props.values[peer.id]);
  const optional = props.task.creates && input.mode === "OPTIONAL" && peer.mode === "OPTIONAL";
  const change = (id: TaskInputId, value: string) => {
    if (optional && value === "") {
      props.onFieldsChange({}, [id]);
    } else {
      props.onChange(id, value);
    }
  };
  return (
    <MoneyField
      label={label}
      groupLabel={p.text("ui.pairedFacts", { first: label, second: currencyLabel })}
      optional={optional ? p.text("label.optional") : null}
      presence={p.text(optional ? "label.moneyPairOptional" : "label.moneyPairTogether")}
      hint={p.hint(amountField)}
      rule={amountRule(p, currency)}
      disabled={props.disabled}
      amount={{
        id: input.id,
        readOnlyReason: hiddenReason(props, input),
        fieldName: amountField.name,
        value: isLocalizedAmount(props.values[input.id])
          ? formValueText(props.values[input.id])
          : exactAmount(
              formValueText(props.values[input.id]),
              p.displayLocale,
              input.mode === "UPDATE" ? currency : undefined,
            ),
        onChange: (value) => {
          change(input.id, value);
        },
      }}
      currency={{
        id: peer.id,
        readOnlyReason: hiddenReason(props, peer),
        label: currencyLabel,
        hint: p.hint(currencyField),
        value: currency,
        fieldName: currencyField.name,
        options: currencies.map(({ code }) => ({ id: code, label: code })),
        onChange: (value) => {
          change(peer.id, value);
        },
      }}
      {...(amountError === undefined && currencyError === undefined
        ? {}
        : {
            error: (
              <>
                <ErrorText value={amountError} />
                <ErrorText value={currencyError} />
              </>
            ),
          })}
    />
  );
};

const permitted = (input: Input, props: Props): boolean => {
  const editable =
    props.affordance === undefined ? undefined : new Set<string>(props.affordance.editable);
  const authored = input.source === "AUTHORED";
  const scoped =
    input.id !== "field:caseReference" ||
    props.task.subject !== "PEOPLE" ||
    grantScope(props.values) === "CASE";
  return authored && (editable === undefined || editable.has(input.id)) && scoped;
};
const maySelectGrantTarget = (editable: ReadonlyArray<string> | undefined) =>
  editable === undefined ||
  editable.includes("input:caseId") ||
  editable.includes("field:caseReference");
const GrantTargetInput = ({
  inputs,
  errorKey,
  editableTarget,
  ...props
}: InputProps & {
  inputs: ReadonlyArray<Input>;
  errorKey?: (id: TaskInputId) => string;
  editableTarget?: ReadonlyArray<string>;
}) => {
  const p = usePresentation();
  const raw = grantTarget(props.values);
  const scope = inputs.find((input) => input.id === "input:scope");
  const selected = raw.selection;
  const active = inputs.find(
    (input) => input.id === (selected.kind === "ID" ? "input:caseId" : "field:caseReference"),
  );
  const editable: ReadonlyArray<string> | undefined = editableTarget ?? props.affordance?.editable;
  const maySelect = maySelectGrantTarget(editable);
  const disabled = (id: TaskInputId) =>
    props.disabled || (editable !== undefined && !editable.includes(id));
  const key = (id: TaskInputId) => errorKey?.(id) ?? id;
  const set = (selection: typeof raw.selection) => {
    props.onChange("input:scope", { kind: "GRANT_TARGET", selection });
  };
  const fields = grantFields({ ...props.values, "input:scope": raw });
  return (
    <>
      {scope === undefined ? null : (
        <InputControl
          {...props}
          input={scope}
          disabled={disabled(scope.id)}
          values={fields}
          errorKey={key(scope.id)}
          onChange={(_id, value) => {
            set(
              value === "INSTALLATION" ? { kind: "INSTALLATION" } : { kind: "REFERENCE", text: "" },
            );
          }}
        />
      )}
      {"text" in selected ? (
        <>
          {maySelect ? (
            <Select
              label={p.text("label.caseSelection")}
              value={selected.kind}
              disabled={props.disabled}
              options={[
                { value: "REFERENCE", label: p.fieldLabel("caseReference") },
                { value: "ID", label: p.fieldLabel("caseId") },
              ]}
              onChange={(value) => {
                set({ kind: value === "ID" ? "ID" : "REFERENCE", text: "" });
              }}
            />
          ) : null}
          {active === undefined ? null : (
            <InputControl
              {...props}
              input={active}
              required
              disabled={disabled(active.id)}
              values={fields}
              errorKey={key(active.id)}
              onChange={(_id, value) => {
                set({ kind: selected.kind, text: formValueText(value) });
              }}
            />
          )}
        </>
      ) : null}
    </>
  );
};
const RelatedCaseInput = ({ input, ...props }: InputProps & { input: Input }) => {
  const p = usePresentation();
  const draft = relatedCaseDraft(props.values[input.id]);
  const error = props.errors[input.id];
  const label =
    draft.mode === "ID" ? "field.relatedCaseId.label" : "field.relatedCaseReference.label";
  return (
    <div className="task-field-wide">
      <Select
        label={p.text("label.caseSelection")}
        value={draft.mode}
        disabled={props.disabled}
        options={[
          { value: "REFERENCE", label: p.text("field.relatedCaseReference.label") },
          { value: "ID", label: p.text("field.relatedCaseId.label") },
        ]}
        onChange={(value) => {
          props.onChange(input.id, {
            kind: "RELATED_CASE",
            mode: value === "ID" ? "ID" : "REFERENCE",
            text: "",
          });
        }}
      />
      <label className="field-label-row" htmlFor={input.id}>
        {p.text(label)}
      </label>
      <TextInput
        id={input.id}
        name={input.id}
        type="text"
        autoComplete="off"
        dir="ltr"
        value={draft.text}
        disabled={props.disabled}
        readOnly={hiddenReason(props, input) !== undefined}
        aria-required="true"
        aria-invalid={error !== undefined || undefined}
        aria-describedby={describedBy(helpIds(null, error, input.id), hiddenReason(props, input))}
        onChange={(event) => {
          props.onChange(input.id, { ...draft, text: event.target.value });
        }}
      />
      <TaskInputHelp metadata={taskInput(input.id)} error={error} control={input.id} />
    </div>
  );
};

const isGrantInput = (input: Input) =>
  ["input:scope", "input:caseId", "field:caseReference"].includes(input.id);

const Fields = ({
  inputs,
  showSections = false,
  ...props
}: InputProps & { inputs: ReadonlyArray<Input>; showSections?: boolean }) => {
  const p = usePresentation();
  const render = (input: Input) => {
    if (input.id === "input:relatedCase") {
      return <RelatedCaseInput key={input.id} input={input} {...props} />;
    }
    if (inputs.some((owner) => owner.pairedWith === input.id)) {
      return null;
    }
    const peer = inputs.find((candidate) => candidate.id === input.pairedWith);
    if (peer !== undefined) {
      return (
        <div key={input.id}>
          <PairedInputs input={input} peer={peer} {...props} />
        </div>
      );
    }
    const scalar = taskScalar(input.id)?.scalar;
    const narrative = scalar?.kind === "PLAIN_TEXT" && scalar.allowsLineFeed;
    const wide = input.choices.length > 0 || narrative;
    return (
      <div key={input.id} className={wide ? "task-field-wide" : undefined}>
        <InputControl input={input} {...props} />
      </div>
    );
  };
  const hasGrantTarget =
    props.task.subject === "PEOPLE" &&
    props.task.inputs.some((input) => input.id === "input:scope") &&
    inputs.some(isGrantInput);
  const sections = new Map<NonNullable<ReturnType<typeof catalogField>>["section"], Input[]>();
  for (const input of inputs) {
    if (hasGrantTarget && isGrantInput(input)) {
      continue;
    }
    const section = showSections ? (catalogField(input)?.section ?? null) : null;
    const fields = sections.get(section);
    if (fields === undefined) {
      sections.set(section, [input]);
    } else {
      fields.push(input);
    }
  }
  return (
    <>
      {hasGrantTarget && <GrantTargetInput {...props} inputs={props.task.inputs} />}
      {[...sections].map(([section, fields]) =>
        section === null ? (
          <div className="task-field-grid" key="ungrouped">
            {fields.map(render)}
          </div>
        ) : (
          <section className="task-field-section" key={section}>
            <h3>{p.term("section", section)}</h3>
            <div className="task-field-grid">{fields.map(render)}</div>
          </section>
        ),
      )}
    </>
  );
};
const CollectionRows = ({
  collection,
  ...props
}: InputProps & { collection: OperationTaskDefinition["collections"][number] }) => {
  const p = usePresentation();
  const value = props.values[collection.id];
  const rows = isFormCollection(value) ? value.rows : [];
  const hasGrantTarget = collection.inputs.some(isGrantInput);
  const update = (next: typeof rows) => {
    props.onChange(collection.id, { kind: "COLLECTION", rows: next });
  };
  return (
    <section
      className="task-collection"
      id={`field-${collection.id}`}
      aria-labelledby={`label-${collection.id}`}
    >
      <h3 id={`label-${collection.id}`}>{renderCatalogKey(p, collection.labelId)}</h3>
      {rows.map((row, index) => (
        <fieldset key={row.key} disabled={props.disabled} className="collection-item">
          <legend>{p.text(collection.itemLabelId, { number: p.integer(index + 1) })}</legend>
          {hasGrantTarget && (
            <GrantTargetInput
              {...props}
              defaults={collection.defaults}
              inputs={collection.inputs}
              editableTarget={collection.inputs.map((input) => input.id)}
              values={row.values}
              current={null}
              errorKey={(id) => taskRowInputKey(collection.id, row.key, id)}
              onChange={(id, nextValue) => {
                update(
                  rows.map((previous) =>
                    previous.key === row.key
                      ? { ...previous, values: editGrantInput(previous.values, id, nextValue) }
                      : previous,
                  ),
                );
              }}
            />
          )}
          {collection.inputs
            .filter((input) => !hasGrantTarget || !isGrantInput(input))
            .map((input) => (
              <InputControl
                key={input.id}
                {...props}
                input={input}
                defaults={collection.defaults}
                current={null}
                constraintValues={props.values}
                values={row.values}
                errorKey={taskRowInputKey(collection.id, row.key, input.id)}
                onChange={(id, nextValue) => {
                  update(
                    rows.map((previous) =>
                      previous.key === row.key
                        ? { ...previous, values: editGrantInput(previous.values, id, nextValue) }
                        : previous,
                    ),
                  );
                }}
              />
            ))}
          <button
            type="button"
            disabled={props.disabled || rows.length <= collection.minimumRows}
            onClick={() => {
              update(rows.filter((previous) => previous.key !== row.key));
            }}
          >
            {renderCatalogKey(p, collection.removeLabelId)}
          </button>
        </fieldset>
      ))}
      <ErrorText value={props.errors[collection.id] ?? props.errors[collection.input]} />
      <button
        type="button"
        disabled={props.disabled || rows.length >= collection.maximumRows}
        onClick={() => {
          update([
            ...rows,
            {
              key: crypto.randomUUID(),
              values: { ...collection.defaults },
            },
          ]);
        }}
      >
        {renderCatalogKey(p, collection.addLabelId)}
      </button>
    </section>
  );
};
const caseGroups = (current: CurrentCase | null) =>
  (current?.screen.currentGroups ?? []).map(({ group }) => group);
/**
 * The groups that show the case's present facts beside their fields. A mask hides the case, but
 * must not move a field to another place in the form: that would replace it, and lose its focus.
 */
const useComparedGroups = (current: CurrentCase | null): ReadonlyArray<string | null> => {
  const present = caseGroups(current);
  const [shown, setShown] = useState(present);
  if (current !== null && JSON.stringify(shown) !== JSON.stringify(present)) {
    setShown(present);
  }
  return current === null ? shown : present;
};
export const TaskInputs = (props: Props) => {
  const visible = props.task.inputs.filter((input) => permitted(input, props));
  const selected: Record<string, FormValue> = {};
  for (const input of visible) {
    if (input.mode === "UPDATE") {
      const previous = affordanceSeed(props.affordance, input.id);
      if (previous !== undefined) {
        selected[input.id] = previous;
      }
    }
  }
  const values = { ...selected, ...props.values };
  const inputProps = { ...props, values, defaults: props.task.defaults };
  const selectors = visible.filter((input) => taskInput(input.id).kind === "GROUP");
  const sectionName = (input: Input) => taskInput(input.id).group;
  const compared = useComparedGroups(props.current);
  const grouped = visible.filter(
    (input) => input.mode === "UPDATE" && compared.includes(sectionName(input)),
  );
  const groups = new Set([...selectors, ...grouped].map(sectionName));
  const ordinary = visible.filter((input) => !groups.has(sectionName(input)));
  return (
    <>
      <Fields inputs={ordinary} showSections {...inputProps} />
      {[...groups].map((group) => {
        const selector = selectors.find((input) => sectionName(input) === group);
        const fields = visible.filter(
          (input) => taskInput(input.id).kind === "FIELD" && sectionName(input) === group,
        );
        return (
          <section className="correction-group" key={group}>
            {selector === undefined ? null : <InputControl input={selector} {...inputProps} />}
            {fields.length === 0 ? null : (
              <CorrectionInputs group={group} current={props.current}>
                <Fields inputs={fields} {...inputProps} />
              </CorrectionInputs>
            )}
          </section>
        );
      })}
      {props.task.collections.map((collection) => (
        <CollectionRows key={collection.id} collection={collection} {...inputProps} />
      ))}
    </>
  );
};

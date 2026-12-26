import type { OperationAffordance } from "../../operation/affordances";
import { Button } from "../../ui/Button";
import { Select } from "../../ui/Select";
import { focusField, OperationErrors } from "./OperationErrors";
import { useRef, useEffect, useLayoutEffect, type RefObject, type SyntheticEvent } from "react";
import { TaskInputs } from "../../components/TaskInputs";
import { ScreenView } from "../../ui/ScreenView";
import { usePresentation } from "../../presentation/context";
import { renderCatalogKey } from "../../presentation/messages";
import { taskForAct, taskInput } from "../../protocol/taskCatalog";
import type { CurrentCase } from "../../protocol/types";
import type { FormValues, FormValue } from "../../protocol/forms";
import type { Notice, OutcomeNotice } from "../../protocol/notices";
import type { HumanRejection, OperationTaskDefinition, OperationBinding } from "@contracts/client";

import type { OperationSelection } from "../../protocol/operationCatalog";

type FormModel = {
  affordance?: OperationAffordance | null | undefined;
  entry: OperationSelection;
  task: OperationTaskDefinition;
  bindingSource: OperationBinding;
  values: FormValues;
  fieldErrors: Readonly<Record<string, Notice>>;
  rejection: HumanRejection | null;
  notice: OutcomeNotice | null;
  busy: boolean;
  masked: boolean;
  hiddenInputs: ReadonlySet<string>;
  compose: (input: string) => void;
  editorCaseId: string | null;
  revalidating: boolean;
  phase: string;
  priorUncertain: boolean;
  conflict: unknown;
  edit: (input: string, value: FormValue) => void;
  editFields: (values: FormValues, omitted?: ReadonlyArray<string>) => void;
  preview: () => Promise<void>;
};
export type OperationFormProps = {
  model: FormModel;
  current: CurrentCase | null;
  offered: ReadonlyArray<string>;
  onAct: (kind: string) => void;
  actPickerLabel?: string;
  onClose?: () => void;
  formId?: string;
  onMount?: (form: HTMLFormElement) => void;
  onFieldBlur?: (control: EventTarget | null) => void;
  capturedInputs?: boolean;
  /** Id of the text that says that access is being checked. */
  checkingId?: string;
};
const FormContext = ({ current, task }: { current: CurrentCase | null; task: string }) =>
  current === null ? null : (
    <ScreenView
      view={{
        regions: current.screen.regions
          .filter(
            (region) =>
              region.role === "CONTEXT" &&
              region.actions?.some((action) => action.task === task) === true,
          )
          .map(({ actions: _actions, ...region }) => region),
      }}
      timeZone={current.basis.observation.timeZone}
    />
  );
const hiddenInputs = ({ masked, hiddenInputs: inputs }: FormModel, reasonId?: string) =>
  masked && reasonId !== undefined ? { inputs, reasonId } : undefined;
const OperationInputs = ({
  model,
  current,
  offered,
  capturedInputs,
  checkingId,
}: OperationFormProps) => {
  const p = usePresentation();
  const creation = model.task.creates && model.editorCaseId === null;
  const allowed = offered.includes(model.entry.kind);
  return (
    <>
      <p className="operation-meaning">{renderCatalogKey(p, model.task.meaningId)}</p>
      <FormContext current={current} task={model.task.id} />
      {model.task.inputs.some((input) => taskInput(input.id).kind === "GROUP") ? (
        <p>{p.text("label.correctionSelection")}</p>
      ) : null}
      {capturedInputs === true || (offered.length === 0 && !creation) ? null : (
        <TaskInputs
          task={model.task}
          affordance={model.affordance ?? undefined}
          binding={model.bindingSource}
          current={current}
          caseId={model.editorCaseId}
          values={model.values}
          disabled={
            model.busy ||
            model.revalidating ||
            model.phase === "REVIEWING" ||
            (!allowed && !creation)
          }
          hidden={hiddenInputs(model, checkingId)}
          errors={model.fieldErrors}
          onChange={model.edit}
          onFieldsChange={model.editFields}
        />
      )}
    </>
  );
};
const noticeNumbers = new WeakMap<OutcomeNotice, number>();
let noticesNumbered = 0;
/** Tells notices apart without keeping one, because a notice can name a private fact. */
const noticeNumber = (notice: OutcomeNotice): number => {
  const known = noticeNumbers.get(notice);
  if (known !== undefined) {
    return known;
  }
  noticesNumbered += 1;
  noticeNumbers.set(notice, noticesNumbered);
  return noticesNumbered;
};
const isTextControl = (target: EventTarget): target is HTMLInputElement | HTMLTextAreaElement =>
  target instanceof HTMLInputElement || target instanceof HTMLTextAreaElement;
type Caret = { start: number; end: number; direction: "forward" | "backward" | "none" };
/** Hiding a value moves the caret of its field; this puts it back with the value. */
const useKeptCaret = (masked: boolean) => {
  const caret = useRef<{ control: Element; at: Caret } | null>(null);
  useLayoutEffect(() => {
    const kept = caret.current;
    if (
      !masked &&
      kept !== null &&
      kept.control === document.activeElement &&
      isTextControl(kept.control)
    ) {
      kept.control.setSelectionRange(kept.at.start, kept.at.end, kept.at.direction);
    }
  }, [masked]);
  return (event: SyntheticEvent) => {
    const { target } = event;
    if (
      !masked &&
      isTextControl(target) &&
      target.selectionStart !== null &&
      target.selectionEnd !== null
    ) {
      caret.current = {
        control: target,
        at: {
          start: target.selectionStart,
          end: target.selectionEnd,
          direction: target.selectionDirection ?? "none",
        },
      };
    }
  };
};
export const OperationForm = (props: OperationFormProps) => {
  const { model, offered, onMount, onFieldBlur } = props;
  const p = usePresentation();
  const form = useRef<HTMLFormElement>(null);
  useEffect(() => {
    const element = form.current;
    if (element === null) {
      return;
    }
    onMount?.(element);
    const remember = (event: FocusEvent) => {
      onFieldBlur?.(event.target);
    };
    element.addEventListener("focusout", remember);
    return () => {
      element.removeEventListener("focusout", remember);
    };
  }, [onMount, onFieldBlur]);
  const rememberCaret = useKeptCaret(model.masked);
  const announced = useRef<number | null>(null);
  useEffect(() => {
    const element = form.current;
    if (model.masked) {
      // The same notice comes back afterwards and must not take the focus again.
      return;
    }
    const shown = model.notice === null ? null : noticeNumber(model.notice);
    const known = announced.current === shown;
    announced.current = shown;
    if (model.notice === null || known || element === null) {
      return;
    }
    const selection = Object.entries(model.fieldErrors).find(
      ([, notice]) =>
        notice.kind === "humanIssues" &&
        notice.issues.some(
          ({ input }) =>
            input === "input:scope" ||
            input === "input:caseId" ||
            input === "field:caseReference" ||
            input === "input:relatedCase",
        ),
    );
    if (selection === undefined || !focusField(selection[0], element)) {
      element.querySelector<HTMLElement>("[data-error-summary]")?.focus();
    }
  }, [model.fieldErrors, model.notice, model.masked]);
  const allowed = offered.includes(model.entry.kind);
  return (
    <form
      className="operation-form"
      id={props.formId}
      ref={form}
      onSelect={rememberCaret}
      onCompositionStart={(event) => {
        if (isTextControl(event.target)) {
          model.compose(event.target.name);
        }
      }}
      onSubmit={(event) => {
        event.preventDefault();
        if (allowed && !model.masked && model.conflict === null && !model.revalidating) {
          void model.preview();
        }
      }}
    >
      <OperationErrors model={model} />
      {props.actPickerLabel === undefined || offered.length < 2 ? null : (
        <Select
          id="act-picker"
          label={props.actPickerLabel}
          value={model.entry.kind}
          disabled={model.busy || model.phase === "REVIEWING" || model.priorUncertain}
          options={offered.map((act) => ({
            value: act,
            label: renderCatalogKey(p, taskForAct(model.entry.subject, act).labelId),
          }))}
          onChange={props.onAct}
        />
      )}
      <OperationInputs {...props} />
    </form>
  );
};
export const OperationFormActions = ({
  model,
  offered,
  onClose,
  formId,
  preview,
}: Omit<OperationFormProps, "onAct"> & { preview: RefObject<HTMLButtonElement | null> }) => {
  const p = usePresentation();
  return (
    <>
      {onClose === undefined ? null : (
        <Button variant="secondary" isDisabled={model.busy} onPress={onClose}>
          {p.text("ui.close")}
        </Button>
      )}
      {model.conflict === null ? (
        <Button
          ref={preview}
          type="submit"
          {...(formId === undefined ? {} : { form: formId })}
          isWaiting={model.masked}
          isDisabled={model.busy || model.revalidating || !offered.includes(model.entry.kind)}
        >
          {p.text(model.phase === "PREVIEWING" ? "ui.previewing" : "label.reviewTitle")}
        </Button>
      ) : null}
    </>
  );
};

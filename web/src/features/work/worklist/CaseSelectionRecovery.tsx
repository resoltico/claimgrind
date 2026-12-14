import { renderCatalogKey } from "../../../presentation/messages";
import { Page } from "../../../ui/Page";
import { TextInput, ChoiceControl } from "../../../ui/TextField";
import { useEffect, useId, useRef, useState } from "react";
import { usePresentation } from "../../../presentation/context";
import { navigate } from "../../../routing/navigation";
import {
  admitsWorklistScalar,
  worklistSelectionInput,
  repairWorklistQuery,
  type SelectionIssue,
  type WorklistAdmission,
} from "../../../routing/worklistQuery";

type InvalidSelection = Extract<WorklistAdmission, { kind: "invalid" }>;

type AuthoredValue = { position: number; value: string };

const authoredValue = (fragment: SelectionIssue["fragments"][number]): AuthoredValue => ({
  position: fragment.position,
  value: fragment.value ?? fragment.raw.slice(fragment.raw.indexOf("=") + 1),
});

const DuplicateChoices = ({
  id,
  label,
  issue,
  chosen,
  onChoose,
}: {
  id: string;
  label: string;
  issue: SelectionIssue;
  chosen: number | null;
  onChoose: (position: number) => void;
}) => {
  const p = usePresentation();
  return (
    <fieldset className="case-selection-choices" aria-describedby={id}>
      <legend>{label}</legend>
      {issue.fragments.map((fragment) => {
        const { position, value } = authoredValue(fragment);
        return (
          <label key={position}>
            <ChoiceControl
              type="radio"
              name={id}
              checked={chosen === position}
              onChange={() => {
                onChoose(position);
              }}
            />
            <bdi>{value === "" ? p.text("label.notRecorded") : value}</bdi>
          </label>
        );
      })}
    </fieldset>
  );
};

const SelectionRemedy = ({
  id,
  label,
  issue,
}: {
  id: string;
  label: string;
  issue: SelectionIssue;
}) => {
  const p = usePresentation();
  if (issue.duplicateScalar === true) {
    return <p id={id}>{p.text("ui.caseSelectionChooseValue")}</p>;
  }
  return (
    <p id={id}>
      {issue.upper === undefined
        ? p.text("ui.caseSelectionRepairField")
        : p.text("diagnostic.CASE_DATE_RANGE", { field: label })}
    </p>
  );
};

const SelectionRepair = ({
  admission,
  issue,
  path,
}: {
  admission: InvalidSelection;
  path: string;
  issue: SelectionIssue;
}) => {
  const p = usePresentation();
  const id = useId();
  const field = issue.key;
  const input = field === undefined ? undefined : worklistSelectionInput(field);
  const label =
    input === undefined ? p.text("ui.unknownFilter") : renderCatalogKey(p, input.labelId);
  const [values, setValues] = useState(() => issue.fragments.map(authoredValue));
  const [chosen, setChosen] = useState<number | null>(null);
  const duplicate = issue.duplicateScalar === true;
  const workingValues = duplicate ? values.filter(({ position }) => position === chosen) : values;
  const canApply =
    field !== undefined &&
    (!duplicate ||
      workingValues.some(({ value }) =>
        admitsWorklistScalar(field, value, path === "/cases/report"),
      ));
  const submit = (next: ReadonlyArray<string>) => {
    navigate(repairWorklistQuery(admission.fragments, issue, next, path));
  };
  return (
    <form
      className="case-selection-repair"
      onSubmit={(event) => {
        event.preventDefault();
        if (canApply) {
          submit(workingValues.map(({ value }) => value));
        }
      }}
    >
      <SelectionRemedy id={id} label={label} issue={issue} />
      {duplicate ? (
        <DuplicateChoices
          id={id}
          label={label}
          issue={issue}
          chosen={chosen}
          onChoose={setChosen}
        />
      ) : null}
      {field === undefined ? (
        <ul aria-label={label}>
          {issue.fragments.map((fragment) => (
            <li key={fragment.position}>
              <bdi>{fragment.raw}</bdi>
            </li>
          ))}
        </ul>
      ) : (
        <div className="case-selection-values">
          {workingValues.map(({ position, value }) => (
            <label key={position}>
              <bdi>{label}</bdi>
              <TextInput
                dir="auto"
                aria-invalid={duplicate ? !canApply : true}
                aria-describedby={id}
                value={value}
                onChange={(event) => {
                  const next = event.currentTarget.value;
                  setValues((previous) =>
                    previous.map((item) =>
                      item.position === position ? { position, value: next } : item,
                    ),
                  );
                }}
              />
            </label>
          ))}
        </div>
      )}
      <div className="worklist-filters">
        {field === undefined ? null : (
          <button type="submit" disabled={!canApply}>
            {p.text("ui.caseSelectionApply")}
          </button>
        )}
        <button
          type="button"
          onClick={() => {
            submit([]);
          }}
        >
          {p.text("ui.caseSelectionClear")}
        </button>
      </div>
    </form>
  );
};

export const CaseSelectionRecovery = ({
  admission,
  report = false,
}: {
  admission: InvalidSelection;
  report?: boolean;
}) => {
  const p = usePresentation();
  const title = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    title.current?.focus();
  }, []);
  return (
    <Page
      id="case-list-title"
      className="worklist"
      title={p.text(report ? "ui.caseReport" : "label.cases")}
      headingRef={title}
    >
      <p role="alert">{p.text("ui.caseSelectionInvalid")}</p>
      {admission.issues.map((issue) => (
        <SelectionRepair
          key={issue.fragments[0]?.position}
          admission={admission}
          issue={issue}
          path={report ? "/cases/report" : "/cases"}
        />
      ))}
    </Page>
  );
};

import { SuppliedMessage } from "../../ui/SuppliedMessage";
import { NoticeView } from "../../presentation/Message";
import { usePresentation } from "../../presentation/context";
import { renderCatalogKey } from "../../presentation/messages";
import { taskInput } from "../../protocol/taskCatalog";
import type { Notice, OutcomeNotice } from "../../protocol/notices";
import { taskRowInputKey } from "../../operation/taskIssues";
import { isFormCollection, type FormValues } from "../../protocol/forms";
import type { HumanInputIssue, HumanRejection, OperationTaskDefinition } from "@contracts/client";

type Model = {
  task: OperationTaskDefinition;
  values: FormValues;
  notice: OutcomeNotice | null;
  fieldErrors: Readonly<Record<string, Notice>>;
  rejection: HumanRejection | null;
};
export const focusField = (id: string, root: HTMLElement) => {
  const group = document.getElementById(`field-${id}`);
  const target =
    group !== null && root.contains(group)
      ? group
      : Array.from(document.getElementsByName(id)).find((element) => root.contains(element));
  if (target instanceof HTMLElement) {
    const control = target.matches("input,textarea,button")
      ? target
      : target.querySelector<HTMLElement>(
          "input:not([type=hidden]):not(:disabled),textarea:not(:disabled),button:not(:disabled),[role=spinbutton]",
        );
    (control ?? target).focus();
    return true;
  }
  return false;
};
const currentRowLabel = (
  model: Model,
  p: ReturnType<typeof usePresentation>,
  target: string,
  issue: HumanInputIssue,
): string | null => {
  for (const collection of model.task.collections) {
    const draft = model.values[collection.id];
    if (isFormCollection(draft)) {
      const index = draft.rows.findIndex(
        ({ key }) => taskRowInputKey(collection.id, key, issue.input) === target,
      );
      if (index !== -1) {
        return p.text(collection.itemLabelId, { number: p.integer(index + 1) });
      }
    }
  }
  return null;
};

const SummaryLink = ({ target, children }: { target: string; children: React.ReactNode }) => (
  <a
    href={`#field-${target}`}
    onClick={(event) => {
      event.preventDefault();
      focusField(target, event.currentTarget.closest("form") ?? document.body);
    }}
  >
    {children}
  </a>
);

export const OperationErrors = ({ model }: { model: Model }) => {
  const p = usePresentation();
  const { notice } = model;
  if (notice === null) {
    return null;
  }
  const localIssues = notice.kind === "humanIssues" ? notice.issues : [];
  const issues = model.rejection?.kind === "INPUT" ? model.rejection.issues : localIssues;
  const boundLocal = issues.length === 0 ? Object.entries(model.fieldErrors) : [];
  const localTarget = boundLocal.some(([, error]) => error === notice);
  return (
    <div role="alert" tabIndex={-1} data-error-summary>
      {localTarget && (
        <SuppliedMessage
          message={{
            messageId: "diagnostic.INVALID_INPUT",
            arguments: [{ key: "issueCount", value: { kind: "COUNT", value: boundLocal.length } }],
          }}
          timeZone="UTC"
        />
      )}
      {!localTarget && notice.kind !== "humanIssues" && <NoticeView value={notice} />}
      {issues.length === 0 ? null : (
        <ul>
          {issues.map((issue) => {
            const bound = Object.entries(model.fieldErrors).find(
              ([, error]) => error.kind === "humanIssues" && error.issues.includes(issue),
            )?.[0];
            const rowLabel =
              bound === undefined || issue.row === null
                ? null
                : currentRowLabel(model, p, bound, issue);
            const message = <NoticeView value={{ kind: "humanIssues", issues: [issue] }} />;
            return (
              <li key={JSON.stringify(issue)}>
                {bound === undefined || (issue.row !== null && rowLabel === null) ? (
                  message
                ) : (
                  <SummaryLink target={bound}>
                    {rowLabel === null ? null : `${rowLabel}, `}
                    {renderCatalogKey(p, taskInput(issue.input).labelId)} — {message}
                  </SummaryLink>
                )}
              </li>
            );
          })}
        </ul>
      )}
      {boundLocal.map(([id, error]) => (
        <p key={id}>
          <SummaryLink target={id}>
            <NoticeView value={error} />
          </SummaryLink>
        </p>
      ))}
    </div>
  );
};

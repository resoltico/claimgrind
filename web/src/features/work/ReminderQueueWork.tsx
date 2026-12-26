import { CsvExportButton } from "../../components/CsvExportButton";
import { apiEndpoints, isCurrentCase } from "../../api/service";
import { isDisclosureRefused } from "../../api/outcomes";
import type { BoundOperationAffordance, OperationAffordance } from "../../operation/affordances";

import type { MutationLockChange } from "../../hooks/useWorkspaceMutationLock";
import { useRef, useState, type ReactNode } from "react";
import { useSessionContext } from "../../session/SessionContext";
import type { CaseSelector, ReminderListRequest } from "@contracts/client";
import type { OperationReceipt } from "../../protocol/types";

import { operationTask } from "../../protocol/taskCatalog";
import { useEndpoint } from "../../hooks/useEndpoint";
import { usePresentation } from "../../presentation/context";
import { NoticeView } from "../../presentation/Message";

import { renderCatalogKey } from "../../presentation/messages";
import { WorkDialog } from "../../ui/WorkDialog";
import { ReminderList, type ReminderQueueLayout } from "./ReminderList";
import { OpenedWorkOperation } from "./WorkOperation";
import type { OperationOpening } from "../../operation/opening";
import { useOpenings } from "../../hooks/EndpointProvider";

type Selection = {
  opening: OperationOpening;
  task: BoundOperationAffordance<"REMINDER">["task"];
  target: CaseSelector;
  /** The reminder, or the task for one that does not exist yet. */
  identity: string;
  anchor: string | null;
  readId: string;
  implicit: boolean;
};
const isReminderAction = (
  action: OperationAffordance,
): action is BoundOperationAffordance<"REMINDER"> => action.binding.kind === "REMINDER";
const SelectedReminder = ({
  selection,
  close,
  recorded,
  onLockChange,
  disclosureAvailable,
}: {
  selection: Selection;
  close: () => void;
  recorded: (receipt: OperationReceipt, operationId: string) => void;
  onLockChange: MutationLockChange;
  disclosureAvailable: boolean;
}) => {
  const p = usePresentation();
  const query = useEndpoint(
    apiEndpoints.caseGet,
    { target: selection.target },
    disclosureAvailable,
    selection.readId,
  );
  const current = query.value?.outcome.kind === "SUCCEEDED" ? query.value.outcome.document : null;
  const [opening, setOpening] = useState(selection.opening);
  const openings = useOpenings();
  const waiting = openings.read(opening, (opened) => opened.current === null) === true;
  const admitted = isCurrentCase(current) ? current : null;
  if (waiting && admitted !== null) {
    setOpening(openings.inCase(opening, admitted));
  }
  const task = operationTask(selection.task);
  const title = renderCatalogKey(p, task.labelId);
  if (waiting) {
    return (
      <WorkDialog
        title={title}
        closeLabel={p.text("ui.close")}
        isOpen
        isDismissable
        onOpenChange={(open) => {
          if (!open) {
            close();
          }
        }}
      >
        {query.loading ? (
          <p role="status">{p.text("ui.loadingCurrentCase")}</p>
        ) : (
          <p role="alert">
            <NoticeView value={query.message ?? { kind: "local", reason: "incomplete" }} />
          </p>
        )}
      </WorkDialog>
    );
  }
  return (
    <OpenedWorkOperation
      opening={opening}
      observedCase={admitted}
      caseRefused={query.result !== null && isDisclosureRefused(query.result)}
      subject="REMINDER"
      implicit={selection.implicit}
      kind={task.id}
      targetIdentity={selection.identity}
      {...(selection.anchor === null ? {} : { completionAnchor: selection.anchor })}
      disclosureAvailable={disclosureAvailable}
      onClose={close}
      onRecorded={recorded}
      onLockChange={onLockChange}
    />
  );
};
/** A queue action owns one selected reminder and one explicit parent read, never per-row reads. */
type QueueProps = {
  renderQueue?: ReminderQueueLayout;
  renderToolbar: (exportAction: ReactNode) => ReactNode;
  filter: Omit<ReminderListRequest, "cursor" | "limit" | "consistentSnapshot">;
  onLockChange: MutationLockChange;
  disclosureAvailable: boolean;
};
const AvailableReminderQueueWork = ({
  renderToolbar,
  renderQueue,
  filter,
  onLockChange,
  disclosureAvailable,
}: QueueProps) => {
  const openings = useOpenings();
  const [selection, setSelection] = useState<Selection | null>(null);
  const [refresh, setRefresh] = useState(0);
  const focus = useRef<string | null>(null);
  const close = () => {
    setSelection(null);
    requestAnimationFrame(() => {
      if (focus.current !== null) {
        document.getElementById(focus.current)?.focus();
      }
    });
  };
  const toolbar = renderToolbar(
    <CsvExportButton
      selection={{ query: apiEndpoints.reminderList, selection: filter }}
      available={disclosureAvailable}
    />,
  );
  return (
    <>
      {renderQueue === undefined ? toolbar : null}
      {disclosureAvailable ? (
        <ReminderList
          key={refresh}
          filter={filter}
          {...(renderQueue === undefined
            ? {}
            : {
                renderQueue: (content, counts, loading) =>
                  renderQueue(
                    <>
                      {toolbar}
                      {content}
                    </>,
                    counts,
                    loading,
                  ),
              })}
          onAct={(action, originId, implicit = false) => {
            focus.current =
              originId ??
              (document.activeElement instanceof HTMLElement ? document.activeElement.id : null);
            if (isReminderAction(action)) {
              setSelection({
                opening: openings.seal({ current: null, affordance: action }),
                task: action.task,
                target: action.binding.target,
                identity: "reminderId" in action.binding ? action.binding.reminderId : action.task,
                implicit,
                anchor: focus.current,
                readId: crypto.randomUUID(),
              });
            }
          }}
        />
      ) : (
        (renderQueue?.(toolbar, null, false) ?? null)
      )}
      {selection === null ? null : (
        <SelectedReminder
          key={selection.readId}
          selection={selection}
          close={close}
          onLockChange={onLockChange}
          disclosureAvailable={disclosureAvailable}
          recorded={() => {
            setRefresh((value) => value + 1);
            close();
          }}
        />
      )}
    </>
  );
};

/** The selected reminder and accepted receipt belong to one authenticated session. */
export const ReminderQueueWork = (props: QueueProps) => {
  const { state } = useSessionContext();
  return state.kind === "authenticated" ? (
    <AvailableReminderQueueWork key={`${state.epoch}:${state.token}`} {...props} />
  ) : null;
};

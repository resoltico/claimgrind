import { apiEndpoints, isCurrentCase } from "../../../api/service";
import { isDisclosureRefused } from "../../../api/outcomes";
import type { MutationLockChange } from "../../../hooks/useWorkspaceMutationLock";
import { useState } from "react";
import type { TaskId } from "@contracts/client";
import type { OperationReceipt } from "../../../protocol/types";
import { useEndpoint } from "../../../hooks/useEndpoint";

import { usePresentation } from "../../../presentation/context";
import { NoticeView } from "../../../presentation/Message";
import { WorkDialog } from "../../../ui/WorkDialog";
import { OpenedWorkOperation } from "../WorkOperation";
import type { OperationOpening } from "../../../operation/opening";
import { useOpenings } from "../../../hooks/EndpointProvider";

export type ReassignmentSelection = {
  caseId: string;
  task: TaskId;
  readId: string;
  opening: OperationOpening;
};
/** Read one selected parent for disclosure and assignee lookup; freeze the work revision from its list row. */
export const CaseReassignment = ({
  selection,
  disclosureAvailable,
  close,
  recorded,
  onLockChange,
}: {
  selection: ReassignmentSelection;
  disclosureAvailable: boolean;
  close: () => void;
  recorded: (receipt: OperationReceipt) => void;
  onLockChange: MutationLockChange;
}) => {
  const p = usePresentation();
  const { caseId } = selection;
  const query = useEndpoint(
    apiEndpoints.caseGet,
    { target: { kind: "ID", caseId } },
    disclosureAvailable,
    selection.readId,
  );
  const observed = query.value?.outcome.kind === "SUCCEEDED" ? query.value.outcome.document : null;
  const [opening, setOpening] = useState(selection.opening);
  const openings = useOpenings();
  const waiting = openings.read(opening, ({ current }) => current === null) === true;
  const admitted = isCurrentCase(observed) ? observed : null;
  if (waiting && admitted !== null) {
    setOpening(openings.inCase(opening, admitted));
  }
  if (waiting) {
    return (
      <WorkDialog
        title={p.text("label.assignmentAction")}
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
      subject="WORK"
      kind={selection.task}
      targetIdentity={selection.readId}
      disclosureAvailable={disclosureAvailable}
      onClose={close}
      onRecorded={recorded}
      onLockChange={onLockChange}
    />
  );
};

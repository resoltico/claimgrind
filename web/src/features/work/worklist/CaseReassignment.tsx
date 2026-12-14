import { apiEndpoints, isCurrentCase, type CurrentCase } from "../../../api/service";
import type { MutationLockChange } from "../../../hooks/useWorkspaceMutationLock";
import { useState } from "react";
import type { OperationReceipt } from "../../../protocol/types";
import type { CaseListControl } from "../CaseList";
import { useEndpoint } from "../../../hooks/useEndpoint";

import { usePresentation } from "../../../presentation/context";
import { NoticeView } from "../../../presentation/Message";
import { WorkDialog } from "../../../ui/WorkDialog";
import { WorkOperation } from "../WorkOperation";

export type ReassignmentSelection = { row: CaseListControl; readId: string };
/** Read one selected parent for disclosure and assignee lookup; freeze the work revision from its list row. */
export const CaseReassignment = ({
  selection,
  disclosureAvailable,
  close,
  recorded,
  onLockChange,
  refused,
}: {
  selection: ReassignmentSelection;
  disclosureAvailable: boolean;
  close: () => void;
  recorded: (receipt: OperationReceipt) => void;
  onLockChange: MutationLockChange;
  refused: () => void;
}) => {
  const p = usePresentation();
  const { row } = selection;
  const caseId = row.binding.target.kind === "ID" ? row.binding.target.caseId : "";
  const query = useEndpoint(
    apiEndpoints.caseGet,
    { target: { kind: "ID", caseId } },
    disclosureAvailable,
    selection.readId,
  );
  const observed = query.value?.outcome.kind === "SUCCEEDED" ? query.value.outcome.document : null;
  const [parent, setParent] = useState<CurrentCase | null>(null);
  const admitted = isCurrentCase(observed) ? observed : null;
  if (parent === null && admitted !== null) {
    setParent(admitted);
  }
  if (parent === null) {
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
    <WorkOperation
      current={parent}
      observedCase={admitted}
      subject="WORK"
      kind={row.task}
      targetIdentity={selection.readId}
      affordance={row}
      binding={row.binding}
      prefill={{ "field:responsibleActor": row.seeds["field:responsibleActor"] ?? "" }}
      disclosureAvailable={disclosureAvailable}
      onClose={close}
      onRecorded={recorded}
      onLockChange={onLockChange}
      onDisclosureRefused={refused}
    />
  );
};

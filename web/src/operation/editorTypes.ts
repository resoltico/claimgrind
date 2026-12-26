import type { OperationAffordance } from "./affordances";
import type { MutationLockChange } from "../hooks/useWorkspaceMutationLock";
import type { CurrentCase, ProductMetadata, CaseLinkedReceipt } from "../api/service";
import type { FormValues } from "../protocol/forms";
import type { OperationBinding, PresentedEntry } from "@contracts/client";
import type { ActKind } from "./metadata";
export type OperationEditorProps = {
  affordance?: OperationAffordance;
  definition: ProductMetadata;
  /** The case that the page opened. It stays known when `current` is released. */
  caseId?: string | null;
  current: CurrentCase | null;
  /** The case's current answer. Without one, nothing about the case is painted. */
  observedCase: CurrentCase | null;
  initialAct: ActKind;
  prefill?: FormValues;
  entryFacts?: ReadonlyArray<PresentedEntry> | undefined;
  autoReview?: boolean;
  /** The entry was read again and no longer offers the action. */
  withdrawn?: boolean;
  binding?: OperationBinding;
  disclosureAvailable?: boolean;
  onCaseObserved?: (current: CurrentCase) => void;
  onClose: () => void;
  onCommitted: (receipt: CaseLinkedReceipt, operationId: string) => void;
  onMutationLockChange: MutationLockChange;
};

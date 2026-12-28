import { isNarrativeCreationId, narrativeCreationInput } from "../../operation/metadata";
import { useInlineNoteDraft, type NoteIntent } from "../case/InlineNoteDraft";
import {
  allActions,
  initialAffordanceSeeds,
  type OperationAffordance,
} from "../../operation/affordances";
import { hasCaseAction, sameCaseAction } from "../../operation/operationConflict";
import type { MutationLockChange } from "../../hooks/useWorkspaceMutationLock";
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import type { TaskId, OperationBinding } from "@contracts/client";
import type { OperationReceipt, CurrentCase } from "../../protocol/types";

import type { FormValues } from "../../protocol/forms";
import { operationEntry } from "../../protocol/operationCatalog";
import { useCredential } from "../../session/SessionContext";
import { useOperation } from "../../operation/useOperation";
import type { OperationOpening } from "../../operation/opening";
import { useOpened } from "../operation/useOpened";
import { useOperationNavigation } from "../../hooks/useOperationNavigation";
import { useEndpointCache, useOpenings } from "../../hooks/EndpointProvider";
import { entryReadOf } from "../../operation/entryControls";
import { objectIdentity } from "../../utils/objectIdentity";
import { EntryControl } from "./EntryControl";
import { OperationPanel, OperationDiscard } from "../operation/OperationPanel";

type Props = {
  noteIntent?: NoteIntent | undefined;
  implicit?: boolean | undefined;
  upload?: File | undefined;
  affordance?: OperationAffordance;
  caseId: string;
  /** The case at the time of opening. Null once a refusal released it. */
  current: CurrentCase | null;
  observedCase: CurrentCase | null;
  /** The entry was read again and no longer offers the action. */
  withdrawn?: boolean;
  disclosureAvailable: boolean;
  subject: "WORK" | "REMINDER" | "NOTE" | "LINK" | "ATTACHMENT";
  kind: string;
  targetIdentity?: string;
  completionAnchor?: string | undefined;
  prefill?: FormValues;
  binding?: OperationBinding | undefined;
  tasks?: ReadonlyArray<TaskId> | undefined;
  onClose: () => void;
  onRecorded: (receipt: OperationReceipt, operationId: string) => void;
  onRecordedWithoutReceipt?: (operationId: string) => void;
  onLockChange: MutationLockChange;
};
const showWorkEditor = (implicit: boolean, model: ReturnType<typeof useOperation>) =>
  !implicit ||
  model.withdrawn ||
  model.priorUncertain ||
  model.notice !== null ||
  Object.keys(model.fieldErrors).length > 0;

const workOffered = (model: ReturnType<typeof useOperation>) => {
  const { affordance, editorCase, currentCase } = model;
  return (
    affordance?.blocked === null &&
    (editorCase === null ||
      !hasCaseAction(editorCase, affordance) ||
      (currentCase !== null &&
        allActions(currentCase).some(
          (action) => action.blocked === null && sameCaseAction(affordance, action),
        )))
  );
};

/** Reuses the same frozen review, journal-before-send, retry and scoped disclosure coordinator. */
export const WorkOperation = ({
  disclosureAvailable,
  caseId,
  current,
  observedCase,
  withdrawn = false,
  noteIntent,
  implicit = false,
  upload,
  subject,
  kind,
  targetIdentity,
  completionAnchor,
  prefill,
  binding,
  affordance,
  onClose,
  onRecorded,
  onRecordedWithoutReceipt,
  onLockChange,
}: Props) => {
  const { bind: bindNote } = useInlineNoteDraft();
  const credential = useCredential();
  const anchor = useRef<HTMLElement | null>(
    completionAnchor === undefined ? null : document.getElementById(completionAnchor),
  );
  const previewed = useRef(false);
  const sent = useRef<string | null>(null);
  const cache = useEndpointCache();
  const recorded = useRef<string | null>(null);
  const accepted = useCallback(
    (receipt: OperationReceipt, operationId: string) => {
      if (recorded.current !== operationId) {
        recorded.current = operationId;
        if (
          receipt.subject.kind === "RECEIPT" &&
          receipt.attachmentObservation?.caseId === caseId
        ) {
          cache?.observeAttachmentReceipt(receipt);
        } else {
          cache?.invalidate();
        }
        onRecorded(receipt, operationId);
      }
    },
    [cache, caseId, onRecorded],
  );
  const noteInput = narrativeCreationInput(operationEntry({ subject, kind }))?.id;
  const typed = useMemo(
    () =>
      noteIntent === undefined || noteInput === undefined
        ? undefined
        : { [noteInput]: noteIntent.text },
    [noteInput, noteIntent],
  );
  const model = useOperation({
    subject,
    upload,
    kind,
    caseId,
    current,
    observedCase,
    withdrawn,
    credential,
    affordance,
    prefill,
    typed,
    binding,
    targetIdentity,
    onLockChange,
    onRecordedWithoutReceipt,
  });
  useLayoutEffect(() => {
    if (
      noteIntent !== undefined &&
      model.prepared !== null &&
      isNarrativeCreationId(model.prepared.input.task)
    ) {
      bindNote(noteIntent, model.prepared.input.operationId);
    }
  }, [bindNote, noteIntent, model.prepared]);
  const implicitReview = implicit && model.task.review === "IMPLICIT";
  const basis = model.editorCase;
  const allowed = workOffered(model);
  const authored = model.task.inputs.filter((input) => input.source === "AUTHORED");
  const acquiredSeeds =
    model.affordance === undefined ? {} : initialAffordanceSeeds(model.affordance);
  const autoPreview =
    authored.length === 0 ||
    model.affordance?.editable.length === 0 ||
    authored.every(
      (input) =>
        Object.hasOwn(model.values, input.id) &&
        ((Object.hasOwn(acquiredSeeds, input.id) &&
          model.affordance?.editable.some((id) => id === input.id) === false) ||
          Object.hasOwn(prefill ?? {}, input.id)),
    );
  useEffect(() => {
    if (
      allowed &&
      (autoPreview || implicitReview) &&
      !previewed.current &&
      model.ownerVerified &&
      model.disclosureCurrent
    ) {
      previewed.current = true;
      void model.preview();
    }
  }, [model, allowed, autoPreview, implicitReview]);
  useEffect(() => {
    const operation = model.prepared?.input.operationId;
    if (
      implicitReview &&
      allowed &&
      model.ownerVerified &&
      model.disclosureCurrent &&
      model.review !== null &&
      model.phase === "REVIEWING" &&
      model.notice === null &&
      operation !== undefined &&
      operation !== sent.current
    ) {
      sent.current = operation;
      model.confirm(true);
      void model.execute();
    }
  }, [model, allowed, implicitReview]);
  const navigation = useOperationNavigation(model, onClose);
  useLayoutEffect(() => {
    if (
      model.ownerVerified &&
      model.receipt !== null &&
      model.prepared?.input.binding.kind === subject &&
      model.prepared !== null
    ) {
      navigation.committed();
      accepted(model.receipt, model.prepared.input.operationId);
    }
  }, [model.receipt, model.prepared, model.ownerVerified, subject, navigation, accepted]);
  return (
    <>
      <OperationDiscard model={model} onClose={navigation.close} />
      <OperationPanel
        model={model}
        open={showWorkEditor(implicitReview, model)}
        current={basis}
        offered={allowed ? [kind] : []}
        onClose={navigation.close}
        {...(completionAnchor === undefined ? {} : { completionAnchor: anchor })}
        disclosureAvailable={disclosureAvailable}
        capturedInputs={upload !== undefined}
      />
    </>
  );
};
/** Waits for the case that a list's row belongs to, then works from what the page opened. */
export const OpenedWorkOperation = ({
  opening,
  caseRefused = false,
  ...props
}: Omit<Props, "caseId" | "current" | "affordance" | "binding" | "prefill" | "upload"> & {
  opening: OperationOpening;
  /** The case may no longer be read, so nothing will offer the action again. */
  caseRefused?: boolean;
}) => {
  const openings = useOpenings();
  const [renewed, setRenewed] = useState<OperationOpening | null>(null);
  const [entryGone, setEntryGone] = useState(false);
  const withdraw = useCallback(() => {
    setEntryGone(true);
  }, []);
  const withdrawn = entryGone || caseRefused;
  const opened = useOpened(renewed ?? opening, props.onClose);
  if (opened === null || opened.caseId === null) {
    return null;
  }
  const { caseId, binding } = opened;
  const { observedCase, kind } = props;
  const read = entryReadOf(binding);
  return (
    <>
      <WorkOperation
        {...props}
        {...opened}
        caseId={caseId}
        upload={opening.upload}
        withdrawn={withdrawn}
      />
      {opened.affordance === undefined && !withdrawn && observedCase !== null && read !== null ? (
        <EntryControl
          key={objectIdentity(observedCase)}
          read={read}
          entry={{ task: kind, binding }}
          caseId={caseId}
          onOffered={(affordance) => {
            setRenewed(openings.seal({ current: observedCase, affordance }));
          }}
          onWithdrawn={withdraw}
        />
      ) : null}
    </>
  );
};

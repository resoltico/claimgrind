import { clientCompositions } from "@contracts/client";
import { operationTask } from "../../protocol/taskCatalog";
import { isNarrativeCreationId, narrativeCreationInput } from "../../operation/metadata";
import {
  type BoundOperationAffordance,
  isOperationAffordance,
  type OperationAffordance,
} from "../../operation/affordances";
import { useInlineNoteDraft, type NoteIntent } from "./InlineNoteDraft";
import { RoutedReminder } from "../work/SelectedReminder";
import type { MutationLockChange } from "../../hooks/useWorkspaceMutationLock";
import { useMemo, useRef, useState, useEffect } from "react";
import type { Affordance, TaskId } from "@contracts/client";
import type { CurrentCase } from "../../protocol/types";
import type { ReminderActHandler } from "../work/reminderActions";

import type { FormValues } from "../../protocol/forms";
import { CaseNextReminders } from "./CaseNextReminders";
import { OpenedWorkOperation } from "../work/WorkOperation";
import type { OperationOpening } from "../../operation/opening";
import { useOpenings } from "../../hooks/EndpointProvider";
import { CaseAttachments } from "./CaseAttachments";
import { CaseNotes } from "./CaseNotes";
import { CaseWork } from "./CaseWork";

/** What a control opens. Its private facts go into the sealed opening. */
type Request = Omit<Editor, "opening"> & {
  action: OperationAffordance;
  prefill: FormValues;
  upload?: File;
};
type Editor = {
  noteIntent?: NoteIntent;
  implicit?: boolean;
  opening: OperationOpening;
  subject: "WORK" | "REMINDER" | "NOTE" | "LINK" | "ATTACHMENT";
  kind: string;
  identity: string;
  tasks?: ReadonlyArray<TaskId>;
  anchor?: string;
  origin?: string;
};
const editorOrigin = (next: Request) =>
  next.origin ?? (document.activeElement instanceof HTMLElement ? document.activeElement.id : null);
const focusOrigin = (origin: string | null) => {
  const target = origin === null ? null : document.getElementById(origin);
  (target ?? document.getElementById("case-detail-title"))?.focus();
};
/** The first unblocked control of each kind that the page places itself. */
const caseOffers = (offered: ReadonlyArray<Affordance>) => {
  const workAction = offered.find(
    (action): action is BoundOperationAffordance<"WORK"> =>
      isOperationAffordance(action) &&
      action.task === clientCompositions.assignment &&
      action.binding.kind === "WORK" &&
      action.blocked === null,
  );
  const reminderCreate = offered.find(
    (action): action is BoundOperationAffordance<"REMINDER"> =>
      isOperationAffordance(action) &&
      action.task === clientCompositions.reminderCreation &&
      action.binding.kind === "REMINDER" &&
      !("reminderId" in action.binding) &&
      action.blocked === null,
  );
  const noteAdd = offered.find(
    (action): action is BoundOperationAffordance<"NOTE"> =>
      isOperationAffordance(action) &&
      isNarrativeCreationId(action.task) &&
      action.task === clientCompositions.noteEntry &&
      action.binding.kind === "NOTE" &&
      !("noteId" in action.binding) &&
      action.blocked === null,
  );
  return { workAction, reminderCreate, noteAdd };
};
const OfferedCaseWork = ({
  current,
  workAction,
  open,
}: {
  current: CurrentCase;
  workAction: BoundOperationAffordance<"WORK"> | undefined;
  /** Null while another editor is open. */
  open: ((request: Request) => void) | null;
}) => {
  const region = current.screen.regions.find(({ role }) => role === "WORK");
  const edits = (
    input: "field:responsibleActor" | "field:handlingSummary",
  ): ((origin: string) => void) | null =>
    open === null || workAction === undefined
      ? null
      : (origin) => {
          open({
            subject: "WORK",
            action: workAction,
            kind: workAction.task,
            identity: "work",
            origin,
            prefill: { [input]: workAction.seeds[input] ?? "" },
          });
        };
  const onAssign = edits("field:responsibleActor");
  const onSummary = edits("field:handlingSummary");
  const editable = (id: string) => workAction?.editable.some((input) => input === id) === true;
  return (
    <CaseWork
      canAssign={editable("field:responsibleActor")}
      canUpdateSummary={editable("field:handlingSummary")}
      timeZone={current.basis.observation.timeZone}
      {...(region === undefined ? {} : { region })}
      {...(onAssign === null ? {} : { onAssign })}
      {...(onSummary === null ? {} : { onSummary })}
    />
  );
};
export const useCaseWorkPanels = ({
  caseId,
  current,
  onChanged,
  onLockChange,
  disclosureAvailable,
  authoringAvailable = disclosureAvailable,
  attachmentAuthoringAvailable,
}: {
  caseId: string;
  current: CurrentCase | null;
  disclosureAvailable: boolean;
  authoringAvailable?: boolean;
  attachmentAuthoringAvailable: boolean;
  onChanged: () => void;
  onLockChange: MutationLockChange;
}) => {
  const noteDraft = useInlineNoteDraft();
  const openings = useOpenings();
  const [editor, setEditor] = useState<Editor | null>(null);
  const [refresh, setRefresh] = useState(0);
  const returnFocus = useRef<string | null>(null);
  const focusPending = useRef(false);
  useEffect(() => {
    if (editor === null && focusPending.current) {
      focusOrigin(returnFocus.current);
      focusPending.current = false;
    }
  }, [editor]);
  const target = useMemo(() => ({ kind: "ID" as const, caseId }), [caseId]);
  const open = (request: Request, { anchorToTrigger = true } = {}) => {
    const { action, prefill, upload, ...next } = request;
    if (current === null) {
      return;
    }
    returnFocus.current = editorOrigin(request);
    setEditor({
      ...next,
      opening: openings.seal({ current, affordance: action, prefill, upload }),
      ...(anchorToTrigger && returnFocus.current !== null ? { anchor: returnFocus.current } : {}),
    });
  };
  const close = () => {
    setEditor(null);
    focusPending.current = true;
  };
  const refreshRecorded = (noteIntent?: NoteIntent) => {
    if (noteIntent !== undefined) {
      noteDraft.accepted(noteIntent);
    }
    setRefresh((value) => value + 1);
    onChanged();
  };
  const accepted = (noteIntent?: NoteIntent) => {
    refreshRecorded(noteIntent);
    close();
  };
  const { workAction, reminderCreate, noteAdd } = caseOffers(current?.actions ?? []);
  const readable = disclosureAvailable ? current : null;
  const work =
    readable === null ? null : (
      <OfferedCaseWork
        current={readable}
        workAction={workAction}
        open={
          editor === null
            ? (request) => {
                open(request, { anchorToTrigger: false });
              }
            : null
        }
      />
    );
  const onReminder: ReminderActHandler = (action, originId, implicit = false) => {
    const { binding } = action;
    const identity =
      binding.kind === "REMINDER" && "reminderId" in binding ? binding.reminderId : action.task;
    open({
      subject: "REMINDER",
      kind: action.task,
      identity,
      action,
      prefill: {},
      implicit,
      ...(originId === undefined ? {} : { origin: originId }),
    });
  };
  // Parent refresh masks the exact read without remounting its refusal-notification latch.
  const nextReminders = (
    <>
      <RoutedReminder
        enabled={disclosureAvailable}
        target={target}
        {...(current === null ? {} : { observation: current.basis.observation.observedAt })}
        refresh={refresh}
        onAct={onReminder}
        onDisclosureRefused={onChanged}
      />
      {readable === null ? null : (
        <CaseNextReminders
          current={readable}
          canCreate={editor === null && reminderCreate !== undefined}
          onCreate={() => {
            if (reminderCreate !== undefined) {
              open({
                subject: "REMINDER",
                kind: reminderCreate.task,
                identity: "create",
                prefill: {},
                action: reminderCreate,
              });
            }
          }}
          onReminder={onReminder}
        />
      )}
    </>
  );
  const operation =
    editor === null ? null : (
      <OpenedWorkOperation
        key={`${editor.subject}:${editor.kind}:${editor.identity}`}
        opening={editor.opening}
        observedCase={readable}
        noteIntent={editor.noteIntent}
        implicit={editor.implicit}
        subject={editor.subject}
        kind={editor.kind}
        targetIdentity={editor.identity}
        completionAnchor={editor.anchor}
        tasks={editor.tasks}
        onClose={close}
        onRecorded={() => {
          accepted(editor.noteIntent);
        }}
        onRecordedWithoutReceipt={() => {
          refreshRecorded(editor.noteIntent);
        }}
        onLockChange={onLockChange}
        disclosureAvailable={disclosureAvailable}
      />
    );
  const notes = (
    <CaseNotes
      refresh={refresh}
      caseId={caseId}
      current={current}
      disclosureAvailable={disclosureAvailable}
      authoringAvailable={authoringAvailable}
      editing={editor !== null}
      onAdd={(intent) => {
        const input =
          noteAdd === undefined ? undefined : narrativeCreationInput(operationTask(noteAdd.task));
        if (!disclosureAvailable || noteAdd === undefined || input === undefined) {
          return;
        }
        open({
          subject: "NOTE",
          action: noteAdd,
          kind: noteAdd.task,
          identity: "add",
          noteIntent: intent,
          implicit: true,
          prefill: { [input.id]: intent.text },
        });
      }}
      onRemove={(action) => {
        open({
          subject: "NOTE",
          kind: action.task,
          identity: action.task,
          action,
          prefill: {},
        });
      }}
      onDisclosureRefused={onChanged}
    />
  );
  const attachments = (
    <CaseAttachments
      key={caseId}
      caseId={caseId}
      current={current}
      disclosureAvailable={disclosureAvailable}
      authoringAvailable={attachmentAuthoringAvailable}
      editing={editor !== null}
      onAdd={(action, captured) => {
        open(
          {
            subject: "ATTACHMENT",
            kind: action.task,
            identity: "add",
            action,
            upload: captured.file,
            prefill: {
              "input:attachmentName": captured.file.name,
              "input:attachmentLength": String(captured.file.size),
              "input:attachmentDigest": captured.digest,
            },
          },
          { anchorToTrigger: false },
        );
      }}
      onWithdraw={(action) => {
        open({
          subject: "ATTACHMENT",
          kind: action.task,
          identity: action.task,
          action,
          prefill: {},
        });
      }}
      onDisclosureChanged={onChanged}
    />
  );
  const onLinkAction = (action: Affordance, originId?: string) => {
    if (!isOperationAffordance(action) || action.binding?.kind !== "LINK") {
      return;
    }
    open({
      subject: "LINK",
      kind: action.task,
      identity: "linkId" in action.binding ? action.binding.linkId : action.task,
      action,
      prefill: {},
      ...(originId === undefined ? {} : { origin: originId }),
    });
  };
  return {
    work,
    nextReminders,
    notes,
    attachments,
    operation,
    onLinkAction,
    editing: editor !== null,
  };
};

import { localNotice } from "../../protocol/notices";
import { recommendedActions } from "@contracts/client";
import { TechnicalDetails } from "../../ui/TechnicalDetails";
import { useCompact } from "../../hooks/useCompact";
import { WorkDialog } from "../../ui/WorkDialog";
import { useReviewEntry } from "./useReviewEntry";
import { SubjectHeader } from "../../ui/SubjectHeader";
import { Entries } from "../../ui/regions/Entries";
import { DateEntryDraftContext } from "../../components/DateEntryDraftContext";
import type { HumanDocument, PresentedEntry } from "@contracts/client";
import { useSettingsDetour } from "../../hooks/SettingsDetourContext";
import { IconButton } from "../../ui/IconButton";
import { Button } from "../../ui/Button";
import { renderCatalogKey } from "../../presentation/messages";
import { ConflictChanges } from "./ConflictChanges";
import { IdentifierValue } from "../../components/IdentifierValue";
import { useCallback, useEffect, useRef, useId, useState, type ReactNode } from "react";
import { ApprovalWait } from "./ApprovalWait";
import { usePresentation } from "../../presentation/context";
import { NoticeView } from "../../presentation/Message";
import { CopyValue } from "../../components/CopyValue";
import { Dialog } from "../../ui/Dialog";
import { OperationForm, OperationFormActions, type OperationFormProps } from "./OperationForm";
import { OperationReview } from "./OperationReview";
import type { OperationModel } from "../../operation/useOperation";
type MetadataEntry = {
  label: string;
  value: string;
  identifier?: boolean;
};

const pendingMetadata = (
  model: OperationModel,
  p: ReturnType<typeof usePresentation>,
): ReadonlyArray<MetadataEntry> => {
  const command = model.prepared?.input;
  if (command === undefined) {
    return [];
  }
  const entries: MetadataEntry[] = [
    { label: p.fieldLabel("operationId"), value: command.operationId, identifier: true },
    { label: p.fieldLabel("act"), value: command.task },
  ];
  if (!model.disclosureCurrent) {
    return entries;
  }
  if (
    (command.binding.kind === "CASE" || command.binding.kind === "PAYMENT") &&
    "target" in command.binding
  ) {
    const { target } = command.binding;
    entries.push(
      target.kind === "REFERENCE"
        ? { label: p.fieldLabel("caseReference"), value: target.caseReference, identifier: true }
        : { label: p.fieldLabel("caseId"), value: target.caseId, identifier: true },
    );
    if ("expectedRevision" in command.binding) {
      entries.push({
        label: p.fieldLabel("expectedRevision"),
        value: String(command.binding.expectedRevision),
      });
    }
  }
  return entries;
};

const OperationMetadata = ({ metadata }: { metadata: ReadonlyArray<MetadataEntry> }) => (
  <dl>
    {metadata.map(({ label, value, identifier }) => (
      <div key={label}>
        <dt>{label}</dt>
        <dd>
          {identifier === true ? <IdentifierValue value={value} /> : <bdi>{value}</bdi>}{" "}
          <CopyValue label={label} value={value} />
        </dd>
      </div>
    ))}
  </dl>
);
const UnknownOperation = ({ model }: { model: OperationModel }) => {
  const p = usePresentation();
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    if (!model.busy) {
      heading.current?.focus();
    }
  }, [model.busy]);
  const metadata = pendingMetadata(model, p);
  const reason = model.recoveryOnly ? "outcomeCheckRequired" : "outcomeUnknown";
  const notice =
    model.notice?.kind === "local" && model.notice.reason === reason ? null : model.notice;
  return (
    <section role="alert" aria-live="off" aria-busy={model.busy}>
      <h2 ref={heading} tabIndex={-1}>
        <NoticeView
          value={{
            kind: "local",
            reason,
          }}
        />
      </h2>
      <TechnicalDetails subject="operation">
        <OperationMetadata metadata={metadata} />
      </TechnicalDetails>
      {model.recoveryOnly ? null : <p>{p.text("ui.retryExactDescription")}</p>}
      {notice === null ? null : (
        <p>
          <NoticeView value={notice} />
        </p>
      )}
      {model.recoveryOnly ? null : (
        <button
          type="button"
          disabled={model.busy}
          onClick={() => {
            void model.execute();
          }}
        >
          {p.text("ui.retryExact")}
        </button>
      )}
      <button
        className="primary"
        type="button"
        disabled={model.busy}
        onClick={model.checkOperation}
      >
        {p.text("ui.checkOutcome")}
      </button>
    </section>
  );
};
type Props = Omit<OperationFormProps, "onAct" | "model"> & {
  model: OperationModel;
  disclosureAvailable?: boolean;
  open?: boolean;
  entryFacts?: ReadonlyArray<PresentedEntry> | undefined;
  person?: HumanDocument;
  completionAnchor?: React.RefObject<HTMLElement | null>;
};
type DiscardProps = {
  model: OperationModel;
  /** Whether the action that the person wants instead can start now. */
  canStart?: boolean;
  onClose?: () => void;
};
type DialogProps = DiscardProps & {
  pending: string | null;
  setPending: (kind: string | null) => void;
};
const DiscardDialog = ({ model, canStart = true, onClose, pending, setPending }: DialogProps) => {
  const p = usePresentation();
  let description = "ui.changeActDescription" as
    "ui.changeActDescription" | "ui.discardUnknownDescription" | "ui.leaveDraftDescription";
  if (model.priorUncertain) {
    description = "ui.discardUnknownDescription";
  } else if (pending === "LEAVE") {
    description = "ui.leaveDraftDescription";
  }
  return (
    <Dialog
      navigationGuard
      focusClose
      title={p.text("ui.changeActTitle")}
      closeLabel={p.text("ui.keepEditing")}
      description={p.text(description)}
      isOpen={pending !== null}
      isDismissable
      onOpenChange={() => {
        setPending(null);
      }}
    >
      <button
        type="button"
        disabled={model.busy}
        aria-disabled={!canStart || undefined}
        onClick={() => {
          if (!canStart) {
            return;
          }
          model.discard(
            model.priorUncertain,
            pending === "LEAVE" || pending === null ? undefined : pending,
          );
          if (pending === "LEAVE") {
            onClose?.();
          }
          setPending(null);
        }}
      >
        {p.text(pending === "LEAVE" ? "ui.discardAndLeave" : "ui.discardAndChange")}
      </button>
    </Dialog>
  );
};
const UnavailableDisclosure = ({
  model,
  available = true,
  mayPreview = false,
}: {
  model: OperationModel;
  available?: boolean;
  mayPreview?: boolean;
}) => {
  const p = usePresentation();
  let feedback = <NoticeView value={{ kind: "local", reason: "resourceUnavailable" }} />;
  let reload = null;
  if (available && model.notice !== null) {
    feedback = <NoticeView value={model.notice} />;
  } else if (available && model.canRevalidateCase && !model.contextChanged) {
    feedback = <p>{p.text("ui.loadingCurrentCase")}</p>;
  }
  if (available && !model.contextChanged) {
    if (model.canRevalidateCase) {
      reload = (
        <button type="button" disabled={model.revalidating} onClick={model.revalidateDisclosure}>
          {p.text("ui.reloadCurrentCase")}
        </button>
      );
    } else if (mayPreview) {
      reload = (
        <button
          type="button"
          disabled={model.busy}
          onClick={() => {
            void model.preview();
          }}
        >
          {p.text("label.reviewTitle")}
        </button>
      );
    }
  }
  return (
    <section role="alert">
      {feedback}
      {reload}
    </section>
  );
};
/** The editor keeps its place and the person's entries. Its facts return with the next answer. */
const CheckingAccess = ({ model, id }: { model: OperationModel; id: string }) => {
  const p = usePresentation();
  return (
    <section role="status" id={id}>
      {model.notice === null ? (
        <p>{p.text(model.canRevalidateCase ? "ui.loadingCurrentCase" : "ui.loading")}</p>
      ) : (
        <NoticeView value={model.notice} />
      )}
    </section>
  );
};
const requestClose = (model: OperationModel, onClose: Props["onClose"]) => {
  if (model.busy) {
    return;
  }
  if (model.protectsIntent) {
    model.requestDiscard("LEAVE");
  } else {
    onClose?.();
  }
};
const usePreviewReturnFocus = (model: OperationModel) => {
  const preview = useRef<HTMLButtonElement>(null);
  const { phase, notice } = model;
  const { uploadPending } = model;
  const previous = useRef({ phase, uploadPending });
  useEffect(() => {
    const returned = previous.current.phase === "REVIEWING" && notice === null;
    // Among them a request that nobody approved.
    const unsent = previous.current.phase === "PREPARING";
    const cancelled =
      previous.current.uploadPending && notice?.kind === "local" && notice.reason === "cancelled";
    if (
      phase === "EDITING" &&
      (returned || unsent || cancelled) &&
      preview.current?.isConnected === true &&
      !preview.current.disabled
    ) {
      preview.current.focus();
    }
    previous.current = { phase, uploadPending };
  }, [phase, uploadPending, notice]);
  return preview;
};
const EnterOperation = (props: Props) => {
  const p = usePresentation();
  const { model } = props;
  const requestChange = (kind: string) => {
    if (model.masked) {
      return;
    }
    if (model.protectsIntent) {
      model.requestDiscard(kind);
    } else {
      model.discard(false, kind);
    }
  };
  return (
    <>
      {model.conflict === null ? null : (
        <ConflictChanges
          key={model.conflict.identity.id}
          model={model}
          snapshot={model.conflict}
          onClose={() => {
            requestClose(model, props.onClose);
          }}
        />
      )}
      {model.caseChanged && props.offered.includes(model.entry.kind) ? (
        <section className="case-change-notice">
          <p role="status">{p.text("label.caseChangedWhileEditing")}</p>
          <button
            type="button"
            disabled={model.busy || model.revalidating}
            onClick={() => void model.reviewChangedCase()}
          >
            {p.text("ui.conflict.compareLatest")}
          </button>
        </section>
      ) : null}
      {model.conflict?.erased === true ? null : <OperationForm {...props} onAct={requestChange} />}
    </>
  );
};
const hasCurrentDisclosure = (model: OperationModel, available = true) =>
  model.ownerVerified &&
  available &&
  !model.disclosureRefused &&
  !model.contextChanged &&
  model.disclosureCurrent;
const RecordedNotice = ({
  model,
  notice,
}: {
  model: OperationModel;
  notice: NonNullable<OperationModel["notice"]>;
}) => {
  const p = usePresentation();
  const operationId = model.prepared?.input.operationId;
  return (
    <>
      <p role="status">
        <NoticeView value={notice} />
      </p>
      {model.ownerVerified && operationId !== undefined ? (
        <OperationMetadata
          metadata={[{ label: p.fieldLabel("operationId"), value: operationId, identifier: true }]}
        />
      ) : null}
    </>
  );
};
/** Takes the place of a form whose entry no longer offers the action. */
const WithdrawnOperation = () => {
  const reason = useRef<HTMLParagraphElement>(null);
  useEffect(() => {
    // The focused field left with the form.
    reason.current?.focus();
  }, []);
  return (
    <p role="alert" tabIndex={-1} ref={reason}>
      <NoticeView value={localNotice("resourceUnavailable")} />
    </p>
  );
};
const OperationSurface = ({
  props,
  review,
}: {
  props: Props;
  review: { body: ReactNode; actions: ReactNode } | null;
}) => {
  const { model, disclosureAvailable = true } = props;
  const checkingId = useId();
  if (model.phase === "RECORDED" && model.notice !== null) {
    return <RecordedNotice model={model} notice={model.notice} />;
  }
  if (model.priorUncertain) {
    return <UnknownOperation model={model} />;
  }
  if (model.withdrawn) {
    return <WithdrawnOperation />;
  }
  const painted = hasCurrentDisclosure(model, disclosureAvailable);
  if (!painted && !model.masked) {
    return (
      <UnavailableDisclosure
        model={model}
        available={disclosureAvailable}
        mayPreview={model.ownerVerified && props.offered.includes(model.entry.kind)}
      />
    );
  }
  return (
    <>
      {painted ? null : <CheckingAccess model={model} id={checkingId} />}
      {review === null ? <EnterOperation {...props} checkingId={checkingId} /> : review.body}
    </>
  );
};
const useFieldSelection = (editorIdentity: string) => {
  const selection = useRef<{
    editorIdentity: string;
    name: string;
    start: number;
    end: number;
    direction: "forward" | "backward" | "none";
  } | null>(null);
  const onFieldBlur = useCallback(
    (target: EventTarget | null) => {
      if (
        (target instanceof HTMLInputElement || target instanceof HTMLTextAreaElement) &&
        target.selectionStart !== null &&
        target.selectionEnd !== null
      ) {
        selection.current = {
          editorIdentity,
          name: target.name,
          start: target.selectionStart,
          end: target.selectionEnd,
          direction: target.selectionDirection ?? "none",
        };
      }
    },
    [editorIdentity],
  );
  const onMount = useCallback(
    (form: HTMLFormElement) => {
      const remembered = selection.current;
      if (remembered === null || remembered.editorIdentity !== editorIdentity) {
        return;
      }
      const target = form.elements.namedItem(remembered.name);
      if (
        (target instanceof HTMLInputElement || target instanceof HTMLTextAreaElement) &&
        target.selectionStart !== null
      ) {
        target.setSelectionRange(remembered.start, remembered.end, remembered.direction);
      }
    },
    [editorIdentity],
  );
  return { onFieldBlur, onMount };
};
const OperationSubject = ({
  current,
  person,
}: {
  current: Props["current"];
  person: Props["person"];
}) => {
  if (current !== null) {
    return (
      <SubjectHeader
        region={current.screen.regions.find(({ role }) => role === "IDENTITY")}
        timeZone={current.basis.observation.timeZone}
        renderTitle={(reference) => <h3 className="case-context-title">{reference}</h3>}
      />
    );
  }
  if (person === undefined) {
    return null;
  }
  return (
    <Entries
      entries={person.screen.regions.flatMap(({ role, content }) =>
        (role === "ACCOUNT" || role === "IDENTITY") && content.kind === "ENTRIES"
          ? content.entries
          : [],
      )}
      timeZone={person.basis.kind === "SNAPSHOT" ? person.basis.observation.timeZone : "UTC"}
    />
  );
};
const OperationSteps = ({ model }: { model: OperationModel }) => {
  const p = usePresentation();
  if (
    model.priorUncertain ||
    model.withdrawn ||
    !["EDITING", "PREVIEWING", "REVIEWING", "PREPARING", "SUBMITTING"].includes(model.phase)
  ) {
    return null;
  }
  const reviewing = model.phase !== "EDITING" && model.phase !== "PREVIEWING";
  return (
    <ol className="operation-steps">
      <li aria-current={reviewing ? undefined : "step"}>
        <span aria-hidden="true">1</span>
        {p.text("ui.enterDetails")}
      </li>
      <li aria-current={reviewing ? "step" : undefined}>
        <span aria-hidden="true">2</span>
        {p.text("label.reviewTitle")}
      </li>
    </ol>
  );
};
const OperationFooter = ({
  props,
  review,
  formId,
  preview,
  close,
}: {
  props: Props;
  review: { body: ReactNode; actions: ReactNode } | null;
  formId: string;
  preview: React.RefObject<HTMLButtonElement | null>;
  close: () => void;
}) => {
  const p = usePresentation();
  const { model, disclosureAvailable = true } = props;
  if (model.uploadPending) {
    return (
      <>
        <p role="status">
          {p.text(
            model.uploadCancelling
              ? "ui.attachments.transferStopping"
              : "ui.attachments.transferPending",
          )}
        </p>
        <Button
          variant="secondary"
          isDisabled={model.uploadCancelling}
          onPress={model.cancelUpload}
        >
          {p.text("ui.attachments.cancelTransfer")}
        </Button>
      </>
    );
  }
  if (model.approval !== null) {
    return <ApprovalWait {...model.approval} message="ui.approval.waiting" />;
  }
  if (review !== null) {
    return review.actions;
  }
  if (
    model.phase === "RECORDED" ||
    model.priorUncertain ||
    model.withdrawn ||
    !(model.masked || hasCurrentDisclosure(model, disclosureAvailable))
  ) {
    return (
      <Button variant="secondary" isDisabled={model.busy} onPress={close}>
        {p.text("ui.close")}
      </Button>
    );
  }
  return <OperationFormActions {...props} formId={formId} preview={preview} onClose={close} />;
};
const FreshPrecondition = ({ model }: { model: OperationModel }) => {
  const p = usePresentation();
  const changed =
    model.rejection !== null && recommendedActions[model.rejection.advice.action].preconditionMoved;
  return changed ? (
    <button
      type="button"
      disabled={model.busy || model.revalidating || model.priorUncertain}
      onClick={model.refreshPrecondition}
    >
      {p.text("ui.conflict.reviewLatest")}
    </button>
  ) : null;
};
const operationVisible = (
  model: OperationModel,
  paused: boolean,
  open: boolean,
  disclosureAvailable: boolean,
) => {
  const recorded = model.phase === "RECORDED";
  const recordedNotice = recorded && model.notice !== null;
  return (
    !paused &&
    open &&
    model.pendingDiscard === null &&
    (model.ownerVerified || model.masked) &&
    (disclosureAvailable || model.masked || model.priorUncertain || recordedNotice) &&
    (!recorded || recordedNotice)
  );
};
const reviewVisible = (model: OperationModel, visible: boolean, offered: ReadonlyArray<string>) =>
  visible && model.review !== null && model.notice === null && offered.includes(model.entry.kind);
const useCompletionAnchor = ({ model, disclosureAvailable, completionAnchor }: Props) => {
  const compact = useCompact();
  return compact ||
    model.priorUncertain ||
    !(model.masked || hasCurrentDisclosure(model, disclosureAvailable))
    ? undefined
    : completionAnchor;
};

const EditorEntryFacts = ({ props }: { props: Props }) => {
  if (
    props.entryFacts === undefined ||
    props.current === null ||
    !hasCurrentDisclosure(props.model, props.disclosureAvailable)
  ) {
    return null;
  }
  return <Entries entries={props.entryFacts} timeZone={props.current.basis.observation.timeZone} />;
};

/** What the last answer offered. While access is checked no answer says otherwise. */
const useOffered = ({ model, offered }: Props) => {
  const [settled, setSettled] = useState(offered);
  if (!model.masked && JSON.stringify(settled) !== JSON.stringify(offered)) {
    setSettled(offered);
  }
  return model.masked ? settled : offered;
};

export const OperationPanel = (supplied: Props) => {
  const props = { ...supplied, offered: useOffered(supplied) };
  const { model, disclosureAvailable = true, open = true } = props;
  const p = usePresentation();
  const formId = useId();
  const preview = usePreviewReturnFocus(model);
  const settings = useSettingsDetour();
  const visible = operationVisible(model, settings?.paused === true, open, disclosureAvailable);
  const reviewEntry = useReviewEntry(
    model.reviewIdentity ?? null,
    reviewVisible(model, visible, props.offered),
    model.phase === "EDITING",
    // The page can be shown again before the facts of the review are back.
    model.masked || (model.review === null && model.reviewStep !== null),
  );
  const recorded = model.phase === "RECORDED";
  const selection = useFieldSelection(JSON.stringify([model.task.id, model.bindingSource]));
  const anchor = useCompletionAnchor(props);
  const steps = anchor === undefined ? <OperationSteps model={model} /> : null;
  const close = () => {
    requestClose(model, props.onClose);
  };
  return (
    <DateEntryDraftContext value={{ entries: model.dateEntries, capture: model.captureDateEntry }}>
      <OperationReview
        model={model}
        paused={!props.offered.includes(model.entry.kind)}
        current={hasCurrentDisclosure(model, disclosureAvailable) ? props.current : null}
        showsSubject={props.current !== null && model.task.subject === "CASE"}
      >
        {(review) => (
          <WorkDialog
            {...reviewEntry}
            title={renderCatalogKey(p, model.task.labelId)}
            identity={
              <>
                {hasCurrentDisclosure(model, disclosureAvailable) ? (
                  <OperationSubject person={props.person} current={props.current} />
                ) : null}
                {steps}
              </>
            }
            closeLabel={p.text("ui.close")}
            {...(anchor === undefined ? {} : { anchorRef: anchor })}
            headerEnd={
              <div className="actions">
                {settings === null ? null : (
                  <IconButton
                    data-open-settings
                    icon="settings"
                    label={p.text("ui.settings")}
                    isDisabled={model.busy}
                    onPress={settings.visit}
                  />
                )}
                <IconButton
                  icon="close"
                  label={p.text("ui.close")}
                  isDisabled={model.busy}
                  onPress={close}
                />
              </div>
            }
            isOpen={visible}
            isDismissable={!model.busy}
            onOpenChange={(next) => {
              if (!next) {
                close();
              }
            }}
            footer={
              <OperationFooter
                props={props}
                review={review}
                formId={formId}
                preview={preview}
                close={close}
              />
            }
          >
            {review === null && !recorded ? <EditorEntryFacts props={props} /> : null}
            <OperationSurface props={{ ...props, ...selection, formId }} review={review} />
            <FreshPrecondition model={model} />
          </WorkDialog>
        )}
      </OperationReview>
    </DateEntryDraftContext>
  );
};
/** Mutation consent stays mounted when independently authorized read panes are replaced. */
export const OperationDiscard = (props: DiscardProps) => {
  const { model } = props;
  return (
    <DiscardDialog {...props} pending={model.pendingDiscard} setPending={model.requestDiscard} />
  );
};

import { objectIdentity } from "../../utils/objectIdentity";
import type { Region } from "@contracts/client";
import { Section } from "../../ui/Section";
import { FileDrop, type FileSelection } from "../../ui/FileDrop";
import {
  attachmentReadDeclarations,
  attachmentTransport,
  clientCompositions,
  type Affordance,
  type AttachmentTransferControl,
  type CaseSelector,
  type HumanDocument,
  type PresentedValue,
  type RegionRow,
} from "@contracts/client";
import {
  useEffect,
  useEffectEvent,
  useId,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  useSyncExternalStore,
  type KeyboardEvent,
} from "react";
import {
  attachmentCaptureBusy,
  attachmentNotice,
  captureAttachment,
  type AttachmentBinary,
  type CapturedAttachment,
  isAttachmentDisclosureRefused,
  requestAttachment,
  subscribeAttachmentCapture,
} from "../../api/attachments";
import { isDisclosureRefused } from "../../api/outcomes";
import { apiEndpoints, type CurrentCase } from "../../api/service";
import { DataTable } from "../../ui/DataTable";
import { useEndpointCache, useTransfer } from "../../hooks/EndpointProvider";
import { SealedPreview } from "../../hooks/sealedPreview";
import { transferFailed, type TransferEnd } from "../../hooks/transfers";
import { saveFile } from "../../api/saveFile";
import { useEndpoint } from "../../hooks/useEndpoint";
import { useRequesterContext } from "../../hooks/useRequesterContext";
import { isOperationAffordance, type OperationAffordance } from "../../operation/affordances";
import { NoticeView } from "../../presentation/Message";
import { usePresentation } from "../../presentation/context";
import { renderCatalogKey } from "../../presentation/messages";
import { localNotice, type OpenNotice } from "../../protocol/notices";
import { ownerScope, type OwnerScope } from "../../protocol/ownerScope";
import { operationTask } from "../../protocol/taskCatalog";
import { isCanonicalUuid } from "../../protocol/uuid";
import { useSessionContext } from "../../session/SessionContext";
import { ActionMenu } from "../../ui/ActionMenu";
import { Button } from "../../ui/Button";
import { ButtonControl } from "../../ui/ButtonControl";
import { CopyValue } from "../../components/CopyValue";
import { TransferFailure } from "../../components/TransferFailure";
import { DocumentPreview } from "./pdf/DocumentPreview";
import "./attachments.css";

const suppressActivation = (event: KeyboardEvent, busy: boolean) => {
  if ((event.key === "Enter" || event.key === " ") && (busy || event.repeat)) {
    event.preventDefault();
  }
};

// Capture at a native ancestor because pending buttons filter their own press handlers.
const suppressTransferActivation = (event: KeyboardEvent<HTMLDivElement>) => {
  const target =
    event.target instanceof Element
      ? event.target.closest(
          "button[data-attachment-control], button:is([aria-haspopup=true], [aria-haspopup=menu])",
        )
      : null;
  if (target !== null) {
    suppressActivation(event, target.hasAttribute("data-pending"));
  }
};

type Props = {
  caseId: string;
  /** Null while access is checked. */
  current: CurrentCase | null;
  editing: boolean;
  disclosureAvailable: boolean;
  authoringAvailable: boolean;
  onAdd: (action: OperationAffordance, upload: CapturedAttachment) => void;
  onWithdraw: (action: OperationAffordance) => void;
  onDisclosureChanged: () => void;
};
type Target = Extract<CaseSelector, { kind: "ID" }>;
type AttachmentTable = Extract<
  HumanDocument["screen"]["regions"][number]["content"],
  { kind: "TABLE" }
>;
const useAttachmentDisclosure = (selectedCase: string, document: HumanDocument | null) => {
  const cache = useEndpointCache()!;
  useSyncExternalStore(cache.subscribeInvalidation, cache.invalidation, cache.invalidation);
  const candidate = document?.attachmentObservation;
  const sequence =
    candidate?.caseId === selectedCase && !cache.attachmentsErased(selectedCase)
      ? candidate.sequence
      : null;
  const known = cache.attachmentDisclosure(selectedCase);
  useLayoutEffect(() => {
    if (sequence !== null) {
      cache.observeAttachmentDisclosure(selectedCase, sequence);
    }
  }, [cache, selectedCase, sequence]);
  return sequence === null || (known !== undefined && sequence < known) ? null : sequence;
};

type AttachmentListQuery = ReturnType<typeof useEndpoint<typeof apiEndpoints.caseAttachments>>;

const useAttachmentListRefusal = (
  result: AttachmentListQuery["result"],
  onDisclosureChanged: () => void,
) => {
  const cache = useEndpointCache()!;
  const reportedRefusal = useRef<number | null>(null);
  useLayoutEffect(() => {
    if (
      result !== null &&
      objectIdentity(result) !== reportedRefusal.current &&
      isDisclosureRefused(result) &&
      !cache.repeatsRefusal(result)
    ) {
      reportedRefusal.current = objectIdentity(result);
      onDisclosureChanged();
    }
  }, [cache, result, onDisclosureChanged]);
};

const attachmentRegion = (document: HumanDocument | null) =>
  document?.screen.regions.find(({ role }) => role === "ATTACHMENTS");

const selectsCase = (selection: CaseSelector, target: Target) =>
  selection.kind === "ID" && selection.caseId === target.caseId;

const admitsAttachmentActions = (
  actions: ReadonlyArray<Affordance>,
  target: Target,
  attachmentId?: string,
) => {
  const task =
    attachmentId === undefined
      ? clientCompositions.attachmentEntry
      : clientCompositions.attachmentWithdrawal;
  return (
    actions.length <= 1 &&
    actions.every((action) => {
      if (action.task !== task || action.binding.kind !== "ATTACHMENT") {
        return false;
      }
      const { binding } = action;
      const declaration = operationTask(task);
      const boundId = "attachmentId" in binding ? binding.attachmentId : undefined;
      return (
        selectsCase(binding.target, target) &&
        boundId === attachmentId &&
        action.labelId === declaration.labelId
      );
    })
  );
};

const identifiesAttachment = ({ key, labelId }: { key: string; labelId: string }) =>
  key === "attachmentId" || labelId === "field.attachmentId.label";

const admitsPresentedIdentity = (
  value: PresentedValue | undefined,
  attachmentId: string,
  identityField = false,
) => {
  if (value?.kind === "IDENTIFIER") {
    return value.value === attachmentId;
  }
  return !identityField || value?.kind === "ABSENT";
};

const admitsRowIdentity = (row: RegionRow, columns: AttachmentTable["columns"]) => {
  const { detail, key, values } = row;
  const admitsCell = (column: AttachmentTable["columns"][number], index: number) =>
    admitsPresentedIdentity(values[index], key, identifiesAttachment(column));
  if (!columns.every(admitsCell)) {
    return false;
  }
  if (detail === undefined) {
    return true;
  }
  const summary = detail.summary?.arguments ?? [];
  return (
    summary.every(({ value }) => admitsPresentedIdentity(value, key)) &&
    [...detail.highlights, ...detail.sections].every(({ entries }) =>
      entries.every((entry) =>
        admitsPresentedIdentity(entry.value, key, identifiesAttachment(entry)),
      ),
    )
  );
};

const admitsAttachmentReads = (controls: ReadonlyArray<AttachmentTransferControl>) => {
  const labels = new Map(controls.map(({ kind, labelId }) => [kind, labelId]));
  return (
    labels.size === controls.length &&
    attachmentReadDeclarations.every(({ kind, labelId, required }) => {
      const supplied = labels.get(kind);
      return supplied === undefined ? !required : supplied === labelId;
    })
  );
};

const admitsAttachmentRow = (
  row: RegionRow,
  target: Target,
  nameIndex: number,
  lengthIndex: number,
) => {
  const transfers = row.transfers ?? [];
  const name = row.values[nameIndex];
  const length = row.values[lengthIndex];
  return (
    isCanonicalUuid(row.key) &&
    name?.kind === "NARRATIVE" &&
    length?.kind === "COUNT" &&
    admitsAttachmentReads(transfers) &&
    transfers.every(
      (control) =>
        selectsCase(control.request.target, target) &&
        control.request.attachmentId === row.key &&
        control.delivery.name === name.value &&
        control.delivery.length === length.value &&
        control.delivery.sha256 === transfers[0]?.delivery.sha256,
    )
  );
};

const attachmentRowName = (row: RegionRow) => row.transfers?.[0]?.delivery.name ?? row.key;

const inlineIdentityColumn = (table: AttachmentTable) =>
  table.columns.findIndex(
    ({ key, labelId, prominence, joins }) =>
      key === "attachmentId" &&
      labelId === "field.attachmentId.label" &&
      prominence !== "DETAIL" &&
      joins === null,
  );

const sharedAttachmentNames = (rows: AttachmentTable["rows"]) => {
  // Group the admitted canonical filenames exactly as supplied by Core.
  const seen = new Set<string>();
  const shared = new Set<string>();
  for (const row of rows) {
    const name = attachmentRowName(row);
    if (seen.has(name)) {
      shared.add(name);
    }
    seen.add(name);
  }
  return shared;
};

const distinguishesSharedNames = (table: AttachmentTable) => {
  const shared = sharedAttachmentNames(table.rows);
  const identity = inlineIdentityColumn(table);
  return table.rows.every(
    (row) => !shared.has(attachmentRowName(row)) || row.values[identity]?.kind === "IDENTIFIER",
  );
};

const admitsAttachmentList = (document: HumanDocument, target: Target): boolean => {
  const content = attachmentRegion(document)?.content;
  if (
    document.subject.kind !== "LIST" ||
    document.attachmentObservation?.caseId !== target.caseId ||
    content?.kind !== "TABLE" ||
    !admitsAttachmentActions(document.actions, target)
  ) {
    return false;
  }
  // DataTable places the compact stack under the first unjoined primary column.
  const name = content.columns.findIndex(
    ({ prominence, joins }) => prominence === "PRIMARY" && joins === null,
  );
  if (content.columns[name]?.key !== "attachmentName") {
    return false;
  }
  const keys = content.rows.map(({ key }) => key);
  const length = content.columns.findIndex(({ key }) => key === "attachmentLength");
  return (
    new Set(keys).size === keys.length &&
    content.rows.every(
      (row) =>
        admitsAttachmentRow(row, target, name, length) &&
        admitsAttachmentActions(row.actions ?? [], target, row.key) &&
        admitsRowIdentity(row, content.columns),
    ) &&
    distinguishesSharedNames(content)
  );
};

const admitAttachmentDocument = (value: AttachmentListQuery["value"], target: Target) => {
  const offered = value?.outcome.kind === "SUCCEEDED" ? value.outcome.document : null;
  const invalid = offered !== null && !admitsAttachmentList(offered, target);
  return { candidate: invalid ? null : offered, invalid };
};

const useAttachmentList = (target: Target, available: boolean, onDisclosureChanged: () => void) => {
  const requester = useRequesterContext();
  const { state } = useSessionContext();
  const owner = ownerScope(
    requester === null || state.kind !== "authenticated"
      ? undefined
      : {
          serviceOrigin: location.origin,
          installationId: requester.subject.installationId,
          actorId: requester.subject.actorId,
        },
    state.epoch,
  );
  const credential = state.kind === "authenticated" ? state.token : "";
  const selection = useMemo(() => ({ target }), [target]);
  const query = useEndpoint(
    apiEndpoints.caseAttachments,
    selection,
    available && owner !== null,
    JSON.stringify(owner),
    owner?.installationId,
  );
  useAttachmentListRefusal(available ? query.result : null, onDisclosureChanged);
  const { candidate, invalid } = admitAttachmentDocument(available ? query.value : null, target);
  const sequence = useAttachmentDisclosure(target.caseId, candidate);
  const document = sequence === null || candidate?.disclosure !== "CURRENT" ? null : candidate;
  return { owner, credential, document, sequence, query, invalid };
};

const captureNotice = (
  failure: Exclude<Awaited<ReturnType<typeof captureAttachment>>, { kind: "captured" }>,
): OpenNotice => {
  switch (failure.kind) {
    case "tooLarge":
      return {
        kind: "client",
        reason: "attachmentTooLarge",
        maximumBytes: attachmentTransport.maximumFileBytes,
        actualBytes: failure.actualBytes,
      };
    case "changed":
      return { kind: "client", reason: "attachmentChanged" };
    case "unreadable":
      return { kind: "client", reason: "attachmentUnreadable" };
    case "inactive":
      return localNotice("cancelled");
  }
};

/** The preview, if the list on show still offers it for the same file. */
const offeredPreview = (
  view: ReturnType<typeof useTransfer>["view"],
  rows: ReadonlyArray<RegionRow>,
  sequence: number,
): SealedPreview | null => {
  if (view.kind !== "PREVIEW") {
    return null;
  }
  const { offer } = view.preview;
  const offered =
    offer.sequence === sequence &&
    rows.some(
      ({ key, transfers }) =>
        key === offer.id &&
        transfers?.some(
          ({ kind, delivery }) => kind === "PREVIEW" && delivery.sha256 === offer.sha256,
        ) === true,
    );
  return offered ? view.preview : null;
};

const transferName = (caseId: string) => `attachment:${caseId}`;
const receivedFile = (
  control: AttachmentTransferControl,
  file: AttachmentBinary,
  sequence: number,
  focusOrigin: Element | null,
): TransferEnd => {
  const { name, sha256 } = control.delivery;
  if (control.kind === "DOWNLOAD") {
    saveFile(file.bytes, file.mediaType, name);
    return { kind: "SAVED" };
  }
  const offer = { id: control.request.attachmentId, sha256, sequence };
  return { kind: "PREVIEW", preview: new SealedPreview(offer, file, focusOrigin) };
};

const useAttachmentInteraction = (
  owner: OwnerScope,
  target: Target,
  credential: string,
  sequence: number,
  rows: ReadonlyArray<RegionRow>,
  onRefusal: () => void,
) => {
  const name = transferName(target.caseId);
  const { transfers, view } = useTransfer(name, owner);
  const busy = view.kind === "RUNNING";
  const preview = offeredPreview(view, rows, sequence);
  /** The menu of each row, which gets the focus back. A mask replaces the rows. */
  const menus = useRef(new Map<string, HTMLElement>());
  const origin = useRef<HTMLElement | null>(null);
  const focusMenu = (id: string) => {
    (menus.current.get(id) ?? origin.current)?.focus();
  };
  const ended = view.kind === "PREVIEW" && preview === null ? view.preview.offer.id : null;
  useLayoutEffect(() => {
    if (ended !== null) {
      transfers.stop(name, { kind: "client", reason: "attachmentPreviewEnded" });
      if (document.activeElement === document.body) {
        menus.current.get(ended)?.focus();
      }
    }
  }, [ended, name, transfers]);
  const close = (restoreFocus = false) => {
    if (view.kind === "PREVIEW") {
      transfers.clear(name);
      if (restoreFocus) {
        focusMenu(view.preview.offer.id);
      }
    }
  };
  const receive = async (control: AttachmentTransferControl) => {
    if (!selectsCase(control.request.target, target)) {
      return;
    }
    const failure: OpenNotice =
      control.kind === "DOWNLOAD"
        ? localNotice("downloadFailed")
        : { kind: "client", reason: "attachmentPreviewFailed" };
    const end = await transfers.start(
      name,
      { subject: control.request.attachmentId, owner, visit: null, failure },
      async (signal) => {
        const initialFocus = document.activeElement;
        let focusMoved = false;
        const observeFocus = (event: FocusEvent) => {
          if (event.target !== initialFocus && event.target !== document.body) {
            focusMoved = true;
          }
        };
        document.addEventListener("focusin", observeFocus);
        const result = await requestAttachment(
          control.kind,
          control.request,
          control.delivery,
          credential,
          owner,
          signal,
        ).finally(() => {
          document.removeEventListener("focusin", observeFocus);
        });
        return () =>
          result.kind === "outcome" && result.value.kind === "RECEIVED"
            ? receivedFile(
                control,
                result.value.file,
                sequence,
                focusMoved ? null : document.activeElement,
              )
            : transferFailed(
                attachmentNotice(result) ?? failure,
                isAttachmentDisclosureRefused(result),
              );
      },
    );
    if (end?.kind === "FAILED" && end.refused) {
      onRefusal();
    }
  };
  const choose = async (selection: FileSelection) => {
    if (attachmentCaptureBusy()) {
      return;
    }
    origin.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    const failure: OpenNotice = { kind: "client", reason: "attachmentPreparationFailed" };
    await transfers.start(
      name,
      { subject: target.caseId, owner, visit: null, failure },
      async (signal) => {
        if (selection === null) {
          return () => transferFailed({ kind: "client", reason: "attachmentSingleFile" });
        }
        const result = await captureAttachment(selection, signal);
        return () =>
          result.kind === "captured"
            ? { kind: "CAPTURED", file: result.value }
            : transferFailed(captureNotice(result));
      },
    );
  };
  const cancel = () => {
    if (view.kind === "RUNNING") {
      transfers.stop(name, localNotice("cancelled"));
      focusMenu(view.subject);
    }
  };
  const consume = () => {
    transfers.clear(name);
  };
  return { transfers, view, preview, busy, menus, receive, choose, close, cancel, consume };
};
type Interaction = ReturnType<typeof useAttachmentInteraction>;

const ImagePreview = ({ url, name }: { url: string; name: string }) => {
  const p = usePresentation();
  const image = useRef<HTMLImageElement>(null);
  const [state, setState] = useState<"loading" | "ready" | "failed">("loading");
  useEffect(() => {
    let settled = false;
    const settle = (next: "ready" | "failed") => {
      if (!settled) {
        settled = true;
        setState(next);
      }
    };
    const timeout = window.setTimeout(settle, 20_000, "failed");
    void image.current?.decode().then(
      () => {
        settle("ready");
      },
      () => {
        settle("failed");
      },
    );
    return () => {
      settled = true;
      window.clearTimeout(timeout);
    };
  }, []);
  return state === "failed" ? (
    <p role="alert">{p.text("ui.attachmentPreviewFailed")}</p>
  ) : (
    <>
      <p role="status">
        {p.text(state === "ready" ? "ui.attachments.previewReady" : "ui.loading")}
      </p>
      <img ref={image} hidden={state !== "ready"} alt={name} src={url} />
    </>
  );
};

const AttachmentPreview = ({
  preview,
  name,
  labelId,
  close,
}: {
  preview: SealedPreview;
  name: string;
  labelId: string;
  close: () => void;
}) => {
  const p = usePresentation();
  const control = useRef<HTMLButtonElement>(null);
  const { focusOrigin } = preview;
  useEffect(() => {
    if (focusOrigin !== null && document.activeElement === focusOrigin) {
      control.current?.focus();
    }
  }, [focusOrigin]);
  const isDocument = preview.mediaType === attachmentTransport.pdfMediaType;
  const url = isDocument ? null : preview.url();
  return (
    <div className="attachment-preview" onKeyDownCapture={suppressTransferActivation}>
      <ButtonControl data-attachment-control type="button" ref={control} onPress={close}>
        {p.text("ui.close")}
      </ButtonControl>
      {isDocument ? (
        <DocumentPreview
          preview={preview}
          title={renderCatalogKey(p, labelId)}
          unavailable={p.text("ui.attachmentPreviewFailed")}
          closeButton={control}
        />
      ) : null}
      {url === null ? null : <ImagePreview url={url} name={name} />}
    </div>
  );
};
const AttachmentControls = ({
  row,
  rowLabel,
  showDetails,
  interaction,
  editing,
  onWithdraw,
}: {
  row: RegionRow;
  rowLabel: string | undefined;
  showDetails: () => void;
  interaction: Interaction;
  editing: boolean;
  onWithdraw: Props["onWithdraw"];
}) => {
  const p = usePresentation();
  const trigger = useRef<HTMLButtonElement>(null);
  const { menus } = interaction;
  useLayoutEffect(() => {
    const known = menus.current;
    const menu = trigger.current;
    if (menu !== null) {
      known.set(row.key, menu);
    }
    return () => {
      known.delete(row.key);
    };
  }, [menus, row.key]);
  const items: React.ComponentProps<typeof ActionMenu>["items"][number][] = (
    row.transfers ?? []
  ).map((transfer) => ({
    id: transfer.kind,
    label: renderCatalogKey(p, transfer.labelId),
    disabled: interaction.busy,
    select: () => {
      requestAnimationFrame(() => {
        if (trigger.current !== null) {
          trigger.current.focus();
          void interaction.receive(transfer);
        }
      });
    },
  }));
  for (const action of row.actions ?? []) {
    if (isOperationAffordance(action) && action.task === clientCompositions.attachmentWithdrawal) {
      items.push({
        id: action.task,
        label: renderCatalogKey(p, operationTask(action.task).reviewedLabelId ?? action.labelId),
        disabled: editing || interaction.busy || action.blocked !== null,
        consequence: operationTask(action.task).consequence,
        select: () => {
          interaction.close();
          onWithdraw(action);
        },
      });
    }
  }
  if (row.detail !== undefined) {
    items.push({ id: "details", label: p.text("ui.viewDetails"), select: showDetails });
  }
  return (
    <div onKeyDownCapture={suppressTransferActivation}>
      <ActionMenu
        label={p.text("ui.actionsFor", { row: rowLabel ?? attachmentRowName(row) })}
        items={items}
        triggerRef={trigger}
        stewardshipLabel={p.text("label.dataStewardship")}
        pending={interaction.busy}
        icon
      />
    </div>
  );
};
const AttachmentPicker = ({
  enabled,
  busy,
  choose,
}: {
  enabled: boolean;
  busy: boolean;
  choose: (selection: FileSelection) => void;
}) => {
  const p = usePresentation();
  return (
    <FileDrop
      enabled={enabled}
      busy={busy}
      choose={choose}
      label={p.text("ui.attachments.file")}
      dropLabel={p.text("ui.attachments.drop")}
      hint={p.fieldHint("attachmentName")}
    />
  );
};

const addOffer = (document: HumanDocument) =>
  document.actions.find(
    (action): action is OperationAffordance =>
      isOperationAffordance(action) &&
      action.task === clientCompositions.attachmentEntry &&
      action.blocked === null,
  );

const AttachmentRows = ({
  table,
  emptyId,
  zone,
  editing,
  interaction,
  onWithdraw,
}: {
  table: AttachmentTable | null;
  emptyId: string | undefined;
  zone: string;
  interaction: Interaction;
  editing: boolean;
  onWithdraw: Props["onWithdraw"];
}) => {
  const p = usePresentation();
  if (table === null) {
    return null;
  }
  const { preview } = interaction;
  const shared = sharedAttachmentNames(table.rows);
  const rowLabel = (row: RegionRow) =>
    shared.has(attachmentRowName(row))
      ? p.text("ui.pairedFacts", { first: attachmentRowName(row), second: row.key })
      : undefined;
  return (
    <DataTable
      list="ATTACHMENTS"
      view={table}
      timeZone={zone}
      emptyId={emptyId ?? "empty.attachments"}
      renderControls={(row, showDetails) => (
        <AttachmentControls
          row={row}
          rowLabel={rowLabel(row)}
          showDetails={showDetails}
          interaction={interaction}
          editing={editing}
          onWithdraw={onWithdraw}
        />
      )}
      renderDetailActions={(row) => (
        <CopyValue label={p.fieldLabel("attachmentId")} value={row.key} />
      )}
      renderSupplement={(row) => {
        const control = row.transfers?.find(({ kind }) => kind === "PREVIEW");
        return preview === null || preview.offer.id !== row.key || control === undefined ? null : (
          <AttachmentPreview
            key={objectIdentity(preview)}
            preview={preview}
            name={control.delivery.name}
            labelId={control.labelId}
            close={() => {
              interaction.close(true);
            }}
          />
        );
      }}
    />
  );
};

/**
 * Reading a file takes time. It then goes to the control that is on show at that moment, or waits
 * while access is checked. A form that opened in the meantime takes its place.
 */
const useCapturedUpload = (
  { view, consume }: { view: Interaction["view"]; consume: () => void },
  { current, editing, authoringAvailable, onAdd }: Props,
  offer: OperationAffordance | undefined,
) => {
  const file = view.kind === "CAPTURED" ? view.file : null;
  const deliver = useEffectEvent((captured: CapturedAttachment) => {
    consume();
    if (!editing && authoringAvailable && offer !== undefined) {
      onAdd(offer, captured);
    }
  });
  const waiting = current === null;
  useLayoutEffect(() => {
    if (file !== null && !waiting) {
      deliver(file);
    }
  }, [file, waiting]);
};

const AttachmentTransferStatus = ({
  interaction,
  capturing,
}: {
  interaction: Interaction;
  capturing: boolean;
}) => {
  const p = usePresentation();
  if (interaction.busy) {
    return (
      <>
        <p role="status">{p.text("ui.attachments.transferPending")}</p>
        <Button variant="secondary" onPress={interaction.cancel}>
          {p.text("ui.attachments.cancelTransfer")}
        </Button>
      </>
    );
  }
  const { view } = interaction;
  return (
    <>
      {capturing ? <p role="status">{p.text("ui.attachments.transferStopping")}</p> : null}
      {view.kind === "FAILED" && !view.refused ? (
        <TransferFailure transfers={interaction.transfers} end={view} />
      ) : null}
    </>
  );
};

const attachmentTable = (region: Region | undefined): AttachmentTable | null =>
  region?.content.kind === "TABLE" ? region.content : null;

const AttachmentWorkspace = ({
  owner,
  target,
  credential,
  document,
  sequence,
  onRefusal,
  props,
}: {
  owner: OwnerScope;
  target: Target;
  credential: string;
  document: HumanDocument;
  sequence: number;
  onRefusal: () => void;
  props: Props;
}) => {
  const capturing = useSyncExternalStore(
    subscribeAttachmentCapture,
    attachmentCaptureBusy,
    attachmentCaptureBusy,
  );
  const region = attachmentRegion(document);
  const table = attachmentTable(region);
  const interaction = useAttachmentInteraction(
    owner,
    target,
    credential,
    sequence,
    table?.rows ?? [],
    onRefusal,
  );
  const add = addOffer(document);
  const editing = props.editing || !props.authoringAvailable;
  useCapturedUpload(interaction, props, add);
  return (
    <div>
      {add === undefined || !props.authoringAvailable ? null : (
        <AttachmentPicker
          enabled={!editing}
          busy={interaction.busy || capturing}
          choose={(selection) => {
            void interaction.choose(selection);
          }}
        />
      )}
      <AttachmentTransferStatus interaction={interaction} capturing={capturing} />
      <AttachmentRows
        table={table}
        emptyId={region?.emptyId}
        zone={props.current?.basis.observation.timeZone ?? "UTC"}
        editing={editing}
        interaction={interaction}
        onWithdraw={props.onWithdraw}
      />
    </div>
  );
};

const AttachmentsSection = ({
  region,
  ...props
}: {
  region: Region | undefined;
} & Omit<React.ComponentProps<typeof Section>, "title" | "count">) => {
  const p = usePresentation();
  return (
    <Section
      {...props}
      title={renderCatalogKey(p, region?.titleId ?? "section.attachments.label")}
      count={region?.count}
    />
  );
};

const ApplicableAttachments = (props: Props) => {
  const p = usePresentation();
  const id = useId();
  const { caseId } = props;
  const target = useMemo(() => ({ kind: "ID" as const, caseId }), [caseId]);
  const { owner, credential, document, sequence, query, invalid } = useAttachmentList(
    target,
    props.disclosureAvailable,
    props.onDisclosureChanged,
  );
  const { transfers, view } = useTransfer(transferName(caseId), owner);
  // A mask leaves this component in its place. It goes when the person leaves the case.
  useLayoutEffect(
    () => () => {
      transfers.clear(transferName(caseId));
    },
    [transfers, caseId],
  );
  const listNotice = invalid ? localNotice("incomplete") : query.message;
  const notice = view.kind === "FAILED" && view.refused ? view.notice : listNotice;
  const region = attachmentRegion(document);
  if (owner === null || (!props.disclosureAvailable && notice === null)) {
    return null;
  }
  return (
    <AttachmentsSection
      className="case-attachments"
      id={id}
      region={region}
      aria-busy={query.loading}
    >
      {query.loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      {notice === null ? null : (
        <p role="alert">
          <NoticeView value={notice} />
        </p>
      )}
      {document === null || sequence === null ? null : (
        <AttachmentWorkspace
          owner={owner}
          target={target}
          credential={credential}
          document={document}
          sequence={sequence}
          onRefusal={() => {
            query.reload();
            props.onDisclosureChanged();
          }}
          props={props}
        />
      )}
    </AttachmentsSection>
  );
};
export const CaseAttachments = (props: Props) => {
  const { current } = props;
  const [applicable, setApplicable] = useState(false);
  const linked =
    current === null
      ? applicable
      : current.links.some((named) => named.link.endpoint === apiEndpoints.caseAttachments);
  if (linked !== applicable) {
    setApplicable(linked);
  }
  return linked ? <ApplicableAttachments {...props} /> : null;
};

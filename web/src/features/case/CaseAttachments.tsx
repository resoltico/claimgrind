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
  useCallback,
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
  type CapturedAttachment,
  isAttachmentDisclosureRefused,
  requestAttachment,
  subscribeAttachmentCapture,
} from "../../api/attachments";
import { isDisclosureRefused } from "../../api/outcomes";
import { apiEndpoints, type CurrentCase } from "../../api/service";
import { DataTable } from "../../ui/DataTable";
import { readClocks, type ClockReading } from "../../hooks/displayLease";
import {
  useDisplayGeneration,
  useEndpointCache,
  useUnrenewedFacts,
} from "../../hooks/EndpointProvider";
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

type Preview = {
  display: number;
  sent: ClockReading;
  id: string;
  generation: number;
  labelId: string;
  focusOrigin: Element | null;
} & (
  | { kind: "image"; name: string; url: string; state: "loading" | "ready" | "failed" }
  | { kind: "pdf"; bytes: ArrayBuffer }
);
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
const downloadFile = (bytes: Uint8Array<ArrayBuffer>, mediaType: string, name: string) => {
  const url = URL.createObjectURL(new Blob([bytes], { type: mediaType }));
  const link = document.createElement("a");
  try {
    link.href = url;
    link.download = name;
    link.hidden = true;
    document.body.append(link);
    link.click();
  } finally {
    link.remove();
    setTimeout(() => {
      URL.revokeObjectURL(url);
    }, 0);
  }
};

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

const captureSelection = async (select: NonNullable<FileSelection>, signal: AbortSignal) => {
  try {
    return await captureAttachment(select, signal);
  } catch {
    return { kind: "failed" } as const;
  }
};

const captureNotice = (
  failure: Exclude<Awaited<ReturnType<typeof captureSelection>>, { kind: "captured" }>,
): OpenNotice | null => {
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
    case "failed":
      return { kind: "client", reason: "attachmentPreparationFailed" };
    case "inactive":
      return null;
  }
};

const useAttachmentInteraction = (
  owner: OwnerScope,
  target: Target,
  credential: string,
  sequence: number,
  onRefusal: (notice: OpenNotice) => void,
  clearRefusal: () => void,
) => {
  const cache = useEndpointCache()!;
  const display = useDisplayGeneration();
  const alive = useRef(true);
  const active = useRef<AbortController | null>(null);
  const url = useRef<string | null>(null);
  const generation = useRef(0);
  const [retainedPreview, setRetainedPreview] = useState<Preview | null>(null);
  const preview = retainedPreview?.display === display ? retainedPreview : null;
  const [busyDisplay, setBusyDisplay] = useState<number | null>(null);
  const busy = busyDisplay === display;
  const [notice, setNotice] = useState<OpenNotice | null>(null);
  const trigger = useRef<HTMLElement | null>(null);

  const releaseUrl = useCallback(() => {
    if (url.current !== null) {
      URL.revokeObjectURL(url.current);
      url.current = null;
    }
  }, []);
  useLayoutEffect(() => {
    alive.current = cache.admitsDisplay(display);
    return () => {
      alive.current = false;
      active.current?.abort();
      active.current = null;
      releaseUrl();
    };
  }, [cache, releaseUrl, display]);
  const close = (restoreFocus = false) => {
    releaseUrl();
    setRetainedPreview(null);
    if (restoreFocus) {
      trigger.current?.focus();
    }
  };
  useUnrenewedFacts(preview?.sent ?? null, () => {
    close(true);
  });
  const currentOwner = () =>
    alive.current &&
    cache.admitsDisplay(display) &&
    !cache.attachmentsErased(target.caseId) &&
    (cache.attachmentDisclosure(target.caseId) ?? sequence) === sequence
      ? owner
      : null;
  const begin = (available: boolean) => {
    if (!available || currentOwner() === null || active.current !== null) {
      return null;
    }
    const controller = new AbortController();
    active.current = controller;
    setBusyDisplay(display);
    setNotice(null);
    clearRefusal();
    close();
    return controller;
  };
  const finish = (request: AbortController): boolean => {
    if (currentOwner() === null || active.current !== request || request.signal.aborted) {
      return false;
    }
    active.current = null;
    setBusyDisplay(null);
    return true;
  };
  const deliver = (
    control: AttachmentTransferControl,
    file: { bytes: Uint8Array<ArrayBuffer>; mediaType: string },
    focusOrigin: Element | null,
    sent: ClockReading,
  ) => {
    const { bytes, mediaType } = file;
    const {
      kind,
      delivery: { name },
      labelId,
      request: { attachmentId: id },
    } = control;
    if (kind === "DOWNLOAD") {
      downloadFile(bytes, mediaType, name);
      return;
    }
    const presentation = {
      id,
      labelId,
      display,
      sent,
      generation: ++generation.current,
      focusOrigin,
    };
    if (mediaType === attachmentTransport.pdfMediaType) {
      setRetainedPreview({ ...presentation, kind: "pdf", bytes: bytes.buffer });
      return;
    }
    const next = URL.createObjectURL(new Blob([bytes], { type: mediaType }));
    url.current = next;
    setRetainedPreview({ ...presentation, kind: "image", name, url: next, state: "loading" });
  };
  const receive = async (control: AttachmentTransferControl, element: Element) => {
    const request = begin(selectsCase(control.request.target, target));
    if (request === null) {
      return;
    }
    trigger.current = element instanceof HTMLElement ? element : null;

    const initialFocus = document.activeElement;
    let focusMoved = false;
    const observeFocus = (event: FocusEvent) => {
      if (event.target !== initialFocus && event.target !== document.body) {
        focusMoved = true;
      }
    };
    if (control.kind === "PREVIEW") {
      document.addEventListener("focusin", observeFocus, { signal: request.signal });
    }
    const sent = readClocks();
    const result = await requestAttachment(
      control.kind,
      control.request,
      control.delivery,
      credential,
      owner,
      currentOwner,
      request.signal,
    ).finally(() => {
      document.removeEventListener("focusin", observeFocus);
    });
    if (!finish(request)) {
      return;
    }
    const feedback = attachmentNotice(result);
    if (feedback !== null && isAttachmentDisclosureRefused(result)) {
      close();
      onRefusal(feedback);
      return;
    }
    setNotice(feedback);
    if (result.kind === "outcome" && result.value.kind === "RECEIVED") {
      try {
        deliver(control, result.value.file, focusMoved ? null : document.activeElement, sent);
      } catch {
        const failed: OpenNotice =
          control.kind === "DOWNLOAD"
            ? localNotice("downloadFailed")
            : { kind: "client", reason: "attachmentPreviewFailed" };
        setNotice(failed);
      }
    }
  };
  const choose = async (
    selection: FileSelection,
    available: () => boolean,
    selected: (value: CapturedAttachment) => void,
  ) => {
    const request = begin(available() && !attachmentCaptureBusy());
    if (request === null) {
      return;
    }
    if (selection === null) {
      if (finish(request)) {
        setNotice({ kind: "client", reason: "attachmentSingleFile" });
      }
      return;
    }
    const origin = document.activeElement;
    trigger.current = origin instanceof HTMLElement ? origin : null;
    const result = await captureSelection(selection, request.signal);
    if (finish(request) && available()) {
      if (result.kind === "captured") {
        selected(result.value);
      } else {
        setNotice(captureNotice(result));
      }
    }
  };
  const cancel = () => {
    if (active.current === null) {
      return;
    }
    active.current.abort();
    active.current = null;
    setBusyDisplay(null);
    setNotice(localNotice("cancelled"));
    trigger.current?.focus();
  };
  const decoded = (value: Extract<Preview, { kind: "image" }>, ready: boolean) => {
    if (url.current === value.url) {
      if (!ready) {
        releaseUrl();
      }
      setRetainedPreview({ ...value, state: ready ? "ready" : "failed" });
    }
  };
  return { preview, busy, notice, receive, choose, close, cancel, decoded };
};
type Interaction = ReturnType<typeof useAttachmentInteraction>;

const AttachmentPreview = ({
  preview,
  interaction,
}: {
  preview: Preview;
  interaction: Interaction;
}) => {
  const p = usePresentation();
  const unavailable = p.text("ui.attachmentPreviewFailed");
  const control = useRef<HTMLButtonElement>(null);
  const image = useRef<HTMLImageElement>(null);
  const { focusOrigin } = preview;
  const decoded = useEffectEvent((value: Extract<Preview, { kind: "image" }>, ready: boolean) => {
    interaction.decoded(value, ready);
  });
  useEffect(() => {
    if (preview.kind !== "image" || preview.state !== "loading" || image.current === null) {
      return;
    }
    let current = true;
    const settle = (ready: boolean) => {
      if (current) {
        current = false;
        decoded(preview, ready);
      }
    };
    const timeout = window.setTimeout(() => {
      settle(false);
    }, 20_000);
    void image.current.decode().then(
      () => {
        settle(true);
      },
      () => {
        settle(false);
      },
    );
    return () => {
      current = false;
      window.clearTimeout(timeout);
    };
  }, [preview]);
  useEffect(() => {
    if (focusOrigin !== null && document.activeElement === focusOrigin) {
      control.current?.focus();
    }
  }, [focusOrigin]);
  const body = () => {
    if (preview.kind === "pdf") {
      return (
        <DocumentPreview
          bytes={preview.bytes}
          title={renderCatalogKey(p, preview.labelId)}
          unavailable={unavailable}
          closeButton={control}
        />
      );
    }
    return preview.state === "failed" ? (
      <p role="alert">{unavailable}</p>
    ) : (
      <>
        <p role="status">
          {p.text(preview.state === "ready" ? "ui.attachments.previewReady" : "ui.loading")}
        </p>
        <img ref={image} hidden={preview.state !== "ready"} alt={preview.name} src={preview.url} />
      </>
    );
  };
  return (
    <div className="attachment-preview" onKeyDownCapture={suppressTransferActivation}>
      <ButtonControl
        data-attachment-control
        type="button"
        ref={control}
        onPress={() => {
          interaction.close(true);
        }}
      >
        {p.text("ui.close")}
      </ButtonControl>
      {body()}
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
          void interaction.receive(transfer, trigger.current);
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
      renderSupplement={(row) =>
        preview === null || preview.id !== row.key ? null : (
          <AttachmentPreview key={preview.generation} preview={preview} interaction={interaction} />
        )
      }
    />
  );
};

const useCurrentUpload = (
  enabled: boolean,
  offer: OperationAffordance | undefined,
  onAdd: Props["onAdd"],
) => {
  // Reading a file takes time. The file then goes to the offer that is current at that moment.
  const add = (file: CapturedAttachment) => {
    if (enabled && offer !== undefined) {
      onAdd(offer, file);
    }
  };
  const current = useRef({ enabled, add });
  useLayoutEffect(() => {
    current.current = { enabled, add };
  });
  const select = (file: CapturedAttachment) => {
    current.current.add(file);
  };
  return { available: () => current.current.enabled, select };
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
  return capturing ? <p role="status">{p.text("ui.attachments.transferStopping")}</p> : null;
};

const AttachmentWorkspace = ({
  owner,
  target,
  credential,
  document,
  sequence,
  onRefusal,
  clearRefusal,
  props,
}: {
  owner: OwnerScope;
  target: Target;
  credential: string;
  document: HumanDocument;
  sequence: number;
  onRefusal: (notice: OpenNotice) => void;
  clearRefusal: () => void;
  props: Props;
}) => {
  const interaction = useAttachmentInteraction(
    owner,
    target,
    credential,
    sequence,
    onRefusal,
    clearRefusal,
  );
  const capturing = useSyncExternalStore(
    subscribeAttachmentCapture,
    attachmentCaptureBusy,
    attachmentCaptureBusy,
  );
  const region = attachmentRegion(document);
  const content = region?.content;
  const table = content?.kind === "TABLE" ? content : null;
  const add = addOffer(document);
  const editing = props.editing || !props.authoringAvailable;
  const upload = useCurrentUpload(!editing, add, props.onAdd);
  return (
    <div>
      {add === undefined || !props.authoringAvailable ? null : (
        <AttachmentPicker
          enabled={!editing}
          busy={interaction.busy || capturing}
          choose={(selection) => {
            void interaction.choose(selection, upload.available, upload.select);
          }}
        />
      )}
      <AttachmentTransferStatus interaction={interaction} capturing={capturing} />
      {interaction.notice === null ? null : (
        <p role="alert">
          <NoticeView value={interaction.notice} />
        </p>
      )}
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
  const scope = JSON.stringify([owner, target, credential]);
  const [refusal, setRefusal] = useState<{ scope: string; notice: OpenNotice } | null>(null);
  const listNotice = invalid ? localNotice("incomplete") : query.message;
  const notice = refusal?.scope === scope ? refusal.notice : listNotice;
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
          key={JSON.stringify([owner, target, credential, sequence])}
          owner={owner}
          target={target}
          credential={credential}
          document={document}
          sequence={sequence}
          clearRefusal={() => {
            setRefusal(null);
          }}
          onRefusal={(feedback) => {
            setRefusal({ scope, notice: feedback });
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

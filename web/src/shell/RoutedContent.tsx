import { Page } from "../ui/Page";
import { DocumentTitleScope, useDocumentTitle } from "../hooks/useDocumentTitle";
import { WorkDialog } from "../ui/WorkDialog";
import { hasOwnFocus } from "../ui/dialog-focus";
import { Button } from "../ui/Button";
import { PageMoves } from "../ui/PageMoves";
import { DataTable } from "../ui/DataTable";
import { SubjectHeader } from "../ui/SubjectHeader";
import { renderCatalogKey } from "../presentation/messages";
import { PresentedValue } from "../components/PresentedValue";
import "../features/case/entry-selection.css";
import { operationTask } from "../protocol/taskCatalog";
import type { ServiceResponse, CurrentCase, CaseLinkedReceipt } from "../api/service";
import { useCaseCreationControl, useRequesterContext } from "../hooks/useRequesterContext";
import { hasDocumentSubject } from "../protocol/types";
import { useEndpointPage, useNewRefusal } from "../hooks/useEndpointPage";
import type {
  Affordance,
  CaseSelector,
  EndpointId,
  RequestByEndpoint,
  PresentedEntry,
  RegionContent,
  RegionRow,
} from "@contracts/client";
import { diagnosticMessageKeys } from "@contracts/messages";

import {
  allActions,
  isOperationAffordance,
  type OperationAffordance,
} from "../operation/affordances";
import type { MutationLockChange } from "../hooks/useWorkspaceMutationLock";
import type { PeopleHistory as PeopleHistoryType } from "../features/people/PeopleHistory";
import { SettingsPage } from "../features/settings/SettingsPage";
import type { useCaseNavigation } from "../routing/useCaseNavigation";
import { useEffect, useState, useCallback, useId, type ComponentProps } from "react";
import { ViewModule } from "./ViewModule";

import { usePresentation } from "../presentation/context";
import { NoticeView } from "../presentation/Message";
import { productMetadata } from "../protocol/productMetadata";
import { isCaseAct, type ActKind } from "../operation/metadata";
import { isCanonicalUuid } from "../protocol/uuid";
import type { Route } from "../routing/routes";
import type { PeoplePanel as PeoplePanelType } from "../features/people/PeoplePanel";
import type { CaseDetail as CaseDetailType } from "../features/case/CaseDetail";
import { ReminderQueue } from "../features/work/ReminderQueue";
import { CaseReport } from "../features/work/worklist/SummaryBand";
import { CaseList } from "../features/work/CaseList";
import { MissingPage } from "./MissingPage";
import type {
  OpenedEditor as OpenedEditorType,
  OperationEditor as OperationEditorType,
} from "../features/operation/OperationEditor";
import type { OperationOpening, Openings } from "../operation/opening";
import { useOpenings } from "../hooks/EndpointProvider";

const AccountSelectionRecovery = () => {
  const p = usePresentation();
  const heading = useId();
  return (
    <Page id={heading} title={p.text("view.PEOPLE.label")}>
      <p role="alert">{p.text("diagnostic.ACTOR_ID_REQUIRED")}</p>
      <a href="/people">{p.text("view.PEOPLE.label")}</a>
    </Page>
  );
};

const loadDisclosureTrail = () =>
  import("../features/people/DisclosureTrail").then((module) => module.DisclosureTrail);
const DisclosureTrail = () => <ViewModule load={loadDisclosureTrail} viewProps={{}} />;

const loadPeopleHistory = () =>
  import("../features/people/PeopleHistory").then((module) => module.PeopleHistory);
const PeopleHistory = (props: ComponentProps<typeof PeopleHistoryType>) => (
  <ViewModule load={loadPeopleHistory} viewProps={props} />
);
const loadPeoplePanel = () =>
  import("../features/people/PeoplePanel").then((module) => module.PeoplePanel);
const PeoplePanel = (props: ComponentProps<typeof PeoplePanelType>) => (
  <ViewModule load={loadPeoplePanel} viewProps={props} />
);
const loadCaseDetail = () =>
  import("../features/case/CaseDetail").then((module) => module.CaseDetail);
const CaseDetail = (props: ComponentProps<typeof CaseDetailType>) => (
  <ViewModule load={loadCaseDetail} viewProps={props} />
);
const loadOperationEditor = () =>
  import("../features/operation/OperationEditor").then((module) => module.OperationEditor);
const OperationEditor = (props: ComponentProps<typeof OperationEditorType>) => (
  <ViewModule load={loadOperationEditor} viewProps={props} />
);
const loadOpenedEditor = () =>
  import("../features/operation/OperationEditor").then((module) => module.OpenedEditor);
const OpenedEditor = (props: ComponentProps<typeof OpenedEditorType>) => (
  <ViewModule load={loadOpenedEditor} viewProps={props} />
);
const loadRecoveryPanel = () =>
  import("../features/recovery/RecoveryPanel").then((module) => module.RecoveryPanel);
const RecoveryPanel = ({ operationId }: { operationId: string }) => (
  <ViewModule
    load={loadRecoveryPanel}
    viewProps={operationId === "" ? {} : { initialOperationId: operationId }}
  />
);

export type EditorCallbacks = {
  setLocked: MutationLockChange;
  committed: (receipt: CaseLinkedReceipt, operationId: string) => void;
};
type EditorRoute = Extract<Route, { screen: "caseAct" }>;
type EditorSelectionProps = {
  current: CurrentCase;
  route: EditorRoute;
  onExact: (value: OperationOpening) => void;
  onChoose: (current: CurrentCase, action: OperationAffordance) => void;
  onClose: () => void;
  onUnavailable: () => void;
};
const matchesSelection = (
  binding: OperationAffordance["binding"],
  identity: { memberName: string } | null,
  selection: EditorRoute["selection"],
  chooser: boolean,
): boolean => {
  if (identity === null) {
    return selection === undefined && !chooser;
  }
  const fields: Readonly<Record<string, unknown>> = binding;
  const id = fields[identity.memberName];
  return (
    isCanonicalUuid(id) &&
    (chooser ? selection === undefined : selection?.kind === "selected" && selection.id === id)
  );
};

const matchesEditorAction = (
  action: Affordance,
  route: EditorRoute,
  current: CurrentCase,
  chooser = false,
): action is OperationAffordance => {
  if (action.task !== route.act || !isOperationAffordance(action) || action.blocked !== null) {
    return false;
  }
  const { binding } = action;
  const declaration = operationTask(action.task).binding;
  return (
    declaration !== null &&
    binding.kind === declaration.kind &&
    "target" in binding &&
    binding.target.kind === "ID" &&
    binding.target.caseId === current.subject.caseId &&
    matchesSelection(binding, declaration.identity, route.selection, chooser)
  );
};
type EntrySelectionSource = {
  [K in EndpointId]: RequestByEndpoint[K] extends { target: CaseSelector }
    ? "cursor" extends keyof RequestByEndpoint[K]
      ? K
      : never
    : never;
}[EndpointId];
type EntrySelectionDeclaration = { readonly promptId: string; readonly from: EntrySelectionSource };

const entrySelectionPage = (reply: ServiceResponse<EntrySelectionSource>) => {
  if (reply.outcome.kind !== "SUCCEEDED") {
    return null;
  }
  const { document } = reply.outcome;
  if (!hasDocumentSubject(document, "CASE") || document.basis.kind !== "SNAPSHOT") {
    return null;
  }
  return {
    document,
    items: document.screen.regions.flatMap(({ content }) =>
      content.kind === "TABLE" ? content.rows.flatMap((row) => row.actions ?? []) : [],
    ),
    nextCursor: document.nextCursor,
    basis: document.basis.observation,
    screen: document.screen,
    disclosure: document.disclosure,
  };
};
const entrySelectionKey = (page: NonNullable<ReturnType<typeof entrySelectionPage>>) =>
  JSON.stringify(page.document.subject);
type EntryPage = NonNullable<ReturnType<typeof entrySelectionPage>>;
type EntryQuery = ReturnType<typeof useEndpointPage<EntrySelectionSource, Affordance, EntryPage>>;

const rowFacts = (table: Extract<RegionContent, { kind: "TABLE" }>, row: RegionRow) =>
  table.columns
    .flatMap<PresentedEntry>(({ key, labelId, prominence }, index) => {
      const value = row.values[index];
      return value === undefined || prominence === "DETAIL"
        ? []
        : [{ key, labelId, prominence, value }];
    })
    .concat(
      row.detail?.sections?.flatMap(({ entries }) =>
        entries.filter(({ prominence }) => prominence !== "DETAIL"),
      ) ?? [],
    );

const entryFacts = (screen: CurrentCase["screen"], action: OperationAffordance) => {
  const identity = operationTask(action.task).binding?.identity;
  const fields: Readonly<Record<string, unknown>> = action.binding;
  const id = identity === null || identity === undefined ? undefined : fields[identity.memberName];
  if (id === undefined) {
    return undefined;
  }
  for (const { content } of screen.regions) {
    if (content.kind === "TABLE") {
      const row = content.rows.find(({ key }) => key === id);
      if (row !== undefined) {
        return rowFacts(content, row);
      }
    }
  }
  return undefined;
};

const selectedEditor = (
  openings: Openings,
  current: CurrentCase,
  action: OperationAffordance,
  screen = current.screen,
): OperationOpening =>
  openings.seal({ current, affordance: action, entryFacts: entryFacts(screen, action) });

/** Every page was searched. A place that was refused twice would be refused for ever. */
const searchEnded = ({ loading, message, moves, restarts }: EntryQuery) =>
  !loading && message === null && (moves.next === null || restarts > 1);
const entrySelection = (page: EntryQuery, current: CurrentCase, route: EditorRoute) => {
  const exact = route.selection?.kind === "selected";
  const matching = page.items.filter((candidate): candidate is OperationAffordance =>
    matchesEditorAction(candidate, route, current, !exact),
  );
  const subject = page.page?.document.subject;
  const wrongCase = subject !== undefined && subject.caseId !== current.subject.caseId;
  const outdated = subject !== undefined && subject.revision !== current.subject.revision;
  return {
    exact,
    action: exact && !wrongCase ? matching[0] : undefined,
    outdated: outdated && !wrongCase,
    unavailable: wrongCase || (searchEnded(page) && matching.length === 0),
  };
};

const focusSelectionPrompt = (element: HTMLParagraphElement | null) => {
  if (element !== null) {
    requestAnimationFrame(() => {
      const dialog = element.closest('[role="dialog"]');
      if (dialog !== null && !hasOwnFocus(dialog)) {
        element.focus();
      }
    });
  }
};

const EntryChoiceButton = ({
  action,
  facts,
  timeZone,
  choose,
}: {
  action: OperationAffordance;
  facts: ReadonlyArray<PresentedEntry>;
  timeZone: string;
  choose: () => void;
}) => {
  const p = usePresentation();
  const descriptionId = useId();
  const verb = renderCatalogKey(p, action.shortLabelId ?? action.labelId);
  const payment = facts.find(({ key }) => key === "paymentId")?.value;
  const name =
    payment?.kind === "IDENTIFIER"
      ? p.text("ui.rowActionLabel", { action: verb, row: payment.value })
      : undefined;
  return (
    <>
      <span id={descriptionId} className="sr-only">
        {facts.map(({ key, labelId, value }) => (
          <span key={key}>
            {renderCatalogKey(p, labelId)} <PresentedValue value={value} timeZone={timeZone} />{" "}
          </span>
        ))}
      </span>
      <Button
        className="data-table-recommended"
        variant="secondary"
        compact
        aria-describedby={descriptionId}
        {...(name === undefined ? {} : { "aria-label": name })}
        onPress={choose}
      >
        {verb}
      </Button>
    </>
  );
};

const EntryChoiceRows = ({
  page,
  route,
  current,
  onChoose,
}: Pick<EditorSelectionProps, "route" | "current" | "onChoose"> & {
  page: EntryPage | null;
}) =>
  page?.screen.regions.map(({ role, content }) => {
    if (content.kind !== "TABLE") {
      return null;
    }
    const rows = content.rows.flatMap((row) => {
      const offered = row.actions?.find((candidate) =>
        matchesEditorAction(candidate, route, current, true),
      );
      return offered === undefined ? [] : [{ ...row, actions: [offered] }];
    });
    return rows.length === 0 ? null : (
      <div key={role} className="entry-choices">
        <DataTable
          list={role}
          view={{ kind: "TABLE", columns: content.columns, rows }}
          timeZone={page.basis.timeZone}
          renderControls={(row) => {
            const offered = row.actions?.[0];
            return offered !== undefined && matchesEditorAction(offered, route, current, true) ? (
              <EntryChoiceButton
                action={offered}
                facts={rowFacts(content, row)}
                timeZone={page.basis.timeZone}
                choose={() => {
                  onChoose(current, offered);
                }}
              />
            ) : null;
          }}
        />
      </div>
    );
  });

type EntryReadProps = Pick<
  EditorSelectionProps,
  "current" | "route" | "onExact" | "onUnavailable"
> & { revalidate: () => void; declaration: EntrySelectionDeclaration };
/** Reads the case's entries, page by page until the one that the route names. */
const useEntryPages = ({
  current,
  route,
  onExact,
  onUnavailable,
  revalidate,
  declaration,
}: EntryReadProps) => {
  const openings = useOpenings();
  const input = useCallback(
    (cursor: string | null) => ({
      target: route.target,
      ...(cursor === null ? {} : { cursor }),
    }),
    [route.target],
  );
  const page = useEndpointPage<
    EntrySelectionSource,
    Affordance,
    NonNullable<ReturnType<typeof entrySelectionPage>>
  >(
    declaration.from,
    input,
    entrySelectionPage,
    useNewRefusal(revalidate),
    undefined,
    entrySelectionKey,
  );
  const { exact, action, outdated, unavailable } = entrySelection(page, current, route);
  useEffect(() => {
    if (outdated) {
      revalidate();
    } else if (action !== undefined) {
      onExact(selectedEditor(openings, current, action, page.page?.screen));
    } else if (unavailable) {
      onUnavailable();
    } else if (exact && !page.loading && page.message === null) {
      page.moves.next?.();
    }
  }, [
    outdated,
    action,
    current,
    onExact,
    onUnavailable,
    openings,
    revalidate,
    exact,
    page,
    unavailable,
  ]);
  return { page, exact, outdated, unavailable };
};
/** Finds the entry of a form again after a refusal took its control. The form itself stays. */
const EntryAgain = (props: EntryReadProps) => {
  useEntryPages(props);
  return null;
};

export const EntrySelection = ({
  onChoose,
  onClose,
  ...read
}: EditorSelectionProps & EntryReadProps) => {
  const p = usePresentation();
  const promptId = useId();
  const { current, route, declaration } = read;
  const { page, exact, outdated, unavailable } = useEntryPages(read);
  if (unavailable) {
    return null;
  }
  const loading = page.loading || exact;
  return (
    <WorkDialog
      title={p.actLabel(route.act)}
      closeLabel={p.text("ui.close")}
      isOpen
      isDismissable
      identity={
        <SubjectHeader
          region={current.screen.regions.find(({ role }) => role === "IDENTITY")}
          timeZone={current.basis.observation.timeZone}
          renderTitle={(reference) => <h3 className="case-context-title">{reference}</h3>}
        />
      }
      onOpenChange={(open) => {
        if (!open) {
          onClose();
        }
      }}
    >
      {exact ? null : (
        <p id={promptId} tabIndex={-1} ref={focusSelectionPrompt}>
          {renderCatalogKey(p, declaration.promptId)}
        </p>
      )}
      {page.message === null ? null : (
        <>
          <p role="alert">
            <NoticeView value={page.message} />
          </p>
          <Button variant="secondary" onPress={page.retry}>
            {p.text("ui.tryAgain")}
          </Button>
        </>
      )}
      {loading ? <p role="status">{p.text("ui.loadingCurrentCase")}</p> : null}
      <EntryChoiceRows
        page={outdated || exact ? null : page.page}
        route={route}
        current={current}
        onChoose={onChoose}
      />
      {exact ? null : <PageMoves moves={page.moves} top={promptId} />}
    </WorkDialog>
  );
};

const selectCurrentEditor = (
  openings: Openings,
  current: CurrentCase,
  route: EditorRoute,
  direct: boolean,
) => {
  if (!direct) {
    return null;
  }
  const action = allActions(current).find((candidate): candidate is OperationAffordance =>
    matchesEditorAction(candidate, route, current),
  );
  return action === undefined ? null : selectedEditor(openings, current, action);
};

const editorEntry = (route: EditorRoute & { act: ActKind }, current: boolean) => {
  const definition = operationTask(route.act);
  const requiresIdentity = Boolean(definition.binding?.identity);
  const admissible = current && route.selection?.kind !== "invalid";
  const picker = admissible ? definition.selection : null;
  return {
    direct:
      admissible &&
      (requiresIdentity ? route.selection?.kind === "selected" : route.selection === undefined),
    picker,
    unavailableWithoutMatch: current && picker === null,
    autoReview: requiresIdentity && !definition.inputs.some((input) => input.source === "AUTHORED"),
  };
};

/** Where to read the entry whose control a refusal released, if it has a place of its own. */
const lostEntry = (
  openings: Openings,
  opened: OperationOpening,
  picker: EntrySelectionDeclaration | null,
) => (openings.read(opened, () => true) === null ? picker : null);

const RoutableCaseEditor = ({
  route,
  current,
  revalidate,
  onClose,
  onChoose,
  onUnavailable,
  onObserved,
  disclosureAvailable,
  currentForEntry,
  committed,
  setLocked,
}: EditorCallbacks & {
  route: EditorRoute & { act: ActKind };
  current: CurrentCase | null;
  revalidate: () => void;
  onClose: () => void;
  onChoose: EditorSelectionProps["onChoose"];
  onUnavailable: () => void;
  onObserved: () => void;
  disclosureAvailable: boolean;
  currentForEntry: boolean;
}) => {
  const openings = useOpenings();
  const [opened, setOpened] = useState<OperationOpening | null>(null);
  const [withdrawn, setWithdrawn] = useState(false);
  const entry = editorEntry(route, currentForEntry);
  const selection =
    opened ??
    (current === null ? null : selectCurrentEditor(openings, current, route, entry.direct));
  if (opened === null && selection !== null) {
    setOpened(selection);
  }
  const unavailable = selection === null && entry.unavailableWithoutMatch;
  useEffect(() => {
    if (unavailable) {
      onUnavailable();
    }
  }, [onUnavailable, unavailable]);
  if (selection === null) {
    return entry.picker === null || current === null ? null : (
      <EntrySelection
        declaration={entry.picker}
        route={route}
        current={current}
        onExact={setOpened}
        onChoose={onChoose}
        onClose={onClose}
        onUnavailable={onUnavailable}
        revalidate={revalidate}
      />
    );
  }
  const lost = withdrawn ? null : lostEntry(openings, selection, entry.picker);
  return (
    <>
      {lost !== null && current !== null ? (
        <EntryAgain
          declaration={lost}
          route={route}
          current={current}
          onExact={setOpened}
          onUnavailable={() => {
            setWithdrawn(true);
          }}
          revalidate={revalidate}
        />
      ) : null}
      <OpenedEditor
        definition={productMetadata}
        opening={selection}
        withdrawn={withdrawn}
        onReleased={() => {
          setOpened(null);
        }}
        observedCase={current}
        initialAct={route.act}
        autoReview={entry.autoReview}
        disclosureAvailable={disclosureAvailable}
        onCaseObserved={onObserved}
        onClose={onClose}
        onCommitted={committed}
        onMutationLockChange={setLocked}
      />
    </>
  );
};

export const CaseCreationRefusal = () => {
  const refusal = useRequesterContext()?.subject.caseOpenRefusal;
  // The requester screen already announces the register-wide maintenance notice.
  if (
    refusal === undefined ||
    refusal.message.messageId === diagnosticMessageKeys.REGISTER_MAINTENANCE
  ) {
    return null;
  }
  return (
    <div role="alert">
      <NoticeView value={{ kind: "human", advice: refusal }} />
    </div>
  );
};

const NewCaseEditor = ({
  setLocked,
  committed,
  disclosureAvailable,
  onClose,
}: EditorCallbacks & { disclosureAvailable: boolean; onClose: () => void }) => {
  const p = usePresentation();
  const action = useCaseCreationControl();
  const [initial, setInitial] = useState<ActKind | null>(null);
  if (initial === null && action !== undefined && isCaseAct(action.task)) {
    setInitial(action.task);
  }
  useDocumentTitle(initial === null ? null : p.actLabel(initial));
  if (initial === null) {
    return <CaseCreationRefusal />;
  }
  return (
    <>
      {action === undefined ? <CaseCreationRefusal /> : null}
      <OperationEditor
        definition={productMetadata}
        current={null}
        observedCase={null}
        initialAct={initial}
        disclosureAvailable={disclosureAvailable && action?.task === initial}
        onClose={onClose}
        onCommitted={committed}
        onMutationLockChange={setLocked}
      />
    </>
  );
};

const AreaContent = ({
  route,
  setLocked,
  caseAvailable,
}: {
  route: Route;
  setLocked: MutationLockChange;
  caseAvailable: boolean;
}) => {
  switch (route.screen) {
    case "settings":
      return <SettingsPage />;
    case "reminders":
      return <ReminderQueue onLockChange={setLocked} disclosureAvailable={caseAvailable} />;
    case "recovery":
      return <RecoveryPanel key={route.operationId} operationId={route.operationId} />;
    case "disclosureTrail":
      return <DisclosureTrail />;
    case "peopleHistory":
      return <PeopleHistory key={route.actorId} actorId={route.actorId} />;
    case "missing":
      return <MissingPage inWorkspace />;
    default:
      return null;
  }
};
type CaseRouteProps = EditorCallbacks & {
  caseNavigation: ReturnType<typeof useCaseNavigation>;
  caseAvailable: boolean;
};
const CaseListRoute = ({
  creating,
  caseNavigation,
  caseAvailable,
  setLocked,
  committed,
}: CaseRouteProps & { creating: boolean }) => (
  <>
    <DocumentTitleScope active={!creating}>
      <CaseList
        onSelect={caseNavigation.selectCase}
        onOpenCase={caseNavigation.openCase}
        onMutationLockChange={setLocked}
        disclosureAvailable={caseAvailable}
        queryOverride={creating ? caseNavigation.openCaseQuery : undefined}
      />
    </DocumentTitleScope>
    {creating ? (
      <NewCaseEditor
        onClose={caseNavigation.backToCases}
        setLocked={setLocked}
        committed={committed}
        disclosureAvailable={caseAvailable}
      />
    ) : null}
  </>
);
const CaseRoute = ({
  route,
  caseNavigation,
  caseAvailable,
  caseAuthoringAvailable,
  refresh,
  onFind,
  setLocked,
  committed,
}: CaseRouteProps & {
  route: Extract<Route, { screen: "case" | "caseAct" }>;
  refresh: number;
  onFind: ComponentProps<typeof CaseDetailType>["onFind"];
  caseAuthoringAvailable: boolean;
}) => {
  const act = route.screen === "caseAct" ? route.act : null;
  if (act !== null && !isCaseAct(act)) {
    return <MissingPage inWorkspace />;
  }
  const operationKey = JSON.stringify(route);
  const operation: ComponentProps<typeof CaseDetailType>["operation"] =
    route.screen === "caseAct" && act !== null
      ? {
          key: operationKey,
          act,
          onClose: () => {
            caseNavigation.closeAct(route.target);
          },
          render: (current, revalidate, onUnavailable, available, onObserved, currentForEntry) => (
            <RoutableCaseEditor
              key={operationKey}
              route={{ ...route, act }}
              current={current}
              revalidate={revalidate}
              onUnavailable={onUnavailable}
              onChoose={caseNavigation.openAct}
              onObserved={onObserved}
              onClose={() => {
                caseNavigation.closeAct(route.target);
              }}
              disclosureAvailable={available}
              currentForEntry={currentForEntry}
              setLocked={setLocked}
              committed={committed}
            />
          ),
        }
      : undefined;
  return (
    <CaseDetail
      target={route.target}
      reloadSignal={refresh}
      disclosureAvailable={caseAvailable}
      authoringAvailable={caseAuthoringAvailable}
      definition={productMetadata.catalog}
      onBack={caseNavigation.backToCases}
      onFind={onFind}
      onAct={caseNavigation.openAct}
      onMutationLockChange={setLocked}
      operation={operation}
    />
  );
};
export const RoutedContent = ({
  route,
  setLocked,
  committed,
  refresh,
  peopleAvailable = true,
  caseAvailable = true,
  caseAuthoringAvailable = caseAvailable,
  caseNavigation,
  onFind,
  ...access
}: EditorCallbacks & {
  route: Route;
  refresh: number;
  peopleAvailable?: boolean;
  unanswered?: boolean;
  caseAvailable?: boolean;
  caseAuthoringAvailable?: boolean;
  onFind?: ComponentProps<typeof CaseDetailType>["onFind"];
  caseNavigation: ReturnType<typeof useCaseNavigation>;
}) => {
  const callbacks = { setLocked, committed, caseAvailable, caseNavigation };
  switch (route.screen) {
    case "caseReport":
      return <CaseReport query={route.query} available={caseAvailable} />;
    case "cases":
    case "newCase":
      return <CaseListRoute creating={route.screen === "newCase"} {...callbacks} />;
    case "case":
    case "caseAct":
      return (
        <CaseRoute
          route={route}
          refresh={refresh}
          onFind={onFind}
          caseAuthoringAvailable={caseAuthoringAvailable}
          {...callbacks}
        />
      );
    case "people":
      if (route.actorId !== "" && !isCanonicalUuid(route.actorId)) {
        return <AccountSelectionRecovery />;
      }
      return (
        <PeoplePanel onLockChange={setLocked} disclosureAvailable={peopleAvailable} {...access} />
      );
    default:
      return <AreaContent route={route} setLocked={setLocked} caseAvailable={caseAvailable} />;
  }
};

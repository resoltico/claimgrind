import { WorklistToolbar, worklistSearchId } from "./WorklistToolbar";
import { clearWorklistFilter } from "./WorklistFilters";
import { useDocumentTitle } from "../../../hooks/useDocumentTitle";
import { Page, PageHeading } from "../../../ui/Page";
import { CasesBreadcrumb } from "../../../components/CasesBreadcrumb";
import { apiEndpoints } from "../../../api/service";
import { isDisclosureRefused } from "../../../api/outcomes";
import type { ApiResult, EndpointOutcome } from "../../../protocol/types";
import { ScreenView } from "../../../ui/ScreenView";
import { limits, type CaseSummarySelection, type HumanRejection } from "@contracts/client";
import { useEndpoint } from "../../../hooks/useEndpoint";
import { usePresentation } from "../../../presentation/context";
import { useMemo, useRef, useState, useSyncExternalStore, type RefObject } from "react";
import { createPortal } from "react-dom";
import { CsvExportButton } from "../../../components/CsvExportButton";
import { Button } from "../../../ui/Button";
import { Icon } from "../../../ui/icons";
import { Select } from "../../../ui/Select";
import { queryInput } from "../../../protocol/taskCatalog";
import { renderCatalogKey } from "../../../presentation/messages";
import { isTerm, isVocabulary } from "../../../presentation/terms";
import { NoticeView } from "../../../presentation/Message";
import { useRequesterContext } from "../../../hooks/useRequesterContext";
import { useSessionContext } from "../../../session/SessionContext";
import {
  parseReportQuery,
  reportPath,
  worklistPath,
  worklistSelectionInput,
  reportDateFields,
  type WorklistQuery,
} from "../../../routing/worklistQuery";
import { CaseSelectionRecovery } from "./CaseSelectionRecovery";
import { navigate, routeRevisionSnapshot, subscribeRoute } from "../../../routing/navigation";
import { useSettingsDetour } from "../../../hooks/SettingsDetourContext";

const isInvalidContinuation = (rejection: HumanRejection | null, cursor: string | undefined) =>
  cursor !== undefined &&
  rejection?.kind === "REFUSED" &&
  ["diagnostic.INVALID_CURSOR", "diagnostic.TRAVERSAL_CHANGED"].includes(
    rejection.advice.message.messageId,
  );

const useReportExportAvailable = (result: ApiResult<EndpointOutcome> | null) => {
  const [admitted, setAdmitted] = useState(false);
  if (result === null) {
    return admitted;
  }
  const authorized = result.kind === "outcome" && result.value.outcome.kind === "SUCCEEDED";
  const refused =
    isDisclosureRefused(result) ||
    (result.kind === "outcome" && result.value.outcome.kind === "REJECTED");
  if ((authorized || refused) && admitted !== authorized) {
    setAdmitted(authorized);
  }
  return authorized || (admitted && !refused);
};

type ReportPosition = { cursor?: string; page: number; restart: number };
type ReportProps = {
  selection: CaseSummarySelection;
  exportAvailable: boolean;
  title: RefObject<HTMLHeadingElement | null>;
  exportSlot: HTMLElement | null;
};
const ReportRead = ({
  selection,
  exportAvailable,
  exportSlot,
  position: { cursor, page, restart },
  routeRevision,
  move,
}: ReportProps & {
  position: ReportPosition;
  routeRevision: number;
  move: (button: HTMLButtonElement, cursor?: string) => void;
}) => {
  const p = usePresentation();
  const query = useEndpoint(
    apiEndpoints.caseSummary,
    { ...selection, limit: limits.maximumPageSize, ...(cursor === undefined ? {} : { cursor }) },
    true,
    `report:${routeRevision}:${restart}`,
  );
  const summary = query.value?.outcome.kind === "SUCCEEDED" ? query.value.outcome.document : null;
  const outcome = query.value?.outcome;
  const invalidContinuation = isInvalidContinuation(
    outcome?.kind === "REJECTED" ? outcome.rejection : null,
    cursor,
  );
  const exportAuthorized = useReportExportAvailable(query.result);

  const next = summary?.nextCursor ?? null;
  const announcement = () =>
    (page > 1 || restart > 0) && summary !== null && !query.loading
      ? p.text("ui.reportPage", { page: p.integer(page) })
      : "";
  const restartButton = () => (
    <button
      type="button"
      onClick={(event) => {
        move(event.currentTarget);
      }}
    >
      {p.text("ui.restartReport")}
    </button>
  );
  const content = () => {
    if (query.loading) {
      return (
        <p className="summary-band" role="status" aria-busy="true">
          {p.text("ui.loading")}
        </p>
      );
    }
    if (query.message !== null) {
      return (
        <div className="summary-band" role="alert">
          <NoticeView value={query.message} />
          {invalidContinuation ? (
            restartButton()
          ) : (
            <button type="button" onClick={query.reload}>
              {p.text("ui.tryAgain")}
            </button>
          )}
        </div>
      );
    }
    if (summary?.basis.kind !== "SNAPSHOT" || summary.screen === null) {
      return null;
    }
    return <ScreenView view={summary.screen} timeZone={summary.basis.observation.timeZone} />;
  };

  const navigation = () => (
    <>
      {cursor === undefined || invalidContinuation ? null : restartButton()}
      {next === null || query.loading ? null : (
        <button
          type="button"
          onClick={(event) => {
            move(event.currentTarget, next);
          }}
        >
          {p.text("ui.nextReportPage")}
        </button>
      )}
    </>
  );

  return (
    <>
      {exportSlot === null
        ? null
        : createPortal(
            <CsvExportButton
              selection={{ query: apiEndpoints.caseSummary, selection }}
              available={exportAvailable && exportAuthorized}
              label="ui.exportReportCsv"
            />,
            exportSlot,
          )}
      <p className="sr-only" aria-live="polite" aria-atomic="true">
        {announcement()}
      </p>
      {content()}
      {navigation()}
    </>
  );
};

const Report = ({ title, ...props }: ReportProps) => {
  const [position, setPosition] = useState<ReportPosition>({ page: 1, restart: 0 });
  const routeRevision = useSyncExternalStore(subscribeRoute, routeRevisionSnapshot);
  const parked = useSettingsDetour()?.paused === true;
  const move = (button: HTMLButtonElement, cursor?: string) => {
    if (document.activeElement === button) {
      title.current?.focus({ preventScroll: true });
    }
    setPosition((current) =>
      cursor === undefined
        ? { page: 1, restart: current.restart + 1 }
        : { cursor, page: current.page + 1, restart: current.restart },
    );
  };
  return parked ? null : (
    <ReportRead
      key={routeRevision}
      {...props}
      title={title}
      position={position}
      routeRevision={routeRevision}
      move={move}
    />
  );
};

const reportGroupingId = "report-grouping";

const ReportSelection = ({
  selection,
  change,
}: {
  selection: WorklistQuery;
  change: (next: WorklistQuery, focusId: string) => void;
}) => {
  const p = usePresentation();
  const items = Object.entries(selection).flatMap(([key, value]) => {
    const input = worklistSelectionInput(key);
    if (input === undefined) {
      return [];
    }
    const { vocabulary } = input;
    return (Array.isArray(value) ? value : [value]).flatMap((atom) => {
      if (typeof atom !== "string" || atom === "") {
        return [];
      }
      let display = reportDateFields.some((field) => field === key) ? p.date(atom) : atom;
      if (vocabulary !== null && isVocabulary(vocabulary) && isTerm(vocabulary, atom)) {
        display = p.term(vocabulary, atom);
      }
      return [{ key, label: renderCatalogKey(p, input.labelId), atom, display }];
    });
  });
  return items.length === 0 ? null : (
    <ul className="report-selection" aria-label={p.text("ui.filters")}>
      {items.map(({ key, label, atom, display }) => (
        <li key={`${key}:${atom}`}>
          <Button
            variant="secondary"
            aria-label={p.text("ui.clearFilter", { filter: label, value: display })}
            onPress={() => {
              change(clearWorklistFilter(selection, key, atom), worklistSearchId);
            }}
          >
            <span>{label}</span> <bdi>{display}</bdi> <Icon name="close" />
          </Button>
        </li>
      ))}
    </ul>
  );
};

type SummaryBandProps = {
  filter: CaseSummarySelection;
  change: (filter: CaseSummarySelection, focusId?: string) => void;
  exportAvailable?: boolean;
};
export const SummaryBand = ({ filter, change, exportAvailable = true }: SummaryBandProps) => {
  const p = usePresentation();
  const requester = useRequesterContext();
  const { state } = useSessionContext();
  const title = useRef<HTMLHeadingElement>(null);
  const [exportSlot, setExportSlot] = useState<HTMLSpanElement | null>(null);
  const { groupBy, ...filters } = filter;
  const [searchFrom, setSearchFrom] = useState(filter.text);
  const [search, setSearch] = useState(filter.text ?? "");
  if (searchFrom !== filter.text) {
    setSearchFrom(filter.text);
    setSearch(filter.text ?? "");
  }
  const grouping = queryInput(apiEndpoints.caseSummary, "input:groupBy");
  const options = [
    { value: "", label: p.text("ui.anyFilter") },
    ...grouping.choices
      .filter((option) => isTerm("caseGrouping", option))
      .map((value) => ({ value, label: p.term("caseGrouping", value) })),
  ];
  const worklist = worklistPath(filters);
  const casesPath = worklist === "/cases" ? worklistPath({ view: "ALL" }) : worklist;

  const changeFilters = (next: WorklistQuery, focusId?: string) => {
    setSearch(next.text ?? "");
    change(groupBy === undefined ? next : { ...next, groupBy }, focusId);
  };
  return (
    <Page
      className="summary-band"
      as="section"
      labelledBy="case-report-title"
      header={
        <div>
          <CasesBreadcrumb
            href={casesPath}
            onFollow={() => {
              navigate(casesPath);
            }}
          />
          <PageHeading
            id="case-report-title"
            title={p.text("ui.caseReport")}
            headingRef={title}
            primaryAction={
              <div className="toolbar-actions">
                <span ref={setExportSlot} />
              </div>
            }
          />
        </div>
      }
      toolbar={
        <WorklistToolbar
          query={filters}
          search={search}
          onSearch={setSearch}
          onChange={changeFilters}
          onSearchSelection={(next) => {
            changeFilters(next, worklistSearchId);
          }}
          allInDialog
          additionalFilters={
            <Select
              id={reportGroupingId}
              label={renderCatalogKey(p, grouping.labelId)}
              options={options}
              value={groupBy ?? ""}
              onChange={(value) => {
                change(
                  isTerm("caseGrouping", value) ? { ...filters, groupBy: value } : filters,
                  reportGroupingId,
                );
              }}
            />
          }
          appliedFilters={<ReportSelection selection={filters} change={changeFilters} />}
        />
      }
    >
      <Report
        key={JSON.stringify([
          requester?.subject.installationId,
          requester?.subject.actorId,
          state.epoch,
          filter,
        ])}
        title={title}
        selection={filter}
        exportAvailable={exportAvailable}
        exportSlot={exportSlot}
      />
    </Page>
  );
};

export const CaseReport = ({ query, available }: { query: string; available: boolean }) => {
  const p = usePresentation();
  useDocumentTitle(p.text("ui.caseReport"));
  const { state } = useSessionContext();
  const selection = useMemo(() => parseReportQuery(query), [query]);
  if (state.kind !== "authenticated") {
    return null;
  }
  return selection.kind === "invalid" ? (
    <CaseSelectionRecovery key={query} admission={selection} report />
  ) : (
    <SummaryBand
      key={`${state.epoch}:${state.token}`}
      filter={selection.selection}
      change={(next, focusId) => {
        navigate(
          reportPath(next),
          false,
          focusId,
          focusId === undefined ? undefined : window.scrollY,
          focusId,
        );
      }}
      exportAvailable={available}
    />
  );
};

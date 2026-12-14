import { apiEndpoints } from "../../api/service";
import { caseLinkView, reminderLinkView } from "../../routing/coreLinks";
import type {
  taskChoices,
  Link,
  HumanDocument,
  PresentedValue,
  WorkDateBasis,
} from "@contracts/client";
import { useEndpointCache } from "../../hooks/EndpointProvider";
import { usePresentation } from "../../presentation/context";
import { pluralKey, renderCatalogKey } from "../../presentation/messages";
import { PresentedValue as RenderValue } from "../../components/PresentedValue";
import { NoticeView } from "../../presentation/Message";
import { createContext, useContext, useMemo, type ReactNode } from "react";

import type { Notice } from "../../protocol/notices";
import { useEndpoint } from "../../hooks/useEndpoint";
import { useRequesterContext } from "../../hooks/useRequesterContext";
type Views<T> = { data: T | null; loading: boolean; message: Notice | null };
type ViewCounts<V> = {
  basis: WorkDateBasis;
  navigation: PresentedValue | null;
  items: ReadonlyArray<{
    view: V;
    label: PresentedValue;
    count: PresentedValue | null;
    prominence?: "PRIMARY" | "SECONDARY" | "DETAIL";
  }>;
};
export type CaseCounts = ViewCounts<(typeof taskChoices.caseView)[number]>;
export type ReminderCounts = ViewCounts<(typeof taskChoices.reminderView)[number]>;
const countData = <V,>(
  document: HumanDocument | null,
  area: "cases" | "reminders",
  selection: (link: Link) => V | undefined,
  role: "RESULTS" | "VIEW_COUNTS",
): ViewCounts<V> | null => {
  if (document === null || document.basis.kind !== "SNAPSHOT") {
    return null;
  }
  const items = document.screen.regions.flatMap((region) => {
    const { content } = region;
    if (region.role !== role || content.kind !== "TABLE") {
      return [];
    }
    const labelIndex = content.columns.findIndex((column) => column.key === "view");
    const countIndex = content.columns.findIndex((column) => column.key === "count");
    return content.rows.flatMap((row) => {
      const view = row.link === undefined ? undefined : selection(row.link);
      const label = row.values[labelIndex];
      const count = row.values[countIndex];
      return view === undefined || label === undefined || count === undefined
        ? []
        : [
            {
              view,
              label,
              count,
              ...(row.prominence === undefined ? {} : { prominence: row.prominence }),
            },
          ];
    });
  });
  if (role === "VIEW_COUNTS" && items.length === 0) {
    return null;
  }
  const totals = document.screen.regions.flatMap((region) =>
    region.role === "CONTEXT" && region.content.kind === "ENTRIES" ? region.content.entries : [],
  );
  return {
    basis: document.basis.observation,
    items,
    navigation: totals.find((entry) => entry.key === area)?.value ?? null,
  };
};
const caseView = caseLinkView;
const reminderView = reminderLinkView;
export type WorkspaceViews = { cases: Views<CaseCounts>; reminders: Views<ReminderCounts> };
export const WorkspaceViewsContext = createContext<WorkspaceViews | null>(null);
export const WorkspaceViewsProvider = ({ children }: { children: ReactNode }) => {
  const requester = useRequesterContext();
  const available =
    requester?.links.some(
      (named) => named.rel === "VIEW" && named.link.endpoint === apiEndpoints.caseList,
    ) === true;
  const scope =
    requester === null
      ? "unverified"
      : JSON.stringify([requester.subject.installationId, requester.subject.actorId]);
  const query = useEndpoint(apiEndpoints.workViews, {}, available, scope);
  const observed = query.value;
  const value = useMemo<WorkspaceViews>(() => {
    const document =
      available && observed?.outcome.kind === "SUCCEEDED" ? observed.outcome.document : null;
    return {
      cases: {
        data: countData(document, "cases", caseView, "RESULTS"),
        loading: query.loading,
        message: query.message,
      },
      reminders: {
        data: countData(document, "reminders", reminderView, "RESULTS"),
        loading: query.loading,
        message: query.message,
      },
    };
  }, [available, observed, query.loading, query.message]);
  return <WorkspaceViewsContext value={value}>{children}</WorkspaceViewsContext>;
};
export const useWorkspaceViews = () => {
  const value = useContext(WorkspaceViewsContext);
  if (value === null) {
    throw new Error("View counts require the authenticated workspace owner.");
  }
  return value;
};

export const caseQueueCounts = (document: HumanDocument) =>
  countData(document, "cases", caseView, "VIEW_COUNTS");
export const reminderQueueCounts = (document: HumanDocument) =>
  countData(document, "reminders", reminderView, "VIEW_COUNTS");

export const withoutQueueCounts = (screen: HumanDocument["screen"]): HumanDocument["screen"] => ({
  ...screen,
  regions: screen.regions.filter(({ role }) => role !== "VIEW_COUNTS"),
});

export const useQueueTabs = <V extends string>(
  counts: ViewCounts<V> | null,
  overview: ViewCounts<V> | null,
) => {
  const p = usePresentation();
  const observed = counts ?? overview;
  return (observed?.items ?? []).map(({ view, label, count, prominence }) => {
    const actual = counts === null ? null : count;
    let name: string | undefined;
    if (label.kind === "MESSAGE") {
      name = renderCatalogKey(p, label.messageId);
    } else if (label.kind === "TEXT") {
      name = label.value;
    }
    const menuLabel =
      name !== undefined && actual?.kind === "COUNT"
        ? p.text(pluralKey(p.language, "ui.viewWithCount", actual.value), {
            view: name,
            count: p.integer(actual.value),
          })
        : name;
    return {
      id: view,
      prominence,
      menuLabel,
      label: <RenderValue value={label} timeZone={observed!.basis.timeZone} />,
      count:
        actual === null ? null : <RenderValue value={actual} timeZone={observed!.basis.timeZone} />,
    };
  });
};

/** Missing view metadata is an error to recover from, never an empty result or a zero count. */
export const WorkspaceViewsStatus = ({ value }: { value: Views<CaseCounts | ReminderCounts> }) => {
  const p = usePresentation();
  const cache = useEndpointCache();
  const missing = value.data === null || value.data.items.length === 0;
  if (value.loading) {
    return missing ? <p role="status">{p.text("ui.loading")}</p> : null;
  }
  if (value.message === null && !missing) {
    return null;
  }
  return (
    <div role="alert">
      <NoticeView value={value.message ?? { kind: "local", reason: "incomplete" }} />
      <button
        type="button"
        onClick={() => {
          cache?.invalidate();
        }}
      >
        {p.text("ui.tryAgain")}
      </button>
    </div>
  );
};

import { apiEndpoints } from "../../api/service";
import { isOperationAffordance } from "../../operation/affordances";
import type {
  RegionRow,
  CaseSelector,
  ReminderListRequest,
  HumanResponseByEndpoint,
} from "@contracts/client";
import { reminderActionPresentation, type ReminderActHandler } from "./reminderActions";

import { ListFooter } from "../../ui/ListFooter";
import { ResultPages } from "../../ui/ResultPages";
import {} from "./reminder-list.css";
import { useCallback, useRef, type ReactNode } from "react";

import { useEndpointPage } from "../../hooks/useEndpointPage";
import { usePresentation } from "../../presentation/context";
import { reminderQueueCounts, withoutQueueCounts, type ReminderCounts } from "./WorkspaceViews";
import { NoticeView } from "../../presentation/Message";

const select = (reply: HumanResponseByEndpoint[typeof apiEndpoints.reminderList]) => {
  if (reply.outcome.kind !== "SUCCEEDED") {
    return null;
  }
  const doc = reply.outcome.document;
  if (doc.basis.kind !== "SNAPSHOT") {
    return null;
  }
  const screen = withoutQueueCounts(doc.screen);
  return {
    viewCounts: reminderQueueCounts(doc),
    items: screen.regions.flatMap((region) =>
      region.content.kind === "TABLE" ? region.content.rows : [],
    ),
    nextCursor: doc.nextCursor,
    basis: doc.basis.observation,
    screen,
    disclosure: doc.disclosure,
  };
};
export type ReminderQueueLayout = (
  content: ReactNode,
  counts: ReminderCounts | null,
  loading: boolean,
) => ReactNode;
type ObservedReminderPage = NonNullable<ReturnType<typeof select>>;
export const ReminderList = ({
  target,
  filter,
  onAct,
  onDisclosureRefused,
  renderQueue,
}: {
  target?: CaseSelector;
  filter: Omit<ReminderListRequest, "target" | "cursor" | "limit">;
  onAct?: ReminderActHandler;
  onDisclosureRefused?: () => void;
  renderQueue?: ReminderQueueLayout;
}) => {
  const p = usePresentation();
  const region = useRef<HTMLElement>(null);
  const pinned = renderQueue !== undefined;
  const input = useCallback(
    (cursor: string | null): ReminderListRequest => ({
      ...filter,
      ...(target === undefined ? {} : { target }),
      ...(cursor === null ? {} : { cursor }),
      limit: 50,
      ...(pinned ? { consistentSnapshot: true } : {}),
    }),
    [filter, target, pinned],
  );
  const result = useEndpointPage<typeof apiEndpoints.reminderList, RegionRow, ObservedReminderPage>(
    apiEndpoints.reminderList,
    input,
    select,
    onDisclosureRefused,
  );
  const load = (cursor: string | null, origin?: Element) => {
    if (origin === undefined || document.activeElement === origin) {
      region.current?.focus({ preventScroll: true });
    }
    void result.load(cursor);
  };
  const content = (
    <section
      ref={region}
      className="reminder-list"
      aria-label={p.text("label.reminders")}
      aria-busy={result.loading}
      tabIndex={-1}
    >
      {result.message === null ? null : (
        <div role="alert">
          <NoticeView value={result.message} />
          <button
            type="button"
            onClick={(event) => {
              load(null, event.currentTarget);
            }}
          >
            {p.text("ui.tryAgain")}
          </button>
        </div>
      )}
      {result.loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      <ResultPages
        showTableSections={false}
        views={result.views}
        actionPresentation={reminderActionPresentation}
        {...(onAct === undefined
          ? {}
          : {
              onAction: (action, _row, originId, implicit) => {
                if (isOperationAffordance(action)) {
                  onAct(action, originId, implicit);
                }
              },
            })}
      />
      {result.page === null && !result.refreshBusy ? null : (
        <ListFooter
          {...(result.page === null
            ? {}
            : { subject: "reminders" as const, count: result.items.length })}
          basis={result.page?.basis ?? null}
          continuation={result.cursor}
          loading={result.loading}
          load={load}
          busy={result.refreshBusy}
          refresh={result.refresh}
          retry={(origin) => {
            load(null, origin);
          }}
        />
      )}
    </section>
  );
  return renderQueue === undefined
    ? content
    : renderQueue(content, result.page?.viewCounts ?? null, result.loading);
};

import { EmptyState } from "../EmptyState";
import type { RegionInteraction, RowLink } from "./interaction";
import type { RegionContent, RegionTimelineEntry } from "@contracts/client";
import { usePresentation } from "../../presentation/context";
import { PresentedValue } from "../../components/PresentedValue";
import { SectionsView } from "../SectionsView";
import { renderCatalogKey } from "../../presentation/messages";
import { followLink } from "../../routing/followLink";
import { SuppliedMessage } from "../SuppliedMessage";
import { Button } from "../Button";
import { detailsOrigin, ListDetails, useDetails } from "../Details";
import { coreRowLink } from "./rowLink";
import "./timeline.css";

const TimelineTarget = ({
  value,
  link,
  timeZone,
}: {
  value: RegionTimelineEntry["target"];
  link: RowLink | undefined;
  timeZone: string;
}) => {
  if (value === undefined) {
    return null;
  }
  const field = <PresentedValue value={value} timeZone={timeZone} />;
  return link === undefined ? (
    field
  ) : (
    <a
      href={link.href}
      id={link.id}
      onClick={(event) => {
        followLink(event, link.follow);
      }}
    >
      {field}
    </a>
  );
};
export const Timeline = ({
  list,
  content,
  timeZone,
  linkNavigation,
  emptyId,
}: RegionInteraction & {
  /** Tells this history from other lists on the same page. */
  list: string;
  content: Extract<RegionContent, { kind: "TIMELINE" }>;
  timeZone: string;
  emptyId?: string | undefined;
}) => {
  const p = usePresentation();
  const { open } = useDetails();
  return (
    <>
      {content.entries.length === 0 && emptyId !== undefined ? (
        <EmptyState messageId={emptyId} />
      ) : (
        <div className="timeline-layout">
          <ol className="region-timeline">
            {content.entries.map((entry) => {
              const link = coreRowLink(entry.link, linkNavigation);
              return (
                <li key={entry.key} data-effect={entry.key}>
                  <span className="timeline-event">
                    <SuppliedMessage message={entry.summary} timeZone={timeZone} />
                  </span>
                  <PresentedValue
                    value={{ kind: "INSTANT", value: entry.when }}
                    timeZone={timeZone}
                  />
                  {entry.target === undefined ? null : (
                    <span className="timeline-subject">
                      <TimelineTarget value={entry.target} link={link} timeZone={timeZone} />
                    </span>
                  )}
                  <span className="timeline-actor">
                    <PresentedValue value={entry.who} timeZone={timeZone} />
                  </span>
                  <Button
                    className="timeline-details"
                    variant="quiet"
                    compact
                    {...detailsOrigin(list, entry.key)}
                    onPress={() => {
                      open(list, entry.key, p.text("ui.viewDetails"));
                    }}
                  >
                    {p.text("ui.viewDetails")}
                  </Button>
                </li>
              );
            })}
          </ol>
        </div>
      )}
      <ListDetails list={list} items={content.entries}>
        {(selected) => (
          <>
            {selected.target === undefined ? null : (
              <PresentedValue value={selected.target} timeZone={timeZone} />
            )}
            <SectionsView sections={selected.highlights} timeZone={timeZone} />
            {(selected.changes ?? []).length === 0 ? null : (
              <dl className="timeline-comparison" aria-label={p.text("label.changes")}>
                {selected.changes?.map((change) => (
                  <div key={change.key} data-change-label={change.labelId}>
                    <dt>{renderCatalogKey(p, change.labelId)}</dt>
                    <dd data-side="before">
                      {p.text("label.before")}{" "}
                      <PresentedValue value={change.before} timeZone={timeZone} />
                    </dd>
                    <dd data-side="after">
                      {p.text("label.after")}{" "}
                      <PresentedValue value={change.after} timeZone={timeZone} />
                    </dd>
                  </div>
                ))}
              </dl>
            )}
            <SectionsView sections={selected.details} headingLevel={3} timeZone={timeZone} />
          </>
        )}
      </ListDetails>
    </>
  );
};

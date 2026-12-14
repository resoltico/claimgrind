import { Fragment } from "react";
import type { ReviewPresentation as Presentation } from "@contracts/client";
import { usePresentation } from "../presentation/context";
import { renderCatalogKey } from "../presentation/messages";
import { PresentedValue } from "./PresentedValue";

/** Core orders the facts and identifies each group and its prominence. */
export const ReviewPresentation = ({
  value,
  timeZone,
  technical = false,
}: {
  value: Presentation;
  timeZone: string;
  technical?: boolean;
}) => {
  const p = usePresentation();
  const groups: { id: string | undefined; changes: Presentation["changes"][number][] }[] = [];
  for (const change of value.changes) {
    if ((change.prominence === "DETAIL") !== technical) {
      continue;
    }
    const previous = groups.at(-1);
    if (previous !== undefined && previous.id === change.groupId) {
      previous.changes.push(change);
    } else {
      groups.push({ id: change.groupId, changes: [change] });
    }
  }
  return groups.map(({ id, changes }) => (
    <Fragment key={changes[0]!.key}>
      {id === undefined ? null : <h3>{renderCatalogKey(p, id)}</h3>}
      <dl className="review-values">
        {changes.map((entry) => (
          <div key={entry.key}>
            <dt>{renderCatalogKey(p, entry.labelId)}</dt>
            {entry.mode === "AFTER" || entry.mode === "BEFORE" ? (
              <dd>
                <PresentedValue
                  value={entry.mode === "BEFORE" ? entry.before : entry.after}
                  timeZone={timeZone}
                />
              </dd>
            ) : (
              <dd className="review-comparison">
                <div className="review-before">
                  <span className="field-hint">{p.text("label.before")}</span>
                  <PresentedValue value={entry.before} timeZone={timeZone} />
                </div>
                <span className="review-arrow" aria-hidden="true">
                  →
                </span>
                <div className="review-after">
                  <span className="field-hint">{p.text("label.after")}</span>
                  <PresentedValue value={entry.after} timeZone={timeZone} />
                </div>
              </dd>
            )}
          </div>
        ))}
      </dl>
    </Fragment>
  ));
};

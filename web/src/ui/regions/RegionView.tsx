import { Section } from "../Section";
import { TechnicalDetails } from "../TechnicalDetails";
import { useId } from "react";
import type { Region } from "@contracts/client";
import { usePresentation } from "../../presentation/context";
import { renderCatalogKey } from "../../presentation/messages";
import { TaskControls } from "../TaskControls";
import type { RegionInteraction } from "./interaction";
import { RegionBody } from "./RegionBody";
import {} from "./region.css";
const RegionActions = ({
  region,
  onAction,
  actionsDisabled,
}: Pick<RegionInteraction, "onAction" | "actionsDisabled"> & { region: Region }) => (
  <TaskControls
    disabled={actionsDisabled ?? false}
    actions={region.actions ?? []}
    prominent={region.role === "RECOMMENDATION"}
    {...(onAction === undefined
      ? {}
      : {
          onAction: (action, originId) => {
            onAction(action, undefined, originId);
          },
        })}
    compact
  />
);
/** A page can show the details of two documents, whose entries differ. */
const detailsSubject = ({ role, content }: Region) =>
  content.kind === "ENTRIES"
    ? [role, ...content.entries.map((entry) => entry.key)].join(" ")
    : role;
export const RegionView = ({
  region,
  timeZone = "UTC",
  headerActions,
  embedded = false,
  copyReferences = false,
  ...interaction
}: RegionInteraction & {
  region: Region;
  timeZone?: string;
  embedded?: boolean;
  copyReferences?: boolean;
}) => {
  const p = usePresentation();
  const heading = useId();
  const body = (
    <RegionBody
      region={region}
      timeZone={timeZone}
      copyReferences={copyReferences}
      {...interaction}
    />
  );
  const actions = (
    <>
      {headerActions}
      <RegionActions region={region} {...interaction} />
    </>
  );
  if (region.role === "DETAILS") {
    return (
      <TechnicalDetails subject={detailsSubject(region)} className="screen-details">
        {body}
        {actions}
      </TechnicalDetails>
    );
  }
  if (region.content.kind === "STAGES" && embedded && region.titleId !== undefined) {
    return (
      <section className="screen-region" data-region={region.role} aria-labelledby={heading}>
        <h2 className="sr-only" id={heading}>
          {renderCatalogKey(p, region.titleId)}
        </h2>
        {body}
        {actions}
      </section>
    );
  }
  if (region.titleId === undefined) {
    return (
      <section className="screen-region" data-region={region.role}>
        {body}
        {actions}
      </section>
    );
  }
  return (
    <Section
      id={heading}
      title={renderCatalogKey(p, region.titleId)}
      count={region.count}
      data-region={region.role}
      role={embedded || region.role === "FACTS" ? "group" : undefined}
      actions={actions}
    >
      {body}
    </Section>
  );
};

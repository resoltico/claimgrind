import type { Link, RegionRow, Affordance } from "@contracts/client";
import type { ReactNode } from "react";

export type RowLink = {
  href: string;
  follow: () => void;
  kind?: "ACTOR" | "REFERENCE";
  column?: string;
  label?: string;
  id?: string;
};
export type LinkNavigation = (link: Link) => Pick<RowLink, "id" | "follow"> | undefined;
export type ActionPresentation = (action: Affordance) => { label?: string; id?: string };
export type RegionInteraction = {
  actionPresentation?: ActionPresentation;
  linkNavigation?: LinkNavigation;
  actionsDisabled?: boolean;
  onAction?: (action: Affordance, row?: RegionRow, originId?: string, implicit?: boolean) => void;
  sectionLink?: RowLink;
  countLink?: RowLink;
  labelledBy?: string;
  headerActions?: ReactNode;
  renderControls?: (row: RegionRow, showDetails: () => void) => ReactNode;
  renderSupplement?: (row: RegionRow) => ReactNode;
  showTableSections?: boolean;
  /** The caller's own status region, on the page before the answer, announces the notices. */
  isAnnounced?: boolean;
};

import type { Region, Screen } from "@contracts/client";

const isTechnical = ({ role }: Region) => role === "DETAILS";
/** A receipt's own technical details, which the page shows in the place of the operation's ID. */
export const technicalRegions = (view: Screen | undefined | null): ReadonlyArray<Region> =>
  view?.regions.filter(isTechnical) ?? [];
export const withoutTechnicalRegions = (view: Screen): Screen => ({
  ...view,
  regions: view.regions.filter((region) => !isTechnical(region)),
});

import type { Link } from "@contracts/client";
import { apiEndpoints } from "../api/service";
import type { MessageKey } from "../presentation/types";
import type { Route } from "./routes";

type Screen = Readonly<{
  /** The screen whose read opens the part of the workspace that this one belongs to. */
  area: "cases" | "people" | "recovery" | "peopleHistory" | "disclosureTrail" | "settings";
  /** The read it shows, by which Core says why someone may not have it. Null if it shows none. */
  endpoint: Link["endpoint"] | null;
  title: MessageKey;
}>;

export const screens = {
  cases: { area: "cases", endpoint: apiEndpoints.caseList, title: "label.cases" },
  caseReport: { area: "cases", endpoint: apiEndpoints.caseSummary, title: "ui.caseReport" },
  home: { area: "cases", endpoint: apiEndpoints.caseList, title: "label.cases" },
  reminders: { area: "cases", endpoint: apiEndpoints.reminderList, title: "label.reminders" },
  settings: { area: "settings", endpoint: null, title: "ui.settings" },
  newCase: { area: "cases", endpoint: apiEndpoints.caseList, title: "label.cases" },
  case: { area: "cases", endpoint: apiEndpoints.caseGet, title: "label.caseDetail" },
  caseAct: { area: "cases", endpoint: apiEndpoints.caseGet, title: "label.caseDetail" },
  recovery: { area: "recovery", endpoint: null, title: "ui.recovery" },
  people: { area: "people", endpoint: apiEndpoints.peopleList, title: "view.PEOPLE.label" },
  peopleHistory: {
    area: "peopleHistory",
    endpoint: apiEndpoints.peopleHistory,
    title: "endpoint.people.history.label",
  },
  disclosureTrail: {
    area: "disclosureTrail",
    endpoint: apiEndpoints.disclosureTrail,
    title: "endpoint.disclosure.trail.label",
  },
  missing: { area: "cases", endpoint: null, title: "ui.pageNotFound" },
} as const satisfies Record<Route["screen"], Screen>;

/** Whether Core offers the part of the workspace that a screen belongs to. */
export const offersScreen = (
  screen: Route["screen"],
  views: ReadonlyArray<Link["endpoint"]>,
): boolean => {
  const { endpoint } = screens[screens[screen].area];
  return endpoint === null || views.includes(endpoint);
};

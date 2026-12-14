import type { HumanDocument, RegionTimelineEntry } from "@contracts/client";
import { workBasis } from "./inputs";

export const openedTimelineEntry: RegionTimelineEntry = {
  key: "1/0",
  when: "2026-11-02T12:00:00.000000Z",
  who: {
    kind: "ACTOR",
    value: {
      actorId: "10000000-0000-4000-8000-000000000001",
      displayName: { kind: "NAMED", value: "Timeline recorder" },
      principalKind: "HUMAN",
      availability: "AVAILABLE",
    },
  },
  summary: { messageId: "task.case.open.activity", arguments: [] },
  highlights: [],
  details: [],
};

/** Packages already-authored presentation entries, without projecting saved event facts. */
export const timelineDocument = (
  entries: ReadonlyArray<RegionTimelineEntry> = [],
  nextCursor: string | null = null,
  disclosure: HumanDocument["disclosure"] = "FULL",
): HumanDocument => ({
  screen: { regions: [{ role: "ACTIVITY", content: { kind: "TIMELINE", entries } }] },
  subject: { kind: "LIST" },
  actions: [],
  links: [],
  history: null,
  nextCursor,
  basis: { kind: "SNAPSHOT", observation: workBasis },
  disclosure,
});

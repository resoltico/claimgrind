import type { HumanResponseByEndpoint } from "@contracts/client";
import type { apiEndpoints } from "./service";

/** One page of a case's history, or null where the reply holds none that may be shown. */
export const timelinePage = (reply: HumanResponseByEndpoint[typeof apiEndpoints.caseTimeline]) => {
  if (reply.outcome.kind !== "SUCCEEDED") {
    return null;
  }
  const doc = reply.outcome.document;
  if (
    doc.basis.kind !== "SNAPSHOT" ||
    (doc.disclosure !== "FULL" && doc.disclosure !== "SUMMARY" && doc.disclosure !== "ERASED")
  ) {
    return null;
  }
  return {
    items: doc.screen.regions.flatMap((region) =>
      region.content.kind === "TIMELINE" ? region.content.entries : [],
    ),
    screen: doc.screen,
    nextCursor: doc.nextCursor,
    basis: doc.basis.observation,
    disclosure: doc.disclosure,
    attachmentDisclosure: doc.attachmentObservation,
  };
};
export type TimelinePage = NonNullable<ReturnType<typeof timelinePage>>;

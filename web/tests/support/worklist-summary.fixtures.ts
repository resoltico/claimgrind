import type { ExactCaseReference } from "@contracts/client";
import { workBasis } from "./inputs";
import { mockEndpoint } from "./endpoint-mocks";
import { wireReply } from "./reply.fixtures";

/** An independent summary response accompanies list-only flow fixtures; SummaryBand tests exercise its transport. */
export const stubWorklistSummary = () =>
  mockEndpoint("case.summary").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: wireReply("case.summary"),
  });

export const caseListData = (exactReference: ExactCaseReference | null) =>
  ({
    kind: "outcome",
    status: 200,
    value: {
      representation: "DATA",
      outcome: {
        kind: "SUCCEEDED",
        data: {
          items: [],
          nextCursor: null,
          listChanged: false,
          offers: [],
          basis: workBasis,
          exactReference,
          wrongReferenceCheckDigits: false,
          authorizedScopeEmpty: exactReference === null,
          order: "RECENT",
          viewCounts: [],
        },
      },
    },
  }) as const;

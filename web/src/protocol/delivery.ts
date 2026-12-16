import {
  hostFailureConsequences,
  replyConsequences,
  transportFailureConsequences,
} from "@contracts/client";
import type { ApiResult } from "./types";

export const hostFailureConsequence = (phase: keyof typeof hostFailureConsequences | null) =>
  hostFailureConsequences[phase ?? "unknown"];

export const changeConsequence = <
  T extends { readonly outcome: { readonly kind: keyof typeof replyConsequences } },
>(
  result: ApiResult<T>,
) => {
  switch (result.kind) {
    case "deliveryFailure":
      if (result.dispatched === undefined) {
        return transportFailureConsequences.unknown;
      }
      return result.dispatched
        ? transportFailureConsequences.dispatched
        : transportFailureConsequences.notDispatched;
    case "hostFailure":
      return hostFailureConsequence(result.failure.phase);
    case "outcome":
      return replyConsequences[result.value.outcome.kind];
  }
};

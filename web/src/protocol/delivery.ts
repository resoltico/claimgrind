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

/**
 * What is known about a change. It holds whatever comes of the session, and whichever refusal the
 * page learns of first.
 *
 * - SENT: it is on its way, perhaps again, so the server may record it.
 * - RECORDED: the server recorded it.
 * - NOT_RECORDED: the server did not record it and no longer can.
 */
export type ChangeFate = "SENT" | "RECORDED" | "NOT_RECORDED";
/**
 * What a reply says about the change itself, if anything. A refusal of the first sending keeps the
 * change from being recorded; one of a later sending says nothing about those before it.
 */
export const changeFate = (
  reply: Parameters<typeof changeConsequence>[0],
  sending?: "first" | "repeated",
): Exclude<ChangeFate, "SENT"> | null => {
  const { settlement, keepFreshRecovery } = changeConsequence(reply);
  if (settlement === "RECORDED" || settlement === "NOT_RECORDED") {
    return settlement;
  }
  return sending === "first" && !keepFreshRecovery ? "NOT_RECORDED" : null;
};

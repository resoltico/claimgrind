import type { HumanAdvice } from "@contracts/client";
import { describe, expect, it } from "vitest";
import { accessNotice, openNotice } from "../../../src/api/outcomes";
import { readerNotice } from "../../../src/api/service";
import type { ApiResult, EndpointOutcome } from "../../../src/protocol/types";

const refused = (advice: HumanAdvice): ApiResult<EndpointOutcome> => ({
  kind: "outcome",
  status: 200,
  value: {
    representation: "HUMAN",
    outcome: { kind: "REJECTED", rejection: { kind: "REFUSED", advice } },
  },
});
const advice = (
  messageId: string,
  values: HumanAdvice["message"]["arguments"],
  action: HumanAdvice["action"] = "ASK_FOR_ACCESS",
): HumanAdvice => ({ message: { messageId, arguments: values }, action });
const fact = { key: "party", value: { kind: "TEXT", value: "Synthetic Person" } } as const;
const roles = {
  key: "required",
  value: { kind: "CODES", vocabulary: "role", tokens: ["OWNER"] },
} as const;

describe("a server message for state that no display lease covers", () => {
  it.each(["diagnostic.FUTURE_MESSAGE", "diagnostic.NOT_OFFERED", "diagnostic.INVALID_CURSOR"])(
    "never carries the arguments of %s, which nobody checked",
    (messageId) => {
      const value = advice(messageId, [fact]);
      expect(openNotice({ kind: "human", advice: value })).toBeNull();
      const read = readerNotice("case.get", refused(value));
      const access = accessNotice({ kind: "human", advice: value });
      expect(read).toEqual({ kind: "local", reason: "incomplete" });
      expect(access).toEqual({ kind: "local", reason: "resourceUnavailable" });
      expect(JSON.stringify([read, access])).not.toContain("Synthetic Person");
    },
  );

  it("never carries messages about inputs", () => {
    const message = { messageId: "diagnostic.TEXT_REQUIRED", arguments: [] };
    const issues = [{ input: "field:policyNumber", row: null, message }] as const;
    expect(openNotice({ kind: "humanIssues", issues })).toBeNull();
  });

  it.each([
    advice("diagnostic.NOT_AUTHORIZED", [roles]),
    advice("diagnostic.TRAVERSAL_CHANGED", [], "READ_CURRENT"),
  ])("keeps the reason of a refused read: $message.messageId", (value) => {
    expect(readerNotice("case.get", refused(value))).toMatchObject({
      kind: "human",
      advice: value,
    });
  });

  it("explains refused access only with advice to ask for access", () => {
    const value = advice("diagnostic.ACTOR_ALREADY_REGISTERED", [], "REVIEW_LATEST");
    expect(accessNotice({ kind: "human", advice: value })).toEqual({
      kind: "local",
      reason: "resourceUnavailable",
    });
  });
});

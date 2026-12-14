import { withReviewContext } from "./review-context.fixtures";
import { operationAffordance, reviewSeeds } from "./affordances.fixtures";
import type { HumanReview } from "@contracts/client";
import { workBasis } from "./inputs";
import { vi } from "vitest";
import { service, type ApiResult, type ServiceResponse } from "../../src/api/service";
import { taskForCommand } from "../../src/protocol/taskCatalog";

type PeopleInput = Extract<
  Parameters<typeof service.preview>[0]["input"],
  { binding: { kind: "PEOPLE" } }
>;
const basis = { kind: "SNAPSHOT", observation: workBasis } as const;
/** Interaction fixtures borrow only declared binding metadata; independent policy and rendering oracles live in their focused tests. */
export const peopleReview = (input: PeopleInput): HumanReview => {
  const task = taskForCommand(input);
  let confirmation: Extract<
    HumanReview["document"]["subject"],
    { kind: "REVIEW" }
  >["confirmation"] = {
    kind: "ACKNOWLEDGEMENT",
  };
  if (
    input.task === "people.admit" &&
    typeof input.inputs["input:principal.subject"] === "string"
  ) {
    confirmation = { kind: "PRINCIPAL", confirmationText: input.inputs["input:principal.subject"] };
  } else if (task.consequence === "IRREVERSIBLE") {
    confirmation = { kind: "OPERATION", operationId: input.operationId };
  }
  return {
    document: {
      screen: { regions: [] },
      subject: {
        kind: "REVIEW",
        confirmation,
        consequence: task.consequence,
      },
      actions: [operationAffordance(input.task, input.binding, reviewSeeds(input.inputs), [])],
      links: [],
      history: null,
      nextCursor: null,
      basis,
      disclosure: "CURRENT",
    },
    presentation: { changes: [] },
  };
};
export const peoplePreview = () =>
  vi.spyOn(service, "preview").mockImplementation((prepared) => {
    if (prepared.input.binding.kind !== "PEOPLE") {
      throw new Error("People preview fixture required");
    }
    return Promise.resolve({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        operationId: prepared.input.operationId,
        outcome: {
          kind: "REVIEWED",
          review: withReviewContext(peopleReview(prepared.input as PeopleInput)),
        },
      },
    });
  });
export const peopleAcceptance = (
  prepared: Parameters<typeof service.execute>[0],
): ApiResult<ServiceResponse<"operation.execute">> => {
  const { input } = prepared;
  if (input.binding.kind !== "PEOPLE") {
    throw new Error("People fixture required.");
  }
  return {
    kind: "outcome",
    status: 200,
    value: {
      representation: "HUMAN",
      operationId: input.operationId,
      outcome: {
        kind: "ACCEPTED",
        document: {
          screen: { regions: [] },
          subject: { kind: "RECEIPT", operationId: "10000000-0000-7000-8000-000000000001" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis,
          disclosure: "CURRENT",
        },
      },
    },
  };
};

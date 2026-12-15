import { changeConsequence } from "../../src/protocol/delivery";
import { prepareRequest } from "../../src/protocol/preparedRequest";
import { beforeEach, expect, it, vi } from "vitest";
import { service } from "../../src/api/service";
import { operationId } from "../support/service-ui.fixtures";
const overloaded = (executionPhase: string | null) =>
  new Response(
    JSON.stringify({
      hostFailure: {
        code: "RATE_LIMITED",
        phase: executionPhase,
      },
    }),
    {
      status: 429,
      headers: {
        "content-type": "application/json",
        "retry-after": "0",
      },
    },
  );
beforeEach(() => vi.stubGlobal("fetch", vi.fn()));
it("classifies verified overload as not started and refuses the old ambiguous busy body", async () => {
  const fetch = vi.mocked(globalThis.fetch);
  const draft = {
    operationId,
    task: "case.close",
    binding: {
      kind: "CASE",
      target: { kind: "REFERENCE", caseReference: "SYNTHETIC" },
      expectedRevision: 1,
    },
    inputs: { "field:outcome": "OTHER" },
  } as const;
  fetch.mockResolvedValueOnce(overloaded("NOT_STARTED"));
  fetch.mockResolvedValueOnce(overloaded("NOT_STARTED"));
  const refused = await service.execute(
    prepareRequest("operation.execute", draft),
    "token",
    "90000000-0000-4000-8000-000000000001",
  );
  expect(refused).toMatchObject({
    kind: "hostFailure",
    status: 429,
  });
  expect(changeConsequence(refused).mayHaveRecorded).toBe(false);
  expect(fetch).toHaveBeenCalledTimes(2);
  expect(fetch.mock.calls[0]?.[1]?.body).toBe(fetch.mock.calls[1]?.[1]?.body);
  fetch.mockResolvedValueOnce(overloaded(null));
  const invalid = await service.execute(
    prepareRequest("operation.execute", draft),
    "token",
    "90000000-0000-4000-8000-000000000001",
  );
  expect(invalid.kind).toBe("deliveryFailure");
  expect(changeConsequence(invalid).mayHaveRecorded).toBe(true);
  expect(fetch).toHaveBeenCalledTimes(3);
});

import { caseReference as fixtureReference } from "../support/service-foundation.fixtures";
import { operationAffordance } from "../support/affordances.fixtures";

import { beforeEach, describe, it, expect, vi } from "vitest";
import { requestEndpoint } from "../../src/api/service";
import { initialOperationValues, assembleOperation } from "../../src/operation/operationForm";
import { operationEntry } from "../../src/protocol/operationCatalog";
import { endpoints, consumerContractIdentity } from "@contracts/client";
import { wireResponse } from "../support/reply.fixtures";
describe("core act metadata", () => {
  it("keeps optional facts unselected and assembles the selected semantic task with its binding", () => {
    const values = initialOperationValues(
      operationAffordance("case.amendRegistration", {
        kind: "CASE",
        target: { kind: "REFERENCE", caseReference: "CC-55KW-SSJ4-8HMS-G1BH-73" },
        expectedRevision: 0,
      }),
    );
    expect(values["field:policyNumber"]).toBeUndefined();
    const close = initialOperationValues(
      operationAffordance("case.close", {
        kind: "CASE",
        target: { kind: "REFERENCE", caseReference: "CC-55KW-SSJ4-8HMS-G1BH-73" },
        expectedRevision: 0,
      }),
    );
    expect(close).not.toHaveProperty("field:outcome");
    expect(
      assembleOperation(
        operationEntry({ subject: "CASE", kind: "case.close" }),
        { ...close, "field:outcome": "OTHER" },
        {
          kind: "CASE",
          target: { kind: "REFERENCE", caseReference: fixtureReference },
          expectedRevision: 1,
        },
        "10000000-0000-4000-8000-000000000001",
      ).command,
    ).toEqual({
      operationId: "10000000-0000-4000-8000-000000000001",
      task: "case.close",
      binding: {
        kind: "CASE",
        target: { kind: "REFERENCE", caseReference: fixtureReference },
        expectedRevision: 1,
      },
      inputs: { "field:outcome": "OTHER" },
    });
  });
});
describe("catalogue-bound requests", () => {
  beforeEach(() => vi.stubGlobal("fetch", vi.fn()));
  it("sends the handshake and exact root endpoint path", async () => {
    vi.mocked(fetch).mockResolvedValue(wireResponse("case.list"));
    await requestEndpoint("case.list", "csrf", { limit: 50 });
    expect(vi.mocked(fetch).mock.calls[0]?.[0]).toBe(
      endpoints.find((e) => e.id === "case.list")!.path,
    );
    expect(vi.mocked(fetch).mock.calls[0]?.[1]?.headers).toMatchObject({
      "ClaimGrind-Contract": consumerContractIdentity,
      "X-ClaimGrind-Antiforgery": "csrf",
    });
  });
  it("rejects a non-JSON media type", async () => {
    const valid: unknown = await wireResponse("case.list").json();
    vi.mocked(fetch).mockResolvedValueOnce(
      new Response(JSON.stringify(valid), {
        headers: { "content-type": "application/jsonp" },
      }),
    );
    expect((await requestEndpoint("case.list", "csrf", { limit: 50 })).kind).toBe(
      "deliveryFailure",
    );
  });
});

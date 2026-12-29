import { EndpointCache } from "../../../src/hooks/endpointCache";
import { afterEach, expect, it, vi } from "vitest";
import { createOwnSends } from "../../../src/recovery/ownSends";
import { runOperationEffect } from "../../../src/operation/operationEffects";
import type { RecoveryRecord } from "../../../src/protocol/recoveryJournal";
import { prepareRequest } from "../../../src/protocol/preparedRequest";

const scope = {
  serviceOrigin: "https://claimgrind.example",
  installationId: "00000000-0000-4000-8000-000000000002",
  actorId: "00000000-0000-4000-8000-000000000003",
};
const operationId = "10000000-0000-7000-8000-000000000001";
const attemptId = "00000000-0000-4000-8000-000000000004";
const caseId = "00000000-0000-4000-8000-000000000005";
const headers = { "ClaimGrind-Installation": scope.installationId };

const unwitnessed = () =>
  Response.json(
    { representation: "HUMAN", operationId, outcome: { kind: "COMMITTED_UNANCHORED" } },
    { status: 202, headers: { ...headers, "Retry-After": "1" } },
  );
const witnessUnavailable = () =>
  Response.json(
    { hostFailure: { code: "WITNESS_UNAVAILABLE", phase: "NOT_STARTED" } },
    { status: 503, headers },
  );

afterEach(() => {
  vi.unstubAllGlobals();
});

it.each([
  { second: "still unwitnessed", reply: unwitnessed },
  { second: "refused before writing", reply: witnessUnavailable },
] as const)(
  "sends an unwitnessed change once more and keeps it unconfirmed when the resend is $second",
  async ({ reply }) => {
    const fetch = vi
      .fn<typeof globalThis.fetch>()
      .mockResolvedValueOnce(unwitnessed())
      .mockResolvedValueOnce(reply());
    vi.stubGlobal("fetch", fetch);
    const put = vi.fn().mockResolvedValue("inserted");
    const remove = vi.fn().mockResolvedValue(undefined);
    const attempts = new Map<string, RecoveryRecord>();

    const { answer: decision } = await runOperationEffect(
      {
        kind: "EXECUTE",
        sentBefore: false,
        identity: {
          owner: { ...scope, sessionEpoch: 0 },
          id: attemptId,
          credential: "test",
          contextGeneration: 0,
          target: "case",
        },
        source: {
          prepared: prepareRequest("operation.execute", {
            operationId,
            task: "case.close",
            binding: { kind: "CASE", target: { kind: "ID", caseId }, expectedRevision: 1 },
            inputs: { "field:outcome": "OTHER" },
          }),
          submittedRows: {},
        },
      },
      {
        scope,
        journal: { list: () => Promise.resolve([]), put, remove },
        attempts,
        reads: new Map(),
        asking: () => new EndpointCache().asking(),
        approving: () => undefined,
        transfers: new Map([[attemptId, new AbortController()]]),
        current: () => true,
        handoff: vi.fn(),
        beginSend: createOwnSends().begin,
        upload: undefined,
      },
    );
    expect(fetch).toHaveBeenCalledTimes(2);
    expect(fetch.mock.calls[1]![1]?.body).toEqual(fetch.mock.calls[0]![1]?.body);
    expect(remove).not.toHaveBeenCalled();
    expect(attempts.get(operationId)).toMatchObject({ operationId, attemptId });
    expect(decision).toMatchObject({
      type: "REFUSE",
      uncertain: true,
      notice: { kind: "local", reason: "committedUnanchored" },
    });
  },
);

import { EndpointCache } from "../../../src/hooks/endpointCache";
import { afterEach, expect, it, vi } from "vitest";
import { attachmentTransport } from "@contracts/client";
import { createOwnSends } from "../../../src/recovery/ownSends";
import { runOperationEffect } from "../../../src/operation/operationEffects";
import type { RecoveryRecord } from "../../../src/protocol/recoveryJournal";
import { prepareRequest } from "../../../src/protocol/preparedRequest";
import { NoticeView } from "../../../src/presentation/Message";
import { requestAddress } from "../../support/transport-response.fixtures";
import { render, screen } from "../../support/presentation-test-support";

const scope = {
  serviceOrigin: "https://claimgrind.example",
  installationId: "00000000-0000-4000-8000-000000000002",
  actorId: "00000000-0000-4000-8000-000000000003",
};
const operationId = "10000000-0000-7000-8000-000000000001";
const attemptId = "00000000-0000-4000-8000-000000000004";
const caseId = "00000000-0000-4000-8000-000000000005";

afterEach(() => {
  vi.unstubAllGlobals();
});

it.each([
  {
    transport: "attachment",
    reason: "outcomeCheckRequired",
    guidance: /look up the operation/iu,
  },
  {
    transport: "structured change",
    reason: "outcomeUnknown",
    guidance: /send it again/iu,
  },
] as const)(
  "keeps the journal and offers the appropriate next step for an admitted unknown $transport reply",
  async ({ transport, reason, guidance }) => {
    const upload = transport === "attachment";
    const fetch = vi
      .fn<typeof globalThis.fetch>()
      .mockImplementation(() =>
        Promise.resolve(
          Response.json(
            { representation: "HUMAN", operationId, outcome: { kind: "OUTCOME_UNKNOWN" } },
            { headers: { "ClaimGrind-Installation": scope.installationId } },
          ),
        ),
      );
    vi.stubGlobal("fetch", fetch);
    const put = vi.fn().mockResolvedValue("inserted");
    const remove = vi.fn().mockResolvedValue(undefined);
    const handoff = vi.fn();
    const attempts = new Map<string, RecoveryRecord>();
    const target = { kind: "ID", caseId } as const;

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
          prepared: prepareRequest(
            "operation.execute",
            upload
              ? {
                  operationId,
                  task: "attachment.add",
                  binding: { kind: "ATTACHMENT", target },
                  inputs: {
                    "input:attachmentName": "audit.txt",
                    "input:attachmentLength": "1",
                    "input:attachmentDigest": "0".repeat(64),
                  },
                }
              : {
                  operationId,
                  task: "case.close",
                  binding: { kind: "CASE", target, expectedRevision: 1 },
                  inputs: { "field:outcome": "OTHER" },
                },
          ),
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
        handoff,
        beginSend: createOwnSends().begin,
        upload: upload ? new File(["a"], "audit.txt") : undefined,
      },
    );
    expect(requestAddress(fetch.mock.calls[0]![0])).toContain(
      upload ? attachmentTransport.uploadPath : "/api/operation.execute",
    );
    expect(fetch).toHaveBeenCalledTimes(1);
    expect(handoff).toHaveBeenCalledTimes(1);
    expect(attempts.get(operationId)).toMatchObject({ operationId, attemptId });
    expect(put).toHaveBeenCalledExactlyOnceWith(attempts.get(operationId));
    expect(remove).not.toHaveBeenCalled();
    expect(decision).toMatchObject({ type: "REFUSE", uncertain: true, recoveryOnly: upload });
    if (decision.type !== "REFUSE") {
      throw new Error("Expected an unresolved change.");
    }
    expect(decision.notice).toEqual({ kind: "local", reason });
    render(<NoticeView value={decision.notice} />);
    expect(screen.getByText(guidance)).toBeVisible();
    if (upload) {
      expect(screen.queryByText(/send it again/iu)).not.toBeInTheDocument();
    }
  },
);

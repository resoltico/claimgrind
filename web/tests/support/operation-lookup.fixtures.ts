import type { ApiResult, ServiceResponse } from "../../src/api/service";

export const absentLookup = (operationId: string) =>
  ({
    kind: "outcome",
    status: 200,
    value: {
      representation: "HUMAN",
      operationId,
      outcome: {
        kind: "NOT_ACCEPTED",
        document: {
          screen: { regions: [] },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: { kind: "UNAVAILABLE" },
          disclosure: "NONE",
        },
      },
    },
  }) as const satisfies ApiResult<ServiceResponse<"operation.get">>;

export const pendingLookup = (operationId: string, finalAt = "2026-11-07T10:10:00.000000Z") =>
  ({
    kind: "outcome",
    status: 200,
    value: {
      representation: "HUMAN",
      operationId,
      outcome: {
        kind: "PENDING",
        finalAt,
        document: {
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: { kind: "UNAVAILABLE" },
          disclosure: "NONE",
          screen: {
            regions: [
              {
                role: "NOTICE",
                content: {
                  kind: "NOTICE",
                  notices: [
                    {
                      messageId: "label.operationPending",
                      tone: "INFO",
                      reason: { kind: "INSTANT", value: finalAt },
                    },
                  ],
                },
              },
            ],
          },
        },
      },
    },
  }) as const satisfies ApiResult<ServiceResponse<"operation.get">>;

export const refusedLookup = (operationId: string) =>
  ({
    kind: "outcome",
    status: 200,
    value: {
      representation: "HUMAN",
      operationId,
      outcome: {
        kind: "REJECTED",
        rejection: {
          kind: "REFUSED",
          advice: {
            message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
            action: "ASK_FOR_ACCESS",
          },
        },
      },
    },
  }) as const satisfies ApiResult<ServiceResponse<"operation.get">>;

const receiptOf = (operationId: string) => ({
  ...pendingLookup(operationId).value.outcome.document,
  subject: { kind: "RECEIPT", operationId } as const,
  basis: {
    kind: "SNAPSHOT",
    observation: {
      observedAt: "2026-11-07T10:00:00.000000Z",
      businessDate: "2026-11-07",
      timeZone: "Etc/UTC",
    },
  } as const,
  disclosure: "CURRENT" as const,
});

export const recordedLookup = (
  operationId: string,
): ApiResult<ServiceResponse<"operation.get">> => ({
  kind: "outcome",
  status: 200,
  value: {
    representation: "HUMAN",
    operationId,
    outcome: { kind: "ACCEPTED", byRequester: true, document: receiptOf(operationId) },
  },
});

export const acceptedReply = (
  operationId: string,
): ApiResult<ServiceResponse<"operation.execute">> => ({
  kind: "outcome",
  status: 200,
  value: {
    representation: "HUMAN",
    operationId,
    outcome: { kind: "ACCEPTED", document: receiptOf(operationId) },
  },
});

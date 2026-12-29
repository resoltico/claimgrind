import type { OperationSubmission } from "@contracts/client";
import { expect } from "vitest";
import { operationTask } from "../../src/protocol/taskCatalog";

/** What was sent is what was reviewed. A request that a person approved has an ID of its own. */
export const expectReviewedRequest = (sent: string, reviewed: string): void => {
  const { operationId, ...content } = JSON.parse(sent) as OperationSubmission;
  const { operationId: before, ...confirmed } = JSON.parse(reviewed) as OperationSubmission;
  if (operationTask(content.task).requiresApproval) {
    expect(content).toEqual(confirmed);
    expect(operationId).not.toBe(before);
  } else {
    expect(sent).toBe(reviewed);
  }
};

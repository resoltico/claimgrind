import {
  endpoints,
  type ApprovalRequest,
  type OperationSubmission,
  type RequestByEndpoint,
  type ResponseFor,
} from "@contracts/client";
import { expect, type Page } from "@playwright/test";
import { operationId } from "../src/operation/operationId";
import { operationTask } from "../src/protocol/taskCatalog";
import {
  browserRequest,
  fillOidcCredentials,
  sessionToken,
  syntheticCredentials,
} from "./session-helpers";

/** Signs the person of `username`, or the owner, in at the provider for one approval. */
export const signInToApprove = async (provider: Page, username?: string): Promise<void> => {
  await provider.locator('input[name="password"]').waitFor();
  await fillOidcCredentials(provider, await syntheticCredentials(username));
  await provider.locator('input[type="submit"], button[type="submit"]').first().click();
};

/** Does what makes the workspace ask for an approval, gives it, and waits for its window to close. */
export const approveInWindow = async (
  page: Page,
  ask: () => Promise<unknown>,
  username?: string,
): Promise<void> => {
  const opening = page.waitForEvent("popup");
  // What asks may also wait for the answer to the request.
  const asking = ask();
  const window = await opening;
  const closed = window.waitForEvent("close");
  await signInToApprove(window, username);
  await closed;
  await asking;
};

/** A request without its ID: an approval gives the reviewed request a new one. */
export const reviewedContent = (bytes: string | null): unknown => {
  const { operationId: id, ...content } = JSON.parse(bytes ?? "") as OperationSubmission;
  expect(id).not.toBe("");
  return content;
};

const approve = async (
  page: Page,
  request: ApprovalRequest,
  { id, username }: Readonly<{ id: string; username?: string | undefined }>,
): Promise<void> => {
  const endpoint = endpoints.find((entry) => entry.id === "approval.start")!;
  const reply = await browserRequest(page, endpoint.path, {
    method: endpoint.method,
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": await sessionToken(page),
    },
    body: JSON.stringify({ request }),
  });
  if (reply.status !== 200) {
    throw new Error(`E2E_APPROVAL_START_HTTP_${reply.status}`);
  }
  const { outcome } = reply.payload as ResponseFor<"approval.start", "DATA">;
  if (outcome.kind !== "SUCCEEDED") {
    throw new Error(`E2E_APPROVAL_START_${outcome.kind}`);
  }
  const provider = await page.context().newPage();
  const { origin } = new URL(page.url());
  await provider.goto(outcome.data.location);
  // The page that the sign-in ends on closes its window where the browser lets it.
  const ended = Promise.race([
    provider.waitForEvent("close"),
    provider.waitForURL(`${origin}/approval-ended.html#${id}`),
  ]);
  await signInToApprove(provider, username);
  await ended;
  await provider.close();
};

/** Approves a request that a test sends itself, if the request needs it. */
export const approveRequest = async (
  page: Page,
  request: RequestByEndpoint["operation.execute"],
  username?: string,
): Promise<void> => {
  if (operationTask(request.task).requiresApproval) {
    await approve(
      page,
      { kind: "CHANGE", submission: request },
      { id: request.operationId, username },
    );
  }
};

/** Approves one read of the trail that a test sends itself, and returns the approval's ID. */
export const approveTrailRead = async (
  page: Page,
  request: RequestByEndpoint["disclosure.trail"],
): Promise<string> => {
  const approvalId = operationId();
  await approve(page, { kind: "DISCLOSURE_TRAIL", approvalId, request }, { id: approvalId });
  return approvalId;
};

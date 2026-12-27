import {
  type ResponseFor,
  type RequestByEndpoint,
  endpoints,
  matchesApplicationReplyStatus,
} from "@contracts/client";
import { randomUUID } from "node:crypto";
import { readFile } from "node:fs/promises";
import { operationId } from "../src/operation/operationId";
import { type Page } from "@playwright/test";
import { approveRequest } from "./approvals";
import { browserRequest, progress, sessionToken, installationId } from "./session-helpers";
type Principals = Readonly<{
  issuer: string;
  ownerSubject: string;
  stewardSubject: string;
  replacementSubject: string;
  serviceClientId: string;
}>;
const validPrincipals = (value: Record<string, unknown>): value is Principals => {
  const { issuer, ownerSubject, stewardSubject, replacementSubject, serviceClientId } = value;
  return (
    typeof issuer === "string" &&
    issuer.startsWith("https://") &&
    typeof ownerSubject === "string" &&
    ownerSubject.length > 0 &&
    typeof stewardSubject === "string" &&
    stewardSubject.length > 0 &&
    typeof replacementSubject === "string" &&
    replacementSubject.length > 0 &&
    typeof serviceClientId === "string" &&
    serviceClientId.length > 0 &&
    ownerSubject !== stewardSubject
  );
};
export const syntheticPrincipals = async (): Promise<Principals> => {
  const file = process.env["CLAIMGRIND_WEB_E2E_PRINCIPALS_FILE"];
  if (file === undefined) {
    throw new Error("Synthetic principal inventory is missing.");
  }
  const source: unknown = JSON.parse(await readFile(file, "utf8"));
  if (typeof source !== "object" || source === null) {
    throw new Error("Synthetic principal inventory is invalid.");
  }
  if (!validPrincipals(source as Record<string, unknown>)) {
    throw new Error("Synthetic principal inventory is invalid.");
  }
  return source as Principals;
};
export const applyPeople = async (
  page: Page,
  body: RequestByEndpoint["operation.execute"],
  username?: string,
) => {
  const endpoint = endpoints.find((entry) => entry.id === "operation.execute");
  if (endpoint === undefined) {
    throw new Error("Synthetic people endpoint is missing.");
  }
  const bytes = JSON.stringify(body);
  await approveRequest(page, body, username);
  for (let attempt = 0; attempt < 3; attempt += 1) {
    const antiforgery = await sessionToken(page);
    const reply = await browserRequest(page, endpoint.path, {
      method: endpoint.method,
      headers: {
        "Content-Type": "application/json",
        "X-ClaimGrind-Antiforgery": antiforgery,
        "ClaimGrind-Installation": await installationId(page, antiforgery),
      },
      body: bytes,
    });
    const operationExecuteReply = reply.payload as ResponseFor<"operation.execute", "DATA">;
    if (
      !matchesApplicationReplyStatus(reply.payload, reply.status) ||
      operationExecuteReply.representation !== "DATA"
    ) {
      throw new Error("Synthetic people response is invalid.");
    }
    const { outcome } = operationExecuteReply;
    await progress(`people-execute-${outcome.kind.toLowerCase()}`);
    if (outcome.kind === "ACCEPTED" || outcome.kind === "ALREADY_ACCEPTED") {
      return;
    }
    if (outcome.kind === "RECEIPT_UNAVAILABLE") {
      throw new Error("Synthetic people operation receipt unavailable; recover by operation ID.");
    }
    if (outcome.kind !== "OUTCOME_UNKNOWN" && outcome.kind !== "COMMITTED_UNANCHORED") {
      const code = outcome.kind === "REJECTED" ? outcome.rejection.code : outcome.fault.code;
      throw new Error(`Synthetic people action ${outcome.kind}: ${code}`);
    }
  }
  throw new Error("Synthetic people completion remains unconfirmed; original request retained.");
};

/** Resolve a synthetic principal through the supported directory before selecting an actor binding. */
export const selectedActor = async (
  page: Page,
  principal: { kind: "HUMAN" | "SERVICE"; issuer: string; subject: string },
): Promise<string> => {
  let cursor: string | null = null;
  do {
    const endpoint = endpoints.find((entry) => entry.id === "people.list")!;
    const antiforgery = await sessionToken(page);
    const reply = await browserRequest(page, endpoint.path, {
      method: endpoint.method,
      headers: { "Content-Type": "application/json", "X-ClaimGrind-Antiforgery": antiforgery },
      body: JSON.stringify({ limit: 50, ...(cursor === null ? {} : { cursor }) }),
    });
    const payload = reply.payload as ResponseFor<"people.list", "DATA">;
    if (reply.status !== 200 || payload.outcome.kind !== "SUCCEEDED") {
      throw new Error("Synthetic actor selection requires the directory.");
    }
    const actor = payload.outcome.data.items.find(
      (item) =>
        item.principal.kind === principal.kind &&
        item.principal.issuer === principal.issuer &&
        item.principal.subject === principal.subject,
    );
    if (actor !== undefined) {
      return actor.actor.actorId;
    }
    cursor = payload.outcome.data.nextCursor;
  } while (cursor !== null);
  throw new Error("Synthetic principal is not registered.");
};

const issuer = "https://synthetic-issuer.example/";
/** Registers a person nobody signs in as, for a test to change. */
export const registerAccount = async (page: Page) => {
  const name = `Account ${randomUUID().slice(0, 8)}`;
  await applyPeople(page, {
    operationId: operationId(),
    task: "people.register",
    binding: { kind: "PEOPLE", expectedRevision: 0 },
    inputs: {
      "input:principal.kind": "HUMAN",
      "input:principal.issuer": issuer,
      "input:principal.subject": name,
      "input:profile.displayName": name,
      "input:profile.contact": "before@example.test",
    },
  });
  return { name, actorId: await selectedActor(page, { kind: "HUMAN", issuer, subject: name }) };
};
/** Opens the form for `name` from the open account. */
export const accountAct = async (page: Page, name: string) => {
  await page.locator(".actor-actions").getByRole("button", { name, exact: true }).click();
  return page.getByRole("dialog", { name, exact: true });
};

// Requires a real provider and ClaimGrind to agree on what approves a command. In a browser where the
// owner has just signed in with an authenticator app, an approval with the password and an operator's
// one-time code names those two alone and is refused. One with the authenticator app is good, but not
// for a request it was not given for. eng/compose-smoke/checks/approval.sh reads both causes in the writer's log.
// Usage: approval-smoke.mjs CONFIG PROVIDER ORIGIN
import { randomBytes } from "node:crypto";
import { chromium, expect, request } from "@playwright/test";
import { consumerContractIdentity } from "../../contracts/client.ts";
import { administerIdentity } from "../../deployment/identity-administration.mjs";
import { newOneTimeCode, oneTimeCredential } from "../../deployment/identity-realm.mjs";
import {
  approvalClient,
  cliTokens,
  signInOwner,
  signInOwnerWithCode,
} from "./identity-sign-in.mjs";
import { passkeyContext } from "./virtual-passkey.mjs";

const [configuration, provider, origin] = process.argv.slice(2);
if (origin === undefined) {
  throw new Error("Supply the configuration directory, the provider and the origin.");
}

// The code comes beside the authenticator app, which a reset would remove, and ends no session.
const giveOwnerCode = async () => {
  const code = newOneTimeCode();
  await administerIdentity(configuration, "The owner got no code.", async ({ admin }) => {
    const [{ id }] = await admin("GET", "/users?username=owner&exact=true");
    await admin("PUT", `/users/${id}`, {
      ...(await admin("GET", `/users/${id}`)),
      credentials: [oneTimeCredential(code)],
    });
  });
  if (process.exitCode) {
    throw new Error("Administering the realm failed.");
  }
  return code;
};

const claims = (token) => JSON.parse(Buffer.from(token.split(".")[1], "base64url").toString());

// A UUIDv7: the time in milliseconds, then random bits.
const newOperationId = () => {
  const time = Date.now().toString(16).padStart(12, "0");
  const random = randomBytes(8).toString("hex");
  return `${time.slice(0, 8)}-${time.slice(8)}-7${random.slice(0, 3)}-8${random.slice(3, 6)}-${random.slice(4)}`;
};

const registration = () => ({
  operationId: newOperationId(),
  task: "people.register",
  binding: { kind: "PEOPLE", expectedRevision: 0 },
  inputs: {
    "input:principal.kind": "HUMAN",
    "input:principal.issuer": new URL("/realms/claimgrind", provider).href,
    "input:principal.subject": "never-approved",
    "input:profile.displayName": "Never approved",
  },
});

/** The code with which ClaimGrind refuses the registration above, or its outcome. */
const register = async (bearer, approval) => {
  const context = await request.newContext({ ignoreHTTPSErrors: true });
  try {
    const headers = {
      Authorization: `Bearer ${bearer}`,
      "ClaimGrind-Contract": consumerContractIdentity,
    };
    const known = await context.post(`${origin}/api/context`, { headers, data: {} });
    const answer = await context.post(`${origin}/api/operation.execute`, {
      headers: {
        ...headers,
        "ClaimGrind-Installation": (await known.json()).outcome.data.requester.installationId,
        ...(approval && { "ClaimGrind-Approval": approval }),
      },
      data: registration(),
    });
    const reply = await answer.json();
    return reply.outcome?.rejection?.code ?? reply;
  } finally {
    await context.dispose();
  }
};

const browser = await chromium.launch();
try {
  const context = await passkeyContext(browser, { ignoreHTTPSErrors: true });
  const withAuthenticator = (page, done) => signInOwner(page, configuration, done);
  const { access_token: bearer } = await cliTokens(context, provider, withAuthenticator);
  expect(claims(bearer).amr.toSorted()).toEqual(["otp", "pwd"]);

  const approve = async (signIn, methods) => {
    const nonce = randomBytes(32).toString("base64url");
    const tokens = await cliTokens(
      context,
      provider,
      async (page, done) => {
        await expect(page.locator("#claimgrind-approval")).toBeVisible();
        await signIn(page, done);
      },
      { client: approvalClient, nonce },
    );
    expect(tokens.refresh_token, "a refresh token").toBeUndefined();
    expect(claims(tokens.id_token).nonce).toBe(nonce);
    expect(claims(tokens.id_token).aud).toBe(approvalClient);
    expect([claims(tokens.access_token).aud ?? []].flat()).not.toContain("claimgrind-api");
    // Its own methods alone, although the session at the provider began with others.
    expect(claims(tokens.id_token).amr.toSorted()).toEqual(methods);
    return tokens.id_token;
  };

  const code = await giveOwnerCode();
  const withCode = await approve(
    (page, done) => signInOwnerWithCode(page, configuration, code, done),
    ["pwd", "recovery"],
  );
  const proven = await approve(withAuthenticator, ["otp", "pwd"]);
  for (const approval of [undefined, withCode, proven]) {
    expect(await register(bearer, approval)).toBe("APPROVAL_REQUIRED");
  }
} finally {
  await browser.close();
}

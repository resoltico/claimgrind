// That the declared realm lets nobody in with a password alone and states how people signed in.
// compose-restart-smoke.sh checks the live realm.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import {
  importedRealm,
  newOneTimeCode,
  sessionMaximumSeconds,
  signInClients,
} from "../deployment/identity-realm.mjs";

const newRealm = importedRealm({
  webOrigin: "https://claimgrind.test",
  signInCallback: "/signin-oidc",
  approvalCallback: "/signin-approval",
  providerSignOut: "/signout-backchannel",
  webSecret: "synthetic",
  webApprovalSecret: "synthetic-approval",
  serviceSecret: "synthetic",
  ownerSubject: "synthetic",
  ownerPassword: "synthetic",
  ownerCode: "SYNTHETICCODE",
});

test("every step that takes a credential names its method for a session's whole life", () => {
  const configurations = new Map(
    newRealm.authenticatorConfig.map(({ alias, config }) => [alias, config]),
  );
  const steps = newRealm.authenticationFlows.flatMap(
    ({ authenticationExecutions }) => authenticationExecutions,
  );
  const named = steps
    .filter(({ authenticator }) => /^(auth|webauthn)-/u.test(authenticator ?? ""))
    .map(({ authenticator, authenticatorConfig }) => {
      const config = configurations.get(authenticatorConfig);
      assert.equal(
        config?.["default.reference.maxAge"],
        String(sessionMaximumSeconds),
        authenticator,
      );
      return [authenticator, config["default.reference.value"]];
    });
  assert.deepEqual(named, [
    ["webauthn-authenticator-passwordless", "passkey"],
    ["auth-username-password-form", "pwd"],
    ["auth-otp-form", "otp"],
    ["auth-recovery-authn-code-form", "recovery"],
  ]);
});

test("the provider reports a sign-out with its session, once for each session", () => {
  assert.deepEqual(
    newRealm.clients
      .filter(({ attributes }) => attributes?.["backchannel.logout.url"] !== undefined)
      .map(({ clientId, attributes }) => [
        clientId,
        attributes["backchannel.logout.url"],
        attributes["backchannel.logout.session.required"],
      ]),
    [["claimgrind-web", "https://claimgrind.test/signout-backchannel", "true"]],
  );
});

test("the imported owner may use the provider's account page", () => {
  assert.deepEqual(
    newRealm.users.map(({ username, realmRoles }) => [username, realmRoles]),
    [["owner", ["default-roles-claimgrind"]]],
  );
});

// Every set of steps that completes a flow: each required one, and one of its alternatives.
const waysThrough = (flows, alias) => {
  const steps = flows.find((flow) => flow.alias === alias).authenticationExecutions;
  const ways = (step) =>
    step.authenticatorFlow ? waysThrough(flows, step.flowAlias) : [[step.authenticator]];
  const required = steps.filter(({ requirement }) => requirement === "REQUIRED");
  if (required.length === 0) return steps.flatMap(ways);
  assert.equal(required.length, steps.length, `${alias} mixes requirements`);
  return required.reduce(
    (all, step) => all.flatMap((way) => ways(step).map((next) => [...way, ...next])),
    [[]],
  );
};

test("the realm lets nobody in with a password alone, or with an existing session", () => {
  assert.deepEqual(waysThrough(newRealm.authenticationFlows, newRealm.browserFlow), [
    ["webauthn-authenticator-passwordless"],
    ["auth-username-password-form", "auth-otp-form"],
    ["auth-username-password-form", "auth-recovery-authn-code-form"],
  ]);
  assert.deepEqual(waysThrough(newRealm.authenticationFlows, newRealm.directGrantFlow), [
    ["deny-access-authenticator"],
  ]);
  for (const { clientId, authenticationFlowBindingOverrides } of newRealm.clients) {
    assert.equal(authenticationFlowBindingOverrides, undefined, clientId);
  }
});

test("a passkey verifies the person, and nobody is handed recovery codes", () => {
  assert.equal(newRealm.webAuthnPolicyPasswordlessUserVerificationRequirement, "required");
  const enabled = Object.fromEntries(
    newRealm.requiredActions.map(({ alias, enabled: on }) => [alias, on]),
  );
  assert.equal(enabled.CONFIGURE_RECOVERY_AUTHN_CODES, false);
  // An import that names any action creates no other, so the owner's must be named.
  for (const action of newRealm.users[0].requiredActions) assert.equal(enabled[action], true);
});

test("the owner's code is kept as a digest, and every new code differs", () => {
  assert.ok(!JSON.stringify(newRealm).includes("SYNTHETICCODE"));
  const codes = Array.from({ length: 100 }, newOneTimeCode);
  assert.equal(new Set(codes).size, codes.length);
  for (const code of codes) assert.match(code, /^[A-HJ-NP-Z2-9]{20}$/u);
});

test("an approval opens nothing and cannot be renewed", () => {
  const approvals = newRealm.clients.filter(({ clientId }) => clientId.endsWith("-approval"));
  assert.deepEqual(
    approvals.map(({ clientId, publicClient, secret, redirectUris }) => [
      clientId,
      publicClient,
      secret,
      redirectUris,
    ]),
    [
      ["claimgrind-cli-approval", true, undefined, ["http://127.0.0.1"]],
      [
        "claimgrind-web-approval",
        false,
        "synthetic-approval",
        ["https://claimgrind.test/signin-approval"],
      ],
    ],
  );
  for (const { clientId, protocolMappers, attributes } of approvals) {
    assert.deepEqual(
      protocolMappers.map(({ protocolMapper }) => protocolMapper),
      ["oidc-amr-mapper"],
      clientId,
    );
    assert.equal(attributes["use.refresh.tokens"], "false", clientId);
  }
});

test("every client that people use states the methods in both tokens", () => {
  for (const name of signInClients) {
    const { protocolMappers } = newRealm.clients.find(({ clientId }) => clientId === name);
    const [mapper, ...others] = protocolMappers.filter(
      ({ protocolMapper }) => protocolMapper === "oidc-amr-mapper",
    );
    assert.deepEqual(others, []);
    assert.equal(mapper?.config["id.token.claim"], "true", name);
    assert.equal(mapper?.config["access.token.claim"], "true", name);
  }
});

// Keycloak's own texts name no product, and in some languages use another word than ClaimGrind does.
test("the sign-in page names ClaimGrind and its button in every language", () => {
  for (const locale of newRealm.supportedLocales) {
    const file = `../deployment/identity-theme/messages/messages_${locale.replace("-", "_")}.properties`;
    const messages = new Map(
      readFileSync(new URL(file, import.meta.url), "utf8")
        .split("\n")
        .filter((line) => line !== "" && !line.startsWith("#"))
        .map((line) => [line.slice(0, line.indexOf("=")), line.slice(line.indexOf("=") + 1)]),
    );
    assert.match(messages.get("loginAccountTitle") ?? "", /ClaimGrind/u, locale);
    assert.match(messages.get("claimgrindApprovalTitle") ?? "", /ClaimGrind/u, locale);
    assert.notEqual(messages.get("doLogIn") ?? "", "", locale);
  }
});

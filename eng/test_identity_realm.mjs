// That the declared realm states how people signed in, for a session's whole life.
// compose-restart-smoke.sh checks the live realm.
import assert from "node:assert/strict";
import { test } from "node:test";
import {
  importedRealm,
  sessionMaximumSeconds,
  signInClients,
} from "../deployment/identity-realm.mjs";

const newRealm = importedRealm({
  webOrigin: "https://claimgrind.test",
  signInCallback: "/signin-oidc",
  webSecret: "synthetic",
  serviceSecret: "synthetic",
  ownerSubject: "synthetic",
  ownerPassword: "synthetic",
});

test("every step that takes a credential names its method for a session's whole life", () => {
  const configurations = new Map(
    newRealm.authenticatorConfig.map(({ alias, config }) => [alias, config]),
  );
  const steps = newRealm.authenticationFlows
    .flatMap(({ authenticationExecutions }) => authenticationExecutions)
    .filter(({ authenticator }) => authenticator?.endsWith("-form"));
  const named = steps.map(({ authenticator, authenticatorConfig }) => {
    const config = configurations.get(authenticatorConfig);
    assert.equal(
      config?.["default.reference.maxAge"],
      String(sessionMaximumSeconds),
      authenticator,
    );
    return [authenticator, config["default.reference.value"]];
  });
  assert.deepEqual(named, [
    ["auth-username-password-form", "pwd"],
    ["auth-otp-form", "otp"],
  ]);
});

test("both clients that people use state the methods in both tokens", () => {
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

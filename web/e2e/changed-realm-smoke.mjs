// Changes the live evaluation realm as an operator could, one weakness at a time, and requires that
// reset-sign-in.mjs then refuses and leaves the person's account as it was. A realm that signs people
// in as Keycloak does by default is also the control for the checks of a new realm: they must see
// that it lets a password alone in, reuses a session and gives offline tokens. ClaimGrind must refuse
// that password. The realm is as declared again at the end.
// Usage: changed-realm-smoke.mjs CONFIG PROVIDER ORIGIN
import { spawnSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import path from "node:path";
import { chromium, expect } from "@playwright/test";
import { administerIdentity } from "../../deployment/identity-administration.mjs";
import { operatorOnlyPolicy, signInPagePolicy } from "../../deployment/identity-realm.mjs";
import { requireStrictSignIn } from "../../deployment/identity-realm-state.mjs";
import {
  cliTokens,
  clientsOfferingOfflineTokens,
  clientsReusingSession,
  signInWithPasswordAlone,
} from "./identity-sign-in.mjs";
import { bearerState } from "./requester-state.mjs";
import { passkeyContext } from "./virtual-passkey.mjs";

const [configuration, provider, origin] = process.argv.slice(2);
if (origin === undefined) {
  throw new Error("Supply the configuration directory, the provider and the origin.");
}
const person = { username: "password-only", password: randomBytes(24).toString("hex") };
const peopleClients = [
  "claimgrind-cli",
  "claimgrind-cli-approval",
  "claimgrind-web",
  "claimgrind-web-approval",
];

const administer = async (work) => {
  let answer;
  let finished = false;
  await administerIdentity(
    configuration,
    "The realm was not changed as intended.",
    async (means) => {
      answer = await work(means);
      finished = true;
    },
  );
  if (!finished || process.exitCode) {
    throw new Error("Administering the realm failed.");
  }
  return answer;
};

const script = (name, ...args) => {
  const { status, stdout, stderr } = spawnSync(process.execPath, [name, ...args], {
    encoding: "utf8",
  });
  return { status, output: `${stdout}${stderr}` };
};

// Each changes the realm through `admin` and answers what undoes it.
const realmSettings = (settings) => async (admin) => {
  // The whole realm, because Keycloak ignores some settings that come alone, without a word.
  const before = await admin("GET", "");
  await admin("PUT", "", { ...before, ...settings });
  return (restoring) => restoring("PUT", "", before);
};

const defaultMethodAge = async (admin) => {
  const flow = encodeURIComponent((await admin("GET", "")).browserFlow);
  const steps = await admin("GET", `/authentication/flows/${flow}/executions`);
  const { authenticationConfig } = steps.find(({ providerId }) => providerId === "auth-otp-form");
  const target = `/authentication/config/${authenticationConfig}`;
  const declared = await admin("GET", target);
  const { "default.reference.maxAge": _age, ...config } = declared.config;
  await admin("PUT", target, { ...declared, config });
  return (restoring) => restoring("PUT", target, declared);
};

const recoveryCodes = async (admin) => {
  const target = "/authentication/required-actions/CONFIGURE_RECOVERY_AUTHN_CODES";
  const declared = await admin("GET", target);
  await admin("PUT", target, { ...declared, enabled: true });
  return (restoring) => restoring("PUT", target, declared);
};

const offlineTokens = async (admin) => {
  const scope = (await admin("GET", "/client-scopes")).find(
    ({ name }) => name === "offline_access",
  );
  const targets = [];
  for (const name of peopleClients) {
    const [client] = await admin("GET", `/clients?clientId=${name}`);
    targets.push(`/clients/${client.id}/optional-client-scopes/${scope.id}`);
  }
  for (const target of targets) {
    await admin("PUT", target);
  }
  return async (restoring) => {
    for (const target of targets) {
      await restoring("DELETE", target);
    }
  };
};

// Each reaches one client, so that the check must look at every one of them.
const flowOfItsOwn = async (admin) => {
  const [{ id }] = await admin("GET", "/clients?clientId=claimgrind-cli");
  const { id: flow } = (await admin("GET", "/authentication/flows")).find(
    ({ alias }) => alias === "browser",
  );
  await admin("PUT", `/clients/${id}`, { authenticationFlowBindingOverrides: { browser: flow } });
  // Keycloak keeps an override that is only left out, and removes one that is empty.
  return (restoring) =>
    restoring("PUT", `/clients/${id}`, { authenticationFlowBindingOverrides: { browser: "" } });
};

const methodsOf = async (admin, name) => {
  const [{ id, protocolMappers }] = await admin("GET", `/clients?clientId=${name}`);
  const mapper = protocolMappers.find(({ protocolMapper }) => protocolMapper === "oidc-amr-mapper");
  return { mapper, target: `/clients/${id}/protocol-mappers/models` };
};

const methodsNotStated = async (admin) => {
  const { mapper, target } = await methodsOf(admin, "claimgrind-web");
  await admin("DELETE", `${target}/${mapper.id}`);
  return (restoring) => restoring("POST", target, mapper);
};

const methodsLeftOutOfAccessTokens = async (admin) => {
  const { mapper, target } = await methodsOf(admin, "claimgrind-cli");
  const config = { ...mapper.config, "access.token.claim": "false" };
  await admin("PUT", `${target}/${mapper.id}`, { ...mapper, config });
  return (restoring) => restoring("PUT", `${target}/${mapper.id}`, mapper);
};

const weaknesses = [
  [[realmSettings({ browserFlow: "browser" }), offlineTokens], "does not use the declared flow"],
  [[defaultMethodAge], "does not use the declared flow"],
  [
    [realmSettings({ webAuthnPolicyPasswordlessUserVerificationRequirement: "preferred" })],
    "does not require a passkey to verify the person.",
  ],
  [[recoveryCodes], "differs: CONFIGURE_RECOVERY_AUTHN_CODES."],
  [[flowOfItsOwn], "The client claimgrind-cli uses a sign-in flow of its own."],
  [[methodsNotStated], "The client claimgrind-web does not state how someone signed in."],
  [
    [methodsLeftOutOfAccessTokens],
    "The client claimgrind-cli does not state how someone signed in.",
  ],
  [[offlineTokens], "still offers offline tokens."],
  [[realmSettings({ ssoSessionMaxLifespan: 36_000 })], "can last longer than 28800 seconds."],
];

// Including the session that the first weakness gives the person.
const accountOf = async (admin) => {
  const [{ id }] = await admin("GET", `/users?username=${person.username}&exact=true`);
  return {
    account: await admin("GET", `/users/${id}`),
    credentials: await admin("GET", `/users/${id}/credentials`),
    sessions: (await admin("GET", `/users/${id}/sessions`)).map((session) => session.id),
  };
};

// Everything that the changes below touch, in an order of its own, because Keycloak keeps none.
const inOrder = (value) => {
  if (Array.isArray(value)) {
    return value.map(inOrder).toSorted((a, b) => (JSON.stringify(a) < JSON.stringify(b) ? -1 : 1));
  }
  return value !== null && typeof value === "object"
    ? Object.fromEntries(Object.entries(value).map(([name, held]) => [name, inOrder(held)]))
    : value;
};

const declaredRealm = async (admin) => {
  const realm = await admin("GET", "");
  const steps = [];
  for (const alias of [realm.browserFlow, realm.directGrantFlow]) {
    const flow = `/authentication/flows/${encodeURIComponent(alias)}/executions`;
    for (const step of await admin("GET", flow)) {
      const { authenticationConfig: id } = step;
      steps.push(step, id ? await admin("GET", `/authentication/config/${id}`) : {});
    }
  }
  const actions = await admin("GET", "/authentication/required-actions");
  const clients = [];
  for (const name of peopleClients) {
    clients.push(...(await admin("GET", `/clients?clientId=${name}`)));
  }
  return inOrder({ realm, steps, actions, clients });
};

const asKeycloakDoesByDefault = async () => {
  const browser = await chromium.launch();
  try {
    const context = await passkeyContext(browser, { ignoreHTTPSErrors: true });
    const tokens = await cliTokens(context, provider, (page, done) =>
      signInWithPasswordAlone(page, person, done),
    );
    expect(await bearerState(origin, tokens), "a password alone").toBe("SECOND_FACTOR_REQUIRED");
    expect(await clientsReusingSession(context, provider, origin)).toEqual(peopleClients);
    expect(await clientsOfferingOfflineTokens(context, provider, origin)).toEqual(peopleClients);
  } finally {
    await browser.close();
  }
};

// The account as it is after the first weakness, which gives the person a session. Every later step of
// the realm's administration first requires that the refused reset left it so, then undoes the change.
let kept;
let undoing = [];
const change = (changes) =>
  administer(async ({ admin }) => {
    if (kept !== undefined) {
      expect(await accountOf(admin)).toEqual(kept);
    }
    for (const undo of undoing) {
      await undo(admin);
    }
    undoing = [];
    for (const make of changes) {
      undoing.push(await make(admin));
    }
  });

// The first time a realm is written, Keycloak adds attributes with its defaults, even to a realm written
// back as it was read. This write comes first, so that the comparison at the end can be exact.
const declared = await administer(async ({ admin }) => {
  const imported = await declaredRealm(admin);
  await admin("PUT", "", await admin("GET", ""));
  const written = await declaredRealm(admin);
  const attributes = expect.objectContaining(imported.realm.attributes);
  expect(written, "the realm written back").toEqual({
    ...imported,
    realm: { ...imported.realm, attributes },
  });
  expect(written.realm.ssoSessionMaxLifespan).toBe(28_800);
  expect(written.realm.otpPolicyLookAheadWindow).toBe(1);
  expect(written.realm).toMatchObject({ ...operatorOnlyPolicy, ...signInPagePolicy });
  await requireStrictSignIn(admin);
  return written;
});
await administer(({ admin }) =>
  admin("POST", "/users", {
    username: person.username,
    enabled: true,
    email: "password-only@example.test",
    emailVerified: true,
    firstName: "Synthetic",
    lastName: "Person",
    credentials: [{ type: "password", value: person.password }],
  }),
);
for (const [changes, refusal] of weaknesses) {
  await change(changes);
  if (kept === undefined) {
    await asKeycloakDoesByDefault();
    kept = await administer(({ admin }) => accountOf(admin));
    expect(kept.sessions).toHaveLength(1);
  }
  const reset = script(
    path.join(import.meta.dirname, "../../deployment/reset-sign-in.mjs"),
    configuration,
    person.username,
  );
  expect(reset.output).toContain(refusal);
  expect(reset.status).toBe(1);
}

// Weaker factors, asked of the check itself: the resets above show that a reset uses it.
await change([]);
await administer(async ({ admin }) => {
  for (const [settings, refusal] of [
    [{ webAuthnPolicyPasswordlessExtraOrigins: ["https://elsewhere.test"] }, "at another address"],
    [{ otpPolicyLookAheadWindow: 2 }, "older or used before"],
    [{ otpPolicyCodeReusable: true }, "older or used before"],
    [{ failureFactor: 1000 }, "more wrong passwords and codes"],
    [{ bruteForceProtected: false }, "more wrong passwords and codes"],
    [{ registrationAllowed: true }, "without the operator"],
    [{ resetPasswordAllowed: true }, "without the operator"],
  ]) {
    const undo = await realmSettings(settings)(admin);
    await expect(requireStrictSignIn(admin), JSON.stringify(settings)).rejects.toThrow(refusal);
    await undo(admin);
  }
  await requireStrictSignIn(admin);
});

// The control for a new realm that keeps no failed sign-in: one that records them keeps three.
await change([
  async (admin) => {
    const { enabledEventTypes } = await admin("GET", "");
    return realmSettings({ enabledEventTypes: [...enabledEventTypes, "LOGIN_ERROR"] })(admin);
  },
]);
const failedSignIns = () =>
  administer(async ({ admin }) => (await admin("GET", "/events?type=LOGIN_ERROR&max=1000")).length);
const failedBefore = await failedSignIns();
const failed = script(path.join(import.meta.dirname, "failed-sign-ins-smoke.mjs"), provider, "3");
expect(failed.output).toBe("");
expect(await failedSignIns()).toBe(failedBefore + 3);
await administer(async ({ admin }) => {
  for (const undo of undoing) {
    await undo(admin);
  }
  expect(await declaredRealm(admin), "the realm after every change").toEqual(declared);
  const [{ id }] = await admin("GET", `/users?username=${person.username}&exact=true`);
  await admin("DELETE", `/users/${id}`);
});

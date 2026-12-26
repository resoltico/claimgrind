// The evaluation identity realm, declared once. configure-local.sh writes it for the first import, and
// update-identity-realm.mjs brings a realm from an earlier release to it.
// Run directly, it reads the installation's values as JSON on standard input, so that no secret is an
// argument, and prints the realm that Keycloak imports.
import { readFileSync, realpathSync } from "node:fs";
import { fileURLToPath } from "node:url";

export const realmName = "claimgrind";

// As long as ClaimGrind honours one sign-in, in seconds. Until a session at the provider ends, a new
// sign-in in the same browser also renews the sign-in time that its older tokens report.
export const sessionMaximumSeconds = 28_800;

// What the provider records about sign-ins: successful ones, their ends, changed and removed factors,
// lockouts, and every change an operator makes, without its values. A failed sign-in needs no account,
// so recording those would let anyone fill the database; Keycloak logs them instead.
export const recordedEvents = [
  "LOGIN",
  "LOGOUT",
  "UPDATE_CREDENTIAL",
  "REMOVE_CREDENTIAL",
  "USER_DISABLED_BY_TEMPORARY_LOCKOUT",
];
export const eventRetentionSeconds = 90 * 86_400;

// Keycloak keeps the two kinds of event apart, each with an expiry of its own.
const eventKinds = {
  "sign-in": {
    enabled: "eventsEnabled",
    expiry: (realm) => Number(realm.eventsExpiration ?? 0),
    whole: {
      eventsEnabled: true,
      enabledEventTypes: recordedEvents,
    },
    expiring: { eventsExpiration: eventRetentionSeconds },
  },
  operator: {
    enabled: "adminEventsEnabled",
    expiry: (realm) => Number(realm.attributes?.adminEventsExpiration ?? 0),
    whole: { adminEventsEnabled: true, adminEventsDetailsEnabled: false },
    expiring: { attributes: { adminEventsExpiration: String(eventRetentionSeconds) } },
  },
};

const recordedEventSettings = Object.values(eventKinds).reduce(
  (settings, { whole, expiring }) => ({ ...settings, ...whole, ...expiring }),
  {},
);

// What a live realm lacks of those settings, and what its operator should know. It adds and never takes
// away: an operator's own event types and expiry stay, and no expiry is set that would delete events
// already stored. `stored` says for each kind whether there are any.
export const missingEventSettings = (realm, stored) => {
  const change = {};
  const warnings = [];
  for (const [kind, { enabled, expiry, whole, expiring }] of Object.entries(eventKinds)) {
    if (!realm[enabled]) Object.assign(change, whole);
    if (expiry(realm) <= 0) {
      if (realm[enabled] || stored[kind]) {
        warnings.push(
          `The realm keeps its ${kind} events for ever. Setting an expiry would delete the older ones, so this is left to you.`,
        );
      } else {
        Object.assign(change, expiring);
      }
    }
  }
  // Keycloak reads an empty list as every type.
  const types = realm.enabledEventTypes ?? [];
  const every = realm.eventsEnabled && types.length === 0;
  const lacking = recordedEvents.filter((type) => !types.includes(type));
  if (!every && lacking.length > 0) change.enabledEventTypes = [...types, ...lacking];
  else delete change.enabledEventTypes;
  if (every || types.includes("LOGIN_ERROR")) {
    warnings.push(
      "The realm records failed sign-ins, which need no account, so anyone can fill the identity database. Remove LOGIN_ERROR from its event types unless you rely on it.",
    );
  }
  // Keycloak replaces a realm's attributes as a whole.
  if (change.attributes) change.attributes = { ...realm.attributes, ...change.attributes };
  return { change, warnings };
};

// The sign-in flow of both clients. A step names either Keycloak's authenticator or a nested flow.
export const signInFlow = {
  alias: "claimgrind sign-in",
  description: "Password and second factor at every sign-in; never an existing session",
  steps: [
    { requirement: "REQUIRED", authenticator: "auth-username-password-form" },
    {
      requirement: "CONDITIONAL",
      flow: {
        alias: "claimgrind second factor",
        description: "Asked of every account that has enrolled one",
        steps: [
          { requirement: "REQUIRED", authenticator: "conditional-user-configured" },
          { requirement: "REQUIRED", authenticator: "auth-otp-form" },
        ],
      },
    },
  ],
};

export const signInClients = ["claimgrind-web", "claimgrind-cli"];

// Its refresh tokens outlive the person's session at the provider. Keycloak offers it to every client
// that does not list its scopes.
export const refusedScope = "offline_access";

export const stepPriority = (index) => (index + 1) * 10;

const signInFlowId = "5f0f1d9e-6d0c-4c52-9a53-0e4c4a1d7f01";
const signInScopes = {
  defaultClientScopes: ["web-origins", "acr", "profile", "roles", "basic", "email"],
  optionalClientScopes: [],
  authenticationFlowBindingOverrides: { browser: signInFlowId },
};

const importedFlows = (flow, topLevel) => [
  {
    ...(topLevel ? { id: signInFlowId } : {}),
    alias: flow.alias,
    description: flow.description,
    providerId: "basic-flow",
    topLevel,
    builtIn: false,
    authenticationExecutions: flow.steps.map((step, index) => ({
      ...(step.flow ? { flowAlias: step.flow.alias } : { authenticator: step.authenticator }),
      authenticatorFlow: step.flow !== undefined,
      requirement: step.requirement,
      priority: stepPriority(index),
      userSetupAllowed: false,
    })),
  },
  ...flow.steps.flatMap((step) => (step.flow ? importedFlows(step.flow, false) : [])),
];

const apiMappers = (principal) => [
  {
    name: "api",
    protocol: "openid-connect",
    protocolMapper: "oidc-audience-mapper",
    config: {
      "included.custom.audience": "claimgrind-api",
      "id.token.claim": "false",
      "access.token.claim": "true",
    },
  },
  {
    name: "claimgrind-principal",
    protocol: "openid-connect",
    protocolMapper: "oidc-hardcoded-claim-mapper",
    config: {
      "claim.name": "claimgrind_principal",
      "claim.value": principal,
      "jsonType.label": "String",
      "id.token.claim": "false",
      "access.token.claim": "true",
    },
  },
];

export const importedRealm = ({
  webOrigin,
  signInCallback,
  webSecret,
  serviceSecret,
  ownerSubject,
  ownerPassword,
}) => ({
  realm: realmName,
  enabled: true,
  sslRequired: "all",
  ssoSessionMaxLifespan: sessionMaximumSeconds,
  ...recordedEventSettings,
  loginWithEmailAllowed: false,
  displayName: "ClaimGrind",
  loginTheme: "claimgrind",
  internationalizationEnabled: true,
  supportedLocales: ["en", "lv", "ar", "ko", "zh-Hans", "zh-Hant", "ja", "es", "de"],
  defaultLocale: "en",
  bruteForceProtected: true,
  bruteForceStrategy: "MULTIPLE",
  failureFactor: 10,
  waitIncrementSeconds: 60,
  maxFailureWaitSeconds: 900,
  maxDeltaTimeSeconds: 43_200,
  quickLoginCheckMilliSeconds: 1000,
  minimumQuickLoginWaitSeconds: 60,
  permanentLockout: false,
  passwordPolicy:
    "length(15) and maxLength(128) and notUsername and notEmail and passwordHistory(5)",
  otpPolicyType: "totp",
  otpPolicyAlgorithm: "HmacSHA1",
  otpPolicyDigits: 6,
  otpPolicyPeriod: 30,
  otpPolicyCodeReusable: false,
  authenticationFlows: importedFlows(signInFlow, true),
  clients: [
    {
      clientId: "claimgrind-web",
      ...signInScopes,
      enabled: true,
      publicClient: false,
      fullScopeAllowed: false,
      secret: webSecret,
      standardFlowEnabled: true,
      directAccessGrantsEnabled: false,
      redirectUris: [`${webOrigin}${signInCallback}`],
      attributes: {
        "pkce.code.challenge.method": "S256",
        "post.logout.redirect.uris": `${webOrigin}/`,
      },
    },
    {
      clientId: "claimgrind-cli",
      ...signInScopes,
      enabled: true,
      publicClient: true,
      fullScopeAllowed: false,
      standardFlowEnabled: true,
      directAccessGrantsEnabled: false,
      redirectUris: ["http://127.0.0.1"],
      attributes: { "pkce.code.challenge.method": "S256" },
      protocolMappers: apiMappers("human"),
    },
    {
      clientId: "claimgrind-service",
      enabled: true,
      publicClient: false,
      fullScopeAllowed: false,
      secret: serviceSecret,
      serviceAccountsEnabled: true,
      standardFlowEnabled: false,
      directAccessGrantsEnabled: false,
      protocolMappers: apiMappers("service"),
    },
  ],
  users: [
    {
      id: ownerSubject,
      username: "owner",
      enabled: true,
      email: "owner@example.test",
      emailVerified: true,
      firstName: "Local",
      lastName: "Owner",
      requiredActions: ["UPDATE_PASSWORD", "CONFIGURE_TOTP"],
      credentials: [{ type: "password", value: ownerPassword, temporary: true }],
    },
  ],
});

// Resolved, because the checkout may be reached through a symbolic link.
if (realpathSync(process.argv[1]) === realpathSync(fileURLToPath(import.meta.url))) {
  const values = JSON.parse(readFileSync(0, "utf8"));
  for (const name of [
    "webOrigin",
    "signInCallback",
    "webSecret",
    "serviceSecret",
    "ownerSubject",
    "ownerPassword",
  ]) {
    if (typeof values[name] !== "string" || values[name] === "") {
      throw new Error(`The realm needs a value for ${name}.`);
    }
  }
  process.stdout.write(`${JSON.stringify(importedRealm(values))}\n`);
}

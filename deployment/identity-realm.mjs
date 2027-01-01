// The evaluation identity realm, declared once. configure-local.sh writes it for the first import.
// Run directly, it reads the installation's values as JSON on standard input, so that no secret is an
// argument, and prints the realm that Keycloak imports. With --one-time-code it prints a new code.
import { createHash, randomBytes } from "node:crypto";
import { readFileSync, realpathSync } from "node:fs";
import { fileURLToPath } from "node:url";

export const realmName = "claimgrind";

// As long as ClaimGrind honours one sign-in, in seconds. Until a session at the provider ends, a new
// sign-in in the same browser also renews the sign-in time that its older tokens report.
export const sessionMaximumSeconds = 28_800;

// What the provider records about sign-ins: successful ones, their ends, changed and removed factors,
// lockouts, and every change an operator makes, without its values. A failed sign-in needs no account,
// so recording those would let anyone fill the database; Keycloak logs them instead.
const recordedEvents = [
  "LOGIN",
  "LOGOUT",
  "UPDATE_CREDENTIAL",
  "REMOVE_CREDENTIAL",
  "USER_DISABLED_BY_TEMPORARY_LOCKOUT",
];
const eventRetentionSeconds = 90 * 86_400;

// How everyone in the realm signs in, at the provider's own account page too: with a passkey, or with a
// password and then an authenticator code or a one-time code from the operator (reset-sign-in.mjs).
// Someone who has only a password is refused, not invited to enrol, because a stolen password would
// then be enough. A step names either Keycloak's authenticator or a nested flow, and the method that
// its success adds to the token's `amr` claim.
const signInFlow = {
  alias: "claimgrind sign-in",
  description: "A passkey, or a password and a second factor, at every sign-in",
  steps: [
    {
      requirement: "ALTERNATIVE",
      authenticator: "webauthn-authenticator-passwordless",
      method: "passkey",
    },
    {
      requirement: "ALTERNATIVE",
      flow: {
        alias: "claimgrind password and factor",
        description: "For everyone without a passkey at hand",
        steps: [
          { requirement: "REQUIRED", authenticator: "auth-username-password-form", method: "pwd" },
          {
            requirement: "REQUIRED",
            flow: {
              alias: "claimgrind second factor",
              description: "An authenticator code, or the operator's one-time code",
              steps: [
                { requirement: "ALTERNATIVE", authenticator: "auth-otp-form", method: "otp" },
                {
                  requirement: "ALTERNATIVE",
                  authenticator: "auth-recovery-authn-code-form",
                  method: "recovery",
                },
              ],
            },
          },
        ],
      },
    },
  ],
};

// Keycloak also gives a token for a name and a password alone, without a page: its built-in client
// admin-cli may ask, and such a token opens the account interface, which can remove a factor.
const passwordGrantFlow = {
  alias: "claimgrind no password grant",
  description: "Refuses every request for a token with a password alone",
  steps: [{ requirement: "REQUIRED", authenticator: "deny-access-authenticator" }],
};

// Which of the realm's settings names each flow.
export const realmFlows = { browserFlow: signInFlow, directGrantFlow: passwordGrantFlow };

// The kinds of credential that sign a person in without the operator's help.
export const factorTypes = ["webauthn-passwordless", "otp"];

// A passkey counts as both factors only because the device must verify the person, by a PIN,
// fingerprint or face. Without that, a security key that someone finds would be enough.
export const passkeyPolicy = {
  webAuthnPolicyPasswordlessUserVerificationRequirement: "required",
  webAuthnPolicyPasswordlessResidentKey: "required",
};

// Without the window Keycloak takes none at all, not its default of one step, and refuses a code that
// changed while it was typed. The window counts steps before and after the present one.
export const authenticatorCodePolicy = {
  otpPolicyType: "totp",
  otpPolicyAlgorithm: "HmacSHA1",
  otpPolicyDigits: 6,
  otpPolicyPeriod: 30,
  otpPolicyLookAheadWindow: 1,
  otpPolicyCodeReusable: false,
};

// Six digits are a second factor only while few can be tried. Wrong passwords and codes count
// together; passkeys, which nobody can guess, neither count nor stop working.
export const guessingPolicy = {
  bruteForceProtected: true,
  bruteForceStrategy: "MULTIPLE",
  failureFactor: 10,
  waitIncrementSeconds: 60,
  maxFailureWaitSeconds: 900,
  maxDeltaTimeSeconds: 43_200,
  quickLoginCheckMilliSeconds: 1000,
  minimumQuickLoginWaitSeconds: 60,
  permanentLockout: false,
};

// Only the operator decides who has an account and who gets a new password (reset-sign-in.mjs).
export const operatorOnlyPolicy = { registrationAllowed: false, resetPasswordAllowed: false };

// Which other choices the sign-in pages give. Declared although they are Keycloak's defaults, because
// the pages' texts rest on them.
export const signInPagePolicy = {
  loginWithEmailAllowed: false,
  organizationsEnabled: false,
  rememberMe: false,
  verifyEmail: false,
  webAuthnPolicyPasswordlessPasskeysEnabled: false,
};

// What the provider can ask of a person, and so what people can set up. Keycloak would hand out a set of
// recovery codes to whoever uses the operator's code, and its security key for a second step would
// never be asked for.
export const requiredActions = [
  { alias: "CONFIGURE_TOTP", name: "Configure OTP", enabled: true, priority: 54 },
  { alias: "UPDATE_PASSWORD", name: "Update Password", enabled: true, priority: 57 },
  { alias: "webauthn-register", name: "Webauthn Register", enabled: false, priority: 80 },
  {
    alias: "webauthn-register-passwordless",
    name: "Webauthn Register Passwordless",
    enabled: true,
    priority: 90,
  },
  {
    alias: "CONFIGURE_RECOVERY_AUTHN_CODES",
    name: "Recovery Authentication Codes",
    enabled: false,
    priority: 130,
  },
];

// Keycloak's own settings for the rest, because an import that names any action creates no other.
const otherActions = [
  {
    alias: "TERMS_AND_CONDITIONS",
    name: "Terms and Conditions",
    enabled: false,
    priority: 20,
  },
  { alias: "UPDATE_PROFILE", name: "Update Profile", enabled: true, priority: 40 },
  { alias: "VERIFY_EMAIL", name: "Verify Email", enabled: true, priority: 50 },
  { alias: "delete_account", name: "Delete Account", enabled: false, priority: 60 },
  { alias: "UPDATE_EMAIL", name: "Update Email", enabled: false, priority: 70 },
  { alias: "VERIFY_PROFILE", name: "Verify Profile", enabled: true, priority: 100 },
  { alias: "delete_credential", name: "Delete Credential", enabled: true, priority: 110 },
  { alias: "idp_link", name: "Linking Identity Provider", enabled: true, priority: 120 },
  { alias: "update_user_locale", name: "Update User Locale", enabled: true, priority: 1000 },
];

// A code that the operator hands to someone who has no factor. It works once and does not expire.
export const newOneTimeCode = () => {
  const alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
  return Array.from(randomBytes(20), (byte) => alphabet[byte % alphabet.length]).join("");
};

// Keycloak holds such a code as a set of recovery codes with one left. It keeps only the digest, and
// the code's 100 random bits are why one round is enough.
export const oneTimeCredentialType = "recovery-authn-codes";
export const oneTimeCredential = (code) => ({
  type: oneTimeCredentialType,
  userLabel: "One-time code from the operator",
  secretData: JSON.stringify({
    codes: [{ number: 1, encodedHashedValue: createHash("sha512").update(code).digest("base64") }],
  }),
  credentialData: JSON.stringify({
    hashIterations: 1,
    algorithm: "SHA-512",
    totalCodes: 1,
    remainingCodes: 1,
  }),
});

// Keycloak states a method only until its maximum age has passed since its use. The default is none at
// all, so that even the first token can lack it; a session's whole life is the longest that is needed.
export const stepConfiguration = ({ method }) =>
  method === undefined
    ? undefined
    : {
        alias: `claimgrind method ${method}`,
        config: {
          "default.reference.value": method,
          "default.reference.maxAge": String(sessionMaximumSeconds),
        },
      };

const stepsWithin = (flow) =>
  flow.steps.flatMap((step) => (step.flow ? stepsWithin(step.flow) : [step]));

// Names the methods of the sign-in in the ID token and the access token.
export const methodsMapper = {
  name: "claimgrind-methods",
  protocol: "openid-connect",
  protocolMapper: "oidc-amr-mapper",
  config: {
    "id.token.claim": "true",
    "access.token.claim": "true",
    "userinfo.token.claim": "false",
  },
};

export const signInClients = [
  "claimgrind-web",
  "claimgrind-web-approval",
  "claimgrind-cli",
  "claimgrind-cli-approval",
];

// Its refresh tokens outlive the person's session at the provider. Keycloak offers it to every client
// that does not list its scopes.
export const refusedScope = "offline_access";

const signInScopes = {
  defaultClientScopes: ["web-origins", "acr", "profile", "roles", "basic", "email"],
  optionalClientScopes: [],
};

const importedFlows = (flow, topLevel) => [
  {
    alias: flow.alias,
    description: flow.description,
    providerId: "basic-flow",
    topLevel,
    builtIn: false,
    authenticationExecutions: flow.steps.map((step, index) => ({
      ...(step.flow
        ? { flowAlias: step.flow.alias }
        : {
            authenticator: step.authenticator,
            authenticatorConfig: stepConfiguration(step)?.alias,
          }),
      authenticatorFlow: step.flow !== undefined,
      requirement: step.requirement,
      priority: (index + 1) * 10,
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

// For the sign-in that approves one change. Its tokens name no API, so they open nothing, and it gets
// none that could be renewed. The provider's page says what such a sign-in is for (login.ftl).
const approvalClient = (clientId, redirectUri, authentication) => ({
  clientId,
  ...signInScopes,
  ...authentication,
  enabled: true,
  fullScopeAllowed: false,
  standardFlowEnabled: true,
  directAccessGrantsEnabled: false,
  redirectUris: [redirectUri],
  attributes: { "pkce.code.challenge.method": "S256", "use.refresh.tokens": "false" },
  protocolMappers: [methodsMapper],
});

export const importedRealm = ({
  webOrigin,
  signInCallback,
  approvalCallback,
  providerSignOut,
  webSecret,
  webApprovalSecret,
  serviceSecret,
  ownerSubject,
  ownerPassword,
  ownerCode,
}) => ({
  realm: realmName,
  enabled: true,
  sslRequired: "all",
  ssoSessionMaxLifespan: sessionMaximumSeconds,
  eventsEnabled: true,
  eventsExpiration: eventRetentionSeconds,
  enabledEventTypes: recordedEvents,
  adminEventsEnabled: true,
  adminEventsDetailsEnabled: false,
  attributes: { adminEventsExpiration: String(eventRetentionSeconds) },
  ...operatorOnlyPolicy,
  ...signInPagePolicy,
  displayName: "ClaimGrind",
  loginTheme: "claimgrind",
  accountTheme: "claimgrind",
  internationalizationEnabled: true,
  supportedLocales: ["en", "lv", "ar", "ko", "zh-Hans", "zh-Hant", "ja", "es", "de"],
  defaultLocale: "en",
  ...guessingPolicy,
  passwordPolicy:
    "length(15) and maxLength(128) and notUsername and notEmail and passwordHistory(5)",
  ...authenticatorCodePolicy,
  webAuthnPolicyPasswordlessRpEntityName: "ClaimGrind",
  ...passkeyPolicy,
  requiredActions: [...requiredActions, ...otherActions].map((action) => ({
    ...action,
    providerId: action.alias,
    defaultAction: false,
  })),
  ...Object.fromEntries(Object.entries(realmFlows).map(([use, { alias }]) => [use, alias])),
  authenticationFlows: Object.values(realmFlows).flatMap((flow) => importedFlows(flow, true)),
  authenticatorConfig: stepsWithin(signInFlow).flatMap((step) => stepConfiguration(step) ?? []),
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
        // The provider tells ClaimGrind of each sign-out here and names the session. An approval joins
        // the session of the sign-in before it, so the clients for approvals need no address.
        "backchannel.logout.url": `${webOrigin}${providerSignOut}`,
        "backchannel.logout.session.required": "true",
      },
      protocolMappers: [methodsMapper],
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
      protocolMappers: [...apiMappers("human"), methodsMapper],
    },
    approvalClient("claimgrind-cli-approval", "http://127.0.0.1", { publicClient: true }),
    approvalClient("claimgrind-web-approval", `${webOrigin}${approvalCallback}`, {
      publicClient: false,
      secret: webApprovalSecret,
    }),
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
      // An import gives nobody the realm's default role, and the account page refuses whoever lacks it.
      realmRoles: [`default-roles-${realmName}`],
      requiredActions: ["UPDATE_PASSWORD", "CONFIGURE_TOTP"],
      credentials: [
        { type: "password", value: ownerPassword, temporary: true },
        oneTimeCredential(ownerCode),
      ],
    },
  ],
});

const printRealm = () => {
  const values = JSON.parse(readFileSync(0, "utf8"));
  for (const name of [
    "webOrigin",
    "signInCallback",
    "approvalCallback",
    "providerSignOut",
    "webSecret",
    "webApprovalSecret",
    "serviceSecret",
    "ownerSubject",
    "ownerPassword",
    "ownerCode",
  ]) {
    if (typeof values[name] !== "string" || values[name] === "") {
      throw new Error(`The realm needs a value for ${name}.`);
    }
  }
  process.stdout.write(`${JSON.stringify(importedRealm(values))}\n`);
};

// Resolved, because the checkout may be reached through a symbolic link.
if (realpathSync(process.argv[1]) === realpathSync(fileURLToPath(import.meta.url))) {
  if (process.argv[2] === "--one-time-code") process.stdout.write(newOneTimeCode());
  else printRealm();
}

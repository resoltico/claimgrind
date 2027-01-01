// Whether a live realm still asks for what identity-realm.mjs declares, read through its
// administration interface. An operator can have changed it since the import.
import {
  authenticatorCodePolicy,
  guessingPolicy,
  methodsMapper,
  operatorOnlyPolicy,
  passkeyPolicy,
  realmFlows,
  refusedScope,
  requiredActions,
  sessionMaximumSeconds,
  signInClients,
  stepConfiguration,
} from "./identity-realm.mjs";

const describeConfiguration = (configuration) =>
  configuration === undefined
    ? ""
    : ` ${configuration.alias} ${JSON.stringify(Object.entries(configuration.config).toSorted())}`;

const describe = (steps, level = 0) =>
  steps.flatMap((step) => [
    `${level} ${step.requirement} ${
      step.flow
        ? `flow ${step.flow.alias}`
        : `${step.authenticator}${describeConfiguration(stepConfiguration(step))}`
    }`,
    ...(step.flow ? describe(step.flow.steps, level + 1) : []),
  ]);

const holds = (actual, declared) =>
  Object.entries(declared).every(([name, value]) => actual[name] === value);

const hasDeclaredSteps = async (admin, { alias, steps }) => {
  const actual = [];
  for (const step of await admin(
    "GET",
    `/authentication/flows/${encodeURIComponent(alias)}/executions`,
  )) {
    const configuration = step.authenticationConfig
      ? await admin("GET", `/authentication/config/${step.authenticationConfig}`)
      : undefined;
    actual.push(
      `${step.level} ${step.requirement} ${
        step.authenticationFlow ? `flow ${step.displayName}` : step.providerId
      }${describeConfiguration(configuration)}`,
    );
  }
  return JSON.stringify(actual) === JSON.stringify(describe(steps));
};

const statesMethods = ({ protocolMappers = [] }) => {
  const held = protocolMappers.filter(
    ({ name, protocolMapper }) =>
      name === methodsMapper.name || protocolMapper === methodsMapper.protocolMapper,
  );
  return (
    held.length === 1 &&
    held[0].name === methodsMapper.name &&
    held[0].protocolMapper === methodsMapper.protocolMapper &&
    holds(held[0].config, methodsMapper.config)
  );
};

const within = (value, least, most) => value >= least && value <= most;

// The smaller any of these is, the more often a stranger can try.
const waits = [
  "waitIncrementSeconds",
  "maxFailureWaitSeconds",
  "maxDeltaTimeSeconds",
  "quickLoginCheckMilliSeconds",
  "minimumQuickLoginWaitSeconds",
];

/** Fails if a factor proves less in `realm` than declared. A stricter realm is an operator's choice. */
export const requireStrongFactors = (realm) => {
  if (!holds(realm, passkeyPolicy)) {
    throw new Error("The realm does not require a passkey to verify the person.");
  }
  if ((realm.webAuthnPolicyPasswordlessExtraOrigins ?? []).length > 0) {
    throw new Error("The realm accepts passkeys that were used at another address.");
  }
  // Each on its own: an authenticator keeps the period it was set up with, but takes the realm's
  // present window, so a shorter period does not make up for a wider window.
  if (
    realm.otpPolicyType !== authenticatorCodePolicy.otpPolicyType ||
    realm.otpPolicyCodeReusable !== false ||
    !(realm.otpPolicyDigits >= authenticatorCodePolicy.otpPolicyDigits) ||
    !within(realm.otpPolicyPeriod, 1, authenticatorCodePolicy.otpPolicyPeriod) ||
    !within(realm.otpPolicyLookAheadWindow, 0, authenticatorCodePolicy.otpPolicyLookAheadWindow)
  ) {
    throw new Error(
      "The realm accepts authenticator codes that are shorter, older or used before.",
    );
  }
  // Keycloak divides by the failure factor.
  if (
    realm.bruteForceProtected !== true ||
    !within(realm.failureFactor, 1, guessingPolicy.failureFactor) ||
    waits.some((name) => !(realm[name] >= guessingPolicy[name]))
  ) {
    throw new Error("The realm allows more wrong passwords and codes than declared.");
  }
};

/** Fails if people can get an account or a new password from the provider without the operator. */
export const requireOperatorOnly = (realm) => {
  if (!holds(realm, operatorOnlyPolicy)) {
    throw new Error("The realm lets people register or reset their password without the operator.");
  }
};

/** Fails unless everyone who signs in must prove more than a password, and tokens say how. */
export const requireStrictSignIn = async (admin) => {
  const realm = await admin("GET", "");
  for (const [use, flow] of Object.entries(realmFlows)) {
    if (realm[use] !== flow.alias || !(await hasDeclaredSteps(admin, flow))) {
      throw new Error(`The realm does not use the declared flow "${flow.alias}".`);
    }
  }
  requireStrongFactors(realm);
  requireOperatorOnly(realm);
  const actions = await admin("GET", "/authentication/required-actions");
  const differing = requiredActions.filter(
    ({ alias, enabled }) => actions.find((action) => action.alias === alias)?.enabled !== enabled,
  );
  if (differing.length > 0) {
    throw new Error(
      `What the provider can ask of people differs: ${differing.map(({ alias }) => alias).join(", ")}.`,
    );
  }
  for (const name of signInClients) {
    const [client] = await admin("GET", `/clients?clientId=${name}`);
    if (client === undefined) throw new Error(`The realm has no client ${name}.`);
    if (Object.values(client.authenticationFlowBindingOverrides ?? {}).some(Boolean)) {
      throw new Error(`The client ${name} uses a sign-in flow of its own.`);
    }
    if (!statesMethods(client)) {
      throw new Error(`The client ${name} does not state how someone signed in.`);
    }
    for (const kind of ["default", "optional"]) {
      const scopes = await admin("GET", `/clients/${client.id}/${kind}-client-scopes`);
      if (scopes.some((scope) => scope.name === refusedScope)) {
        throw new Error(`The client ${name} still offers offline tokens.`);
      }
    }
  }
  // For a remembered session, zero means the ordinary maximum.
  const { ssoSessionMaxLifespan: ordinary, ssoSessionMaxLifespanRememberMe: kept } = realm;
  if (
    !(ordinary >= 1 && ordinary <= sessionMaximumSeconds) ||
    !(kept >= 0 && kept <= sessionMaximumSeconds)
  ) {
    throw new Error(
      `A session in the realm can last longer than ${sessionMaximumSeconds} seconds.`,
    );
  }
};

// Whether a live realm still asks for what identity-realm.mjs declares, read through its
// administration interface. An operator can have changed it since the import.
import {
  methodsMapper,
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

/** Fails unless everyone who signs in must prove more than a password, and tokens say how. */
export const requireStrictSignIn = async (admin) => {
  const realm = await admin("GET", "");
  for (const [use, flow] of Object.entries(realmFlows)) {
    if (realm[use] !== flow.alias || !(await hasDeclaredSteps(admin, flow))) {
      throw new Error(`The realm does not use the declared flow "${flow.alias}".`);
    }
  }
  if (!holds(realm, passkeyPolicy)) {
    throw new Error("The realm does not require a passkey to verify the person.");
  }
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

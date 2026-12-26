// Brings the identity realm of an existing evaluation stack to identity-realm.mjs, because Keycloak
// imports a realm only once. First it has the provider record sign-ins and changes, keeping what an
// operator set. It then replaces a sign-in flow that differs, limits the session maximum but keeps a
// shorter one, and withholds offline tokens from the Web and CLI clients. It reads the result back and
// then ends every session in the realm, so that no token issued earlier can be renewed.
//
// It works through a temporary administration client, which it removes with any that an interrupted
// run left. Repeating it is safe, and finishes what an interrupted run began: both clients keep a
// complete sign-in flow at every moment. Run one at a time, because each run removes every such client.
//
// Usage: node deployment/update-identity-realm.mjs CONFIG
import { spawn } from "node:child_process";
import { randomBytes } from "node:crypto";
import { readFileSync } from "node:fs";
import { Agent, request } from "node:https";
import path from "node:path";
import {
  missingEventSettings,
  realmName,
  refusedScope,
  sessionMaximumSeconds,
  signInClients,
  signInFlow,
  stepPriority,
} from "./identity-realm.mjs";

const setupPrefix = "claimgrind-setup-";
// Marks a flow that is not yet in use under its own name.
const stagedSuffix = " - staged";

const [configuration, ...surplus] = process.argv.slice(2);
if (configuration === undefined || surplus.length > 0) {
  console.error("Usage: node deployment/update-identity-realm.mjs CONFIG");
  process.exit(2);
}
const environmentFile = path.join(configuration, "compose.env");
const port = /^CLAIMGRIND_IDENTITY_PORT=([1-9][0-9]{0,4})$/mu.exec(
  readFileSync(environmentFile, "utf8"),
)?.[1];
if (port === undefined) throw new Error(`${environmentFile} names no identity port.`);
const agent = new Agent({ ca: readFileSync(path.join(configuration, "ca.pem")), keepAlive: true });

const administrator = `${setupPrefix}${randomBytes(4).toString("hex")}`;
const secret = randomBytes(32).toString("hex");

let interrupted;
for (const [signal, status] of [
  ["SIGHUP", 129],
  ["SIGINT", 130],
  ["SIGTERM", 143],
]) {
  process.on(signal, () => {
    interrupted ??= status;
  });
}
const continueUnlessInterrupted = () => {
  if (interrupted !== undefined) throw new Error("Interrupted.");
};

const send = (method, target, headers, body) =>
  new Promise((resolve, reject) => {
    const message = request(
      {
        host: "127.0.0.1",
        port,
        servername: "identity.localhost",
        agent,
        method,
        path: target,
        headers: { host: `identity.localhost:${port}`, ...headers },
        timeout: 60_000,
      },
      (response) => {
        const parts = [];
        response.on("data", (part) => parts.push(part));
        response.on("error", reject);
        response.on("end", () => {
          resolve({ status: response.statusCode, text: Buffer.concat(parts).toString("utf8") });
        });
      },
    );
    message.on("timeout", () => message.destroy(new Error("The identity service did not answer.")));
    message.on("error", reject);
    message.end(body);
  });

let access;
// The access token, or undefined when the provider holds no client with this name and secret.
const signIn = async () => {
  const answer = await send(
    "POST",
    "/realms/master/protocol/openid-connect/token",
    { "content-type": "application/x-www-form-urlencoded" },
    new URLSearchParams({
      grant_type: "client_credentials",
      client_id: administrator,
      client_secret: secret,
    }).toString(),
  );
  if (answer.status === 200) {
    const token = JSON.parse(answer.text);
    access = { token: token.access_token, until: Date.now() + (token.expires_in * 1000) / 2 };
    return access;
  }
  if (answer.status === 401 && JSON.parse(answer.text).error === "invalid_client") return undefined;
  throw new Error(`The administration sign-in was answered ${answer.status}.`);
};

const call = async (method, target, body) => {
  if (access === undefined || Date.now() > access.until) await signIn();
  const answer = await send(
    method,
    `/admin/realms/${target}`,
    { authorization: `Bearer ${access?.token}`, "content-type": "application/json" },
    body === undefined ? undefined : JSON.stringify(body),
  );
  if (answer.status < 200 || answer.status > 299) {
    throw new Error(
      `Keycloak answered ${answer.status} to ${method} ${target}: ${answer.text.slice(0, 300)}`,
    );
  }
  return answer.text === "" ? undefined : JSON.parse(answer.text);
};

const admin = (method, target, body) => {
  continueUnlessInterrupted();
  return call(method, `${realmName}${target}`, body);
};

// Runs in a process group of its own, so that interrupting this program cannot leave the creation
// running unseen; the program waits for it and then removes the client.
const createAdministrator = () =>
  new Promise((resolve, reject) => {
    const compose = path.join(import.meta.dirname, "compose.yaml");
    const child = spawn(
      "docker",
      [
        ...["compose", "--env-file", environmentFile, "-f", compose],
        ...["exec", "-T", "identity", "bash", "-c"],
        // The running service holds the management port; this short-lived process needs another.
        `IFS= read -r CLAIMGRIND_SETUP_SECRET && export CLAIMGRIND_SETUP_SECRET &&
         exec /opt/keycloak/bin/kc.sh --config-file=/etc/claimgrind-identity/keycloak.conf \
           bootstrap-admin service --optimized --no-prompt --http-management-host=127.0.0.1 \
           --http-management-port=9001 --client-id "$1" --client-secret:env CLAIMGRIND_SETUP_SECRET`,
        ...["bash", administrator],
      ],
      { detached: true, stdio: ["pipe", "pipe", "pipe"] },
    );
    let output = "";
    for (const stream of [child.stdout, child.stderr]) {
      stream.on("data", (part) => {
        output += part;
      });
    }
    child.stdin.on("error", () => {});
    child.stdin.end(`${secret}\n`);
    child.on("error", reject);
    child.on("close", (status) => {
      if (status === 0) resolve();
      else reject(new Error(`Creating the administration client failed (${status}).\n${output}`));
    });
  });

// Every setup client, this run's last because its access ends with it. Answers whether this run's existed.
const removeAdministrators = async () => {
  if ((await signIn()) === undefined) return false;
  const found = (await call("GET", `master/clients?clientId=${setupPrefix}&search=true&max=1000`))
    .filter(({ clientId }) => clientId.startsWith(setupPrefix))
    .toSorted((a, b) => (a.clientId === administrator) - (b.clientId === administrator));
  for (const { id, clientId } of found) {
    await call("DELETE", `master/clients/${id}`);
    if (clientId !== administrator) {
      console.log(`Removed ${clientId}, which an interrupted run left.`);
    }
  }
  if ((await signIn()) !== undefined) throw new Error("The provider still accepts the client.");
  return true;
};

const flowPath = (alias) => `/authentication/flows/${encodeURIComponent(alias)}`;

const flowNamed = async (alias) =>
  (await admin("GET", "/authentication/flows")).find((flow) => flow.alias === alias);

const describe = (steps, level = 0) =>
  steps.flatMap((step) => [
    `${level} ${step.requirement} ${step.flow ? `flow ${step.flow.alias}` : step.authenticator}`,
    ...(step.flow ? describe(step.flow.steps, level + 1) : []),
  ]);

const stepsOf = (alias) => admin("GET", `${flowPath(alias)}/executions`);

const unstaged = (alias) =>
  alias.endsWith(stagedSuffix) ? alias.slice(0, -stagedSuffix.length) : alias;

// Whether a flow has exactly the declared steps, staged names aside.
const matches = async (alias) => {
  const actual = (await stepsOf(alias)).map(
    (step) =>
      `${step.level} ${step.requirement} ${
        step.authenticationFlow ? `flow ${unstaged(step.displayName)}` : step.providerId
      }${step.authenticationConfig ? " configured" : ""}`,
  );
  return JSON.stringify(actual) === JSON.stringify(describe(signInFlow.steps));
};

const addSteps = async (top, parent, steps) => {
  for (const [index, step] of steps.entries()) {
    const priority = stepPriority(index);
    if (step.flow) {
      const alias = `${step.flow.alias}${stagedSuffix}`;
      await admin("POST", `${flowPath(parent)}/executions/flow`, {
        alias,
        description: step.flow.description,
        type: "basic-flow",
        priority,
      });
      await addSteps(top, alias, step.flow.steps);
    } else {
      await admin("POST", `${flowPath(parent)}/executions/execution`, {
        provider: step.authenticator,
        priority,
      });
    }
    // Keycloak adds every step disabled.
    const added = (await stepsOf(parent)).filter(({ level }) => level === 0).at(-1);
    await admin("PUT", `${flowPath(top)}/executions`, {
      ...added,
      requirement: step.requirement,
    });
  }
};

const boundFlow = (client) => client.authenticationFlowBindingOverrides?.browser;

const signInClient = async (name) => {
  const [client] = await admin("GET", `/clients?clientId=${name}`);
  if (client === undefined) throw new Error(`The realm has no client ${name}.`);
  return client;
};

const bind = async (flow) => {
  for (const name of signInClients) {
    const client = await signInClient(name);
    if (boundFlow(client) !== flow.id) {
      await admin("PUT", `/clients/${client.id}`, {
        ...client,
        authenticationFlowBindingOverrides: {
          ...client.authenticationFlowBindingOverrides,
          browser: flow.id,
        },
      });
    }
  }
};

const nestedNames = (steps) =>
  steps.flatMap((step) =>
    step.flow ? [step.flow.alias, ...nestedNames(step.flow.steps)] : [],
  );

// Flow names are unique in a realm, so another flow with a nested flow's name would stop every run at
// the renaming. The realm's export is the only list that includes nested flows.
const refuseTakenNames = async (ownFlows) => {
  const own = new Set();
  for (const alias of ownFlows) {
    for (const step of await stepsOf(alias)) if (step.authenticationFlow) own.add(step.displayName);
  }
  const { authenticationFlows } = await admin("POST", "/partial-export", {});
  const present = new Set(authenticationFlows.map(({ alias }) => alias));
  const taken = nestedNames(signInFlow.steps).filter((name) => present.has(name) && !own.has(name));
  if (taken.length > 0) {
    throw new Error(
      `Another authentication flow in the realm is already named: ${taken.join(", ")}. Rename or delete that flow first.`,
    );
  }
};

const settleSignInFlow = async () => {
  const current = await flowNamed(signInFlow.alias);
  const staged = `${signInFlow.alias}${stagedSuffix}`;
  if (current !== undefined && (await matches(signInFlow.alias))) {
    await bind(current);
    // An interrupted run had not finished this one, so no client uses it.
    const leftover = await flowNamed(staged);
    if (leftover !== undefined) await admin("DELETE", `/authentication/flows/${leftover.id}`);
    return;
  }

  let next = await flowNamed(staged);
  await refuseTakenNames([current, next].flatMap((flow) => (flow === undefined ? [] : flow.alias)));
  if (next !== undefined && !(await matches(staged))) {
    await admin("DELETE", `/authentication/flows/${next.id}`);
    next = undefined;
  }
  if (next === undefined) {
    await admin("POST", "/authentication/flows", {
      alias: staged,
      description: signInFlow.description,
      providerId: "basic-flow",
      topLevel: true,
      builtIn: false,
    });
    await addSteps(staged, staged, signInFlow.steps);
    if (!(await matches(staged)))
      throw new Error("Keycloak did not store the sign-in flow as declared.");
    next = await flowNamed(staged);
  }
  await bind(next);
  if (current !== undefined) await admin("DELETE", `/authentication/flows/${current.id}`);

  // The nested flows first: the flow itself keeps its staged name until they are done.
  for (const step of await stepsOf(staged)) {
    if (step.authenticationFlow && step.displayName !== unstaged(step.displayName)) {
      const nested = await admin("GET", `/authentication/flows/${step.flowId}`);
      await admin("PUT", `/authentication/flows/${step.flowId}`, {
        ...nested,
        alias: unstaged(nested.alias),
      });
    }
  }
  await admin("PUT", `/authentication/flows/${next.id}`, { ...next, alias: signInFlow.alias });
  console.log("Replaced the sign-in flow.");
};

const scopeKinds = ["default", "optional"];

const refusedScopes = async (client, kind) =>
  (await admin("GET", `/clients/${client.id}/${kind}-client-scopes`)).filter(
    ({ name }) => name === refusedScope,
  );

const withholdOfflineTokens = async () => {
  for (const name of signInClients) {
    const client = await signInClient(name);
    for (const kind of scopeKinds) {
      for (const scope of await refusedScopes(client, kind)) {
        await admin("DELETE", `/clients/${client.id}/${kind}-client-scopes/${scope.id}`);
      }
    }
  }
};

// Whether a session can last longer than allowed. For a remembered one, zero means the ordinary maximum.
const sessionTooLong = ({
  ssoSessionMaxLifespan: ordinary,
  ssoSessionMaxLifespanRememberMe: kept,
}) => ({
  ssoSessionMaxLifespan: !(ordinary >= 1 && ordinary <= sessionMaximumSeconds),
  ssoSessionMaxLifespanRememberMe: !(kept >= 0 && kept <= sessionMaximumSeconds),
});

// The realm is read last, directly before any write, because that write sends back every attribute.
const eventsToSettle = async () => {
  const stored = {
    "sign-in": (await admin("GET", "/events?max=1")).length > 0,
    operator: (await admin("GET", "/admin-events?max=1")).length > 0,
  };
  return missingEventSettings(await admin("GET", ""), stored);
};

const recordEvents = async () => {
  const { change, warnings } = await eventsToSettle();
  if (Object.keys(change).length > 0) {
    await admin("PUT", "", change);
    console.log("The provider now records sign-ins, changed factors, lockouts and operator changes.");
  }
  for (const warning of warnings) console.warn(warning);
};

const limitSessions = async () => {
  const change = Object.entries(sessionTooLong(await admin("GET", "")))
    .filter(([, tooLong]) => tooLong)
    .map(([name]) => [name, sessionMaximumSeconds]);
  if (change.length > 0) await admin("PUT", "", Object.fromEntries(change));
};

const verify = async () => {
  const flow = await flowNamed(signInFlow.alias);
  if (flow === undefined || !(await matches(signInFlow.alias))) {
    throw new Error("The realm does not hold the declared sign-in flow.");
  }
  for (const name of signInClients) {
    const client = await signInClient(name);
    if (boundFlow(client) !== flow.id) {
      throw new Error(`The client ${name} does not use the sign-in flow.`);
    }
    for (const kind of scopeKinds) {
      if ((await refusedScopes(client, kind)).length > 0) {
        throw new Error(`The client ${name} still offers offline tokens.`);
      }
    }
  }
  if (Object.keys((await eventsToSettle()).change).length > 0) {
    throw new Error("The realm does not record the declared events.");
  }
  if (Object.values(sessionTooLong(await admin("GET", ""))).includes(true)) {
    throw new Error(
      `A session in the realm can last longer than ${sessionMaximumSeconds} seconds.`,
    );
  }
};

let status = 0;
let finished = false;
console.log(`Creating the temporary administration client ${administrator} in the master realm.`);
try {
  await createAdministrator();
  if ((await signIn()) === undefined)
    throw new Error("The provider refused the administration client.");
  await recordEvents();
  await settleSignInFlow();
  await withholdOfflineTokens();
  await limitSessions();
  await verify();
  await admin("POST", "/logout-all", {});
  finished = true;
  console.log(
    "Every Web and CLI sign-in now asks for credentials, a session at the provider ends within 8 hours and neither client gets offline tokens. Every earlier session there has ended.",
  );
} catch (error) {
  console.error(error.message);
  status = 1;
}
try {
  console.log(
    (await removeAdministrators())
      ? `Removed the administration client ${administrator}.`
      : `The administration client ${administrator} was never created.`,
  );
} catch (error) {
  console.error(
    `${error.message}\nThe administration client ${administrator} may remain in the master realm. Run this again to remove it.`,
  );
  status = 1;
}
if (!finished) {
  console.error(
    "The update is not finished, and earlier sign-ins still work. Run this again to finish it.",
  );
}
agent.destroy();
process.exitCode = interrupted ?? status;

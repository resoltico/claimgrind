// How the host's scripts administer the identity realm of an evaluation stack: through a temporary
// administration client, which they remove at the end together with any that an interrupted run left.
// Run one such script at a time, because each removes every such client.
import { spawn } from "node:child_process";
import { randomBytes } from "node:crypto";
import { readFileSync } from "node:fs";
import { Agent, request } from "node:https";
import path from "node:path";
import { realmName } from "./identity-realm.mjs";

const setupPrefix = "claimgrind-setup-";

// Runs in a process group of its own, so that interrupting a script cannot leave a command of it
// running unseen: the script waits for its end.
const run = (command, args, input) =>
  new Promise((resolve, reject) => {
    const child = spawn(command, args, { detached: true, stdio: ["pipe", "pipe", "pipe"] });
    const streams = { stdout: "", stderr: "" };
    for (const name of Object.keys(streams)) {
      child[name].on("data", (part) => {
        streams[name] += part;
      });
    }
    child.stdin.on("error", () => {});
    child.stdin.end(input);
    child.on("error", reject);
    child.on("close", (status) => {
      resolve({ status, ...streams });
    });
  });

/**
 * Calls `work` with the means to administer the stack of `configuration`:
 * - `admin(method, target, body)` calls Keycloak's administration interface for the realm;
 * - `compose(arguments, input)` runs a Compose command and answers its status and output;
 * - `issuer` is the realm's address.
 * Sets the exit status, and prints `unfinished` if the work did not end.
 */
export const administerIdentity = async (configuration, unfinished, work) => {
  const environmentFile = path.join(configuration, "compose.env");
  const port = /^CLAIMGRIND_IDENTITY_PORT=([1-9][0-9]{0,4})$/mu.exec(
    readFileSync(environmentFile, "utf8"),
  )?.[1];
  if (port === undefined) throw new Error(`${environmentFile} names no identity port.`);
  const agent = new Agent({
    ca: readFileSync(path.join(configuration, "ca.pem")),
    keepAlive: true,
  });
  const composeFile = path.join(import.meta.dirname, "compose.yaml");
  const compose = (args, input) =>
    run("docker", ["compose", "--env-file", environmentFile, "-f", composeFile, ...args], input);

  const administrator = `${setupPrefix}${randomBytes(4).toString("hex")}`;
  const secret = randomBytes(32).toString("hex");

  let interrupted;
  const signals = [
    ["SIGHUP", 129],
    ["SIGINT", 130],
    ["SIGTERM", 143],
  ].map(([signal, status]) => {
    const note = () => {
      interrupted ??= status;
    };
    process.on(signal, note);
    return () => process.off(signal, note);
  });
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
      message.on("timeout", () =>
        message.destroy(new Error("The identity service did not answer.")),
      );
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
    if (answer.status === 401 && JSON.parse(answer.text).error === "invalid_client")
      return undefined;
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

  const createAdministrator = async () => {
    const { status, stdout, stderr } = await compose(
      [
        ...["exec", "-T", "identity", "bash", "-c"],
        // The running service holds the management port; this short-lived process needs another.
        `IFS= read -r CLAIMGRIND_SETUP_SECRET && export CLAIMGRIND_SETUP_SECRET &&
         exec /opt/keycloak/bin/kc.sh --config-file=/etc/claimgrind-identity/keycloak.conf \
           bootstrap-admin service --optimized --no-prompt --http-management-host=127.0.0.1 \
           --http-management-port=9001 --client-id "$1" --client-secret:env CLAIMGRIND_SETUP_SECRET`,
        ...["bash", administrator],
      ],
      `${secret}\n`,
    );
    if (status !== 0) {
      throw new Error(`Creating the administration client failed (${status}).\n${stdout}${stderr}`);
    }
  };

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

  let status = 0;
  let finished = false;
  console.log(`Creating the temporary administration client ${administrator} in the master realm.`);
  try {
    await createAdministrator();
    if ((await signIn()) === undefined)
      throw new Error("The provider refused the administration client.");
    await work({
      admin: (method, target, body) => {
        continueUnlessInterrupted();
        return call(method, `${realmName}${target}`, body);
      },
      compose: (args, input) => {
        continueUnlessInterrupted();
        return compose(args, input);
      },
      issuer: `https://identity.localhost:${port}/realms/${realmName}`,
    });
    finished = true;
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
  if (!finished) console.error(unfinished);
  agent.destroy();
  for (const ignore of signals) ignore();
  process.exitCode = interrupted ?? status;
};

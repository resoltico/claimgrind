// The deployment that one qualification owns: its configuration, its Compose project, and its removal.
import { spawnSync } from "node:child_process";
import { randomInt } from "node:crypto";
import { existsSync, readFileSync, writeFileSync } from "node:fs";
import https from "node:https";
import net from "node:net";
import path from "node:path";
import process from "node:process";

// The checkout, and the private directory of this qualification.
export const [root, owned, action] = process.argv.slice(2);
export const configuration = path.join(
  owned,
  "configuration $CLAIMGRIND_QA_PATH # :, \" \\' end\\",
);
const composeFile = path.join(root, "deployment/compose.yaml");
// Its shell reaches, as root, the files that belong to the containers.
export const shellImage = JSON.parse(
  readFileSync(path.join(root, "db/postgresql-baseline.json"), "utf8"),
).supportedMajors[0].containerImage;
let project;
let stage = "configure";
let sequence = 0;
export const progress = (value) => {
  stage = value;
  writeFileSync(path.join(owned, "deployment.progress"), `${stage}\n`, { mode: 0o600 });
};
/** Notes which lines of these scripts failed. An error's own text can hold private data; they cannot. */
const recordPlace = (error) => {
  const frames = String(error?.stack).matchAll(/\/web\/e2e\/([a-z-]+\.mjs:\d+):\d+/gu);
  const place = [...frames].slice(0, 6).map(([, frame]) => frame);
  writeFileSync(path.join(owned, "deployment.place"), `${place.join(" ")}\n`, { mode: 0o600 });
};
export const command = (executable, args, timeout = 1_200_000, expectedExit = 0) => {
  // Compose interpolation must never select an operator's existing configuration or project.
  const environment = Object.fromEntries(
    Object.entries(process.env).filter(
      ([name]) => !name.startsWith("CLAIMGRIND_") && !name.startsWith("COMPOSE_"),
    ),
  );
  const result = spawnSync(executable, args, {
    cwd: root,
    env: environment,
    timeout,
    maxBuffer: 8_388_608,
    encoding: "utf8",
    stdio: "pipe",
  });
  const prefix = action === "cleanup" ? "cleanup-command" : "command";
  const output = [result.stdout ?? "", result.stderr ?? ""].join("\n");
  writeFileSync(path.join(owned, `${prefix}-${sequence++}.log`), output, { mode: 0o600 });
  if (result.error !== undefined || result.status !== expectedExit) {
    throw new Error("Owned deployment command refused.", { cause: result.error });
  }
  return result.stdout;
};
export const compose = (...args) => {
  if (!/^claimgrind-[a-f0-9]{16}$/u.test(project ?? "")) {
    throw new Error("Invalid owned project identity.");
  }
  return command("docker", [
    "compose",
    "--project-name",
    project,
    "--env-file",
    path.join(configuration, "compose.env"),
    "--file",
    composeFile,
    ...args,
  ]);
};
export const rejectUnstartedIdentity = () => {
  const configurationValue = JSON.parse(compose("config", "--format", "json"));
  const { identity } = configurationValue.services;
  const probe = identity.healthcheck.test;
  if (probe[0] !== "CMD") {
    throw new Error("The owned identity readiness probe must be an explicit command.");
  }
  command(
    "docker",
    [
      "run",
      "--rm",
      "--name",
      `${project}-readiness-negative`,
      "--label",
      `claimgrind.configuration=${project}`,
      "--network",
      "none",
      "--entrypoint",
      probe[1],
      identity.image,
      ...probe.slice(2),
    ],
    120_000,
    1,
  );
};
export const qualifyIdentityMemory = () => {
  const identity = compose("ps", "--quiet", "identity").trim();
  if (!/^[a-f0-9]{64}$/u.test(identity)) {
    throw new Error("The owned identity container was not uniquely selected.");
  }
  const memory = command(
    "docker",
    ["inspect", "--format", "{{.HostConfig.Memory}}", identity],
    60_000,
  ).trim();
  if (memory !== "2147483648") {
    throw new Error("The owned identity container does not retain its memory bound.");
  }
};
// The restart frees the port for a moment. The system and Docker give out higher ones to others, who
// could take it then.
const port = async (attempts = 20) => {
  const candidate = randomInt(20_000, 30_000);
  const free = await new Promise((resolve, reject) => {
    const server = net.createServer();
    server.on("error", (error) => (error.code === "EADDRINUSE" ? resolve(false) : reject(error)));
    server.listen(candidate, "127.0.0.1", () => {
      server.close((error) => (error ? reject(error) : resolve(true)));
    });
  });
  if (free) {
    return candidate;
  }
  if (attempts === 1) {
    throw new Error("No free port was found for the deployment.");
  }
  return port(attempts - 1);
};
const settings = () =>
  Object.fromEntries(
    readFileSync(path.join(configuration, "compose.env"), "utf8")
      .trim()
      .split("\n")
      .map((line) => {
        const position = line.indexOf("=");
        return [line.slice(0, position), line.slice(position + 1)];
      }),
  );
const ready = (address, ca) =>
  new Promise((resolve) => {
    const request = https.get(
      address,
      {
        ca,
        timeout: 2_000,
        family: 4,
        lookup: (_hostname, _options, callback) => callback(null, "127.0.0.1", 4),
      },
      (response) => {
        response.resume();
        response.once("end", () => resolve(response.statusCode === 200));
      },
    );
    request.once("error", () => resolve(false));
    request.once("timeout", () => request.destroy());
  });
export const awaitReady = async (origin, ca, route = "/health/ready") => {
  const deadline = Date.now() + 240_000;
  while (Date.now() < deadline) {
    if (await ready(`${origin}${route}`, ca)) {
      return;
    }
    await new Promise((resolve) => {
      setTimeout(resolve, 300);
    });
  }
  throw new Error("Owned deployment readiness deadline.");
};
// Dependency detail is answered only on the writer's private health socket.
export const awaitIdentity = async () => {
  const deadline = Date.now() + 240_000;
  while (Date.now() < deadline) {
    try {
      compose("exec", "-T", "writer", "dotnet", "claimgrind-server.dll", "probe", "identity");
      return;
    } catch {
      await new Promise((resolve) => {
        setTimeout(resolve, 1000);
      });
    }
  }
  throw new Error("Owned deployment identity readiness deadline.");
};
/** Generates the configuration and answers the two ports it serves. */
export const configure = async (ownerName, businessZone) => {
  const webPort = await port();
  let identityPort = await port();
  while (identityPort === webPort) {
    identityPort = await port();
  }
  command(
    "bash",
    [
      path.join(root, "deployment/configure-local.sh"),
      configuration,
      ownerName,
      businessZone,
      String(webPort),
      String(identityPort),
    ],
    120_000,
  );
  project = settings().CLAIMGRIND_COMPOSE_PROJECT;
  return { webPort, identityPort };
};
/** Keeps what explains a failure: its stage, its place and the services' own logs. */
export const recordFailure = (error) => {
  recordPlace(error);
  process.stderr.write(`Fresh deployment qualification failed during ${stage}.\n`);
  if (project !== undefined) {
    try {
      compose("logs", "--no-color", "--timestamps");
      const container = compose("ps", "--all", "--quiet", "web").trim();
      if (/^[a-f0-9]{64}$/u.test(container)) {
        command("docker", ["inspect", "--format", "{{json .State}}", container], 60_000);
      }
    } catch {
      process.stderr.write("Owned deployment logs could not be retained.\n");
    }
  }
};
export const cleanup = () => {
  if (project === undefined && existsSync(path.join(configuration, "compose.env"))) {
    project = settings().CLAIMGRIND_COMPOSE_PROJECT;
  }
  if (project === undefined) {
    return;
  }
  compose("down", "--volumes", "--remove-orphans", "--rmi", "local", "--timeout", "20");
  const values = settings();
  if (!/^[0-9]+$/u.test(values.CLAIMGRIND_UID) || !/^[0-9]+$/u.test(values.CLAIMGRIND_GID)) {
    throw new Error("Invalid generated cleanup identity.");
  }
  command(
    "docker",
    [
      "run",
      "--rm",
      "--name",
      `${project}-cleanup`,
      "--label",
      `claimgrind.configuration=${project}`,
      "--network",
      "none",
      "--read-only",
      "--mount",
      `type=bind,"source=${configuration.replaceAll('"', '""')}",target=/config`,
      "--user",
      "0",
      "--entrypoint",
      "/bin/sh",
      shellImage,
      "-c",
      `chown -R ${values.CLAIMGRIND_UID}:${values.CLAIMGRIND_GID} /config`,
    ],
    60_000,
  );
};

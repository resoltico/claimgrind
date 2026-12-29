// Gives a person a new start at the evaluation stack's identity provider: someone new, someone who lost
// every passkey and authenticator, or someone whose sign-in is in the wrong hands. It is also how the
// only Owner comes back. Whoever can run it can become anyone, so protect the host accordingly.
//
// The account is closed first and opened last, so that an interruption leaves it closed; run it again
// to finish. In between it removes the password and every factor, ends every session at the provider
// and then the person's access in ClaimGrind (`end-access`), and sets a temporary password and a
// one-time code. It gives nobody a role and enables nobody in ClaimGrind.
//
// Usage: node deployment/reset-sign-in.mjs CONFIG USERNAME [--authenticator-app] [--create]
//        node deployment/reset-sign-in.mjs CONFIG USERNAME --withdraw
import { randomBytes } from "node:crypto";
import { renameSync, rmSync, writeFileSync } from "node:fs";
import path from "node:path";
import { parseArgs } from "node:util";
import { administerIdentity } from "./identity-administration.mjs";
import { requireStrictSignIn } from "./identity-realm-state.mjs";
import {
  factorTypes,
  newOneTimeCode,
  oneTimeCredential,
  oneTimeCredentialType,
} from "./identity-realm.mjs";

const usage = `Usage: node deployment/reset-sign-in.mjs CONFIG USERNAME [--authenticator-app] [--create]
       node deployment/reset-sign-in.mjs CONFIG USERNAME --withdraw`;
let given;
try {
  given = parseArgs({
    allowPositionals: true,
    options: {
      "authenticator-app": { type: "boolean", default: false },
      create: { type: "boolean", default: false },
      withdraw: { type: "boolean", default: false },
    },
  });
} catch {
  given = undefined;
}
const [configuration, username, ...surplus] = given?.positionals ?? [];
const { "authenticator-app": authenticatorApp, create, withdraw } = given?.values ?? {};
if (!username || surplus.length > 0 || (withdraw && (authenticatorApp || create))) {
  console.error(usage);
  process.exit(2);
}

const issued = ["password", oneTimeCredentialType];

const work = async ({ admin, compose, issuer }) => {
  const find = async () =>
    (await admin("GET", `/users?username=${encodeURIComponent(username)}&exact=true`))[0];

  // With today's realm a password alone could be enough once the factors are gone.
  await requireStrictSignIn(admin);

  let person = await find();
  if (person === undefined && create) {
    await admin("POST", "/users", { username, enabled: false });
    person = await find();
    console.log(`Created the provider account ${username}, still disabled.`);
  }
  if (person === undefined) {
    throw new Error(
      `The provider has no account ${username}.${withdraw ? "" : " Add --create for a new person."}`,
    );
  }
  const account = `/users/${person.id}`;
  const change = async (values) =>
    admin("PUT", account, { ...(await admin("GET", account)), ...values });
  const credentials = () => admin("GET", `${account}/credentials`);
  const types = async () => (await credentials()).map(({ type }) => type).toSorted();
  const remove = async (kinds) => {
    for (const { id, type } of await credentials()) {
      if (kinds === undefined || kinds.includes(type)) {
        await admin("DELETE", `${account}/credentials/${id}`);
      }
    }
  };
  const file = path.join(configuration, `sign-in-${person.id}.txt`);

  if (withdraw) {
    if ((await types()).some((type) => factorTypes.includes(type))) {
      throw new Error(
        `${username} has already set up a sign-in, so there is nothing to withdraw. Nothing was changed.`,
      );
    }
    await change({ enabled: false });
    await remove(issued);
    await admin("POST", `${account}/logout`);
    rmSync(file, { force: true });
    console.log(
      `The password and the one-time code of ${username} no longer work, and the provider account is disabled.`,
    );
    return;
  }

  await change({ enabled: false });
  console.log(`Disabled the provider account ${username}.`);
  await remove();
  await admin("POST", `${account}/logout`);
  console.log("Removed its password and factors, and ended its sessions at the provider.");

  // After the provider's sessions, because one still open there could renew old tokens.
  const ended = await compose([
    ...["run", "--rm", "--no-deps", "-T", "administration", "end-access"],
    ...["--issuer", issuer, "--subject", person.id],
  ]);
  const answer = /^\{.*\}$/mu.exec(ended.stdout)?.[0] ?? "{}";
  const { kind, fault } = JSON.parse(answer);
  if (kind === "ACCESS_ENDED") console.log("Ended the access it had to ClaimGrind.");
  else if (fault === "PERSON_NOT_FOUND") console.log("ClaimGrind has no account for it yet.");
  else {
    throw new Error(
      `ClaimGrind did not end the person's access (${ended.status}).\n${ended.stdout}${ended.stderr}`,
    );
  }

  const enrolment = authenticatorApp ? "CONFIGURE_TOTP" : "webauthn-register-passwordless";
  const requiredActions = ["UPDATE_PASSWORD", enrolment];
  // Long and random, so that it meets every password policy that asks for length alone.
  const password = randomBytes(24).toString("hex");
  const code = newOneTimeCode();
  await change({
    requiredActions,
    credentials: [{ type: "password", value: password, temporary: true }, oneTimeCredential(code)],
  });
  await admin("DELETE", `/attack-detection/brute-force/users/${person.id}`);

  const temporary = `${file}.${process.pid}.tmp`;
  writeFileSync(
    temporary,
    `Username: ${person.username}\nTemporary password: ${password}\nOne-time code: ${code}\n`,
    { mode: 0o600, flag: "wx" },
  );
  renameSync(temporary, file);

  // Everything is read back while the account is still closed.
  await requireStrictSignIn(admin);
  const held = await types();
  const now = await admin("GET", account);
  const sessions = await admin("GET", `${account}/sessions`);
  for (const [satisfied, fault] of [
    [now.enabled === false, "is enabled"],
    [JSON.stringify(held) === JSON.stringify(issued.toSorted()), `holds ${held.join(", ")}`],
    [
      JSON.stringify(now.requiredActions.toSorted()) === JSON.stringify(requiredActions.toSorted()),
      `is asked for ${now.requiredActions.join(", ")}`,
    ],
    [sessions.length === 0, "still has a session"],
  ]) {
    if (!satisfied) throw new Error(`The provider account ${fault}, which was not expected.`);
  }
  await change({ enabled: true });
  const profile = now.email && now.firstName && now.lastName;
  console.log(
    `${username} can sign in with the temporary password and the one-time code in ${file}. The provider then asks for a new password and ${authenticatorApp ? "an authenticator app" : "a passkey"}${profile ? "" : ", and for the email address and name that the account lacks"}. ClaimGrind opens after a second sign-in with it. Hand the file over protected and delete it: neither expires until it is used. To cancel them, run this with --withdraw.`,
  );
};

await administerIdentity(
  configuration,
  withdraw
    ? "Nothing more was changed. Run this again to finish."
    : "The reset is not finished. If the provider account was disabled above, it stays so until you run this again.",
  work,
);

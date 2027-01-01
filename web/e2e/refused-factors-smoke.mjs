// Requires the evaluation provider to refuse the authenticator codes and passkey answers that the
// realm's settings are there to stop. Playwright's virtual passkey gives only good answers, so the
// factors here are synthetic, and no browser takes part. Each refused answer differs in one thing
// from one that is accepted here. The provider's own record tells the refusals apart: its pages say
// the same for a wrong code and for a locked account. An interrupted run leaves its people and their
// failed sign-ins recorded.
// Usage: refused-factors-smoke.mjs CONFIG PROVIDER
import { randomBytes } from "node:crypto";
import { expect, request } from "@playwright/test";
import { administerIdentity } from "../../deployment/identity-administration.mjs";
import { cliAuthorization, cliRedirect, formAction } from "./identity-sign-in.mjs";
import { newAuthenticator, newPasskey, stepLength } from "./synthetic-factors.mjs";

const [configuration, provider] = process.argv.slice(2);
if (provider === undefined) {
  throw new Error("Supply the configuration directory and the provider.");
}

const pause = (milliseconds) =>
  new Promise((resume) => {
    setTimeout(resume, milliseconds);
  });

const inNewBrowser = async (work) => {
  const context = await request.newContext({ ignoreHTTPSErrors: true, maxRedirects: 0 });
  try {
    return await work(context);
  } finally {
    await context.dispose();
  }
};

// Follows the provider's redirects, up to the one that hands the client its code.
const settle = async (context, first) => {
  let answer = first;
  for (let followed = 0; followed < 5; followed += 1) {
    const { location } = answer.headers();
    if (location === undefined) {
      return { signedIn: false, page: await answer.text() };
    }
    const next = new URL(location, provider);
    if (next.origin === new URL(cliRedirect).origin) {
      return { signedIn: next.searchParams.has("code"), page: "" };
    }
    answer = await context.get(next.href);
  }
  throw new Error("The provider redirects without an end.");
};

const send = async (context, page, form, fields) =>
  settle(context, await context.post(formAction(page, form), { form: fields }));

const openSignIn = async (context) =>
  settle(context, await context.get(cliAuthorization(provider)));

const passPassword = async (context, { username, password }) => {
  const { page } = await openSignIn(context);
  return send(context, page, "kc-form-login", { username, password });
};

const sendCode = (context, page, otp) => send(context, page, "kc-otp-login-form", { otp });

const signInWithCode = (person, code) =>
  inNewBrowser(async (context) => {
    const { page } = await passPassword(context, person);
    return sendCode(context, page, code);
  });

const written = (page, pattern) => {
  const value = pattern.exec(page)?.[1];
  if (value === undefined) {
    throw new Error(`The provider's page has nothing like ${pattern}.`);
  }
  return value;
};

const signInWithPasskey = (person, passkey, difference) =>
  inNewBrowser(async (context) => {
    const { page: login } = await openSignIn(context);
    const { page } = await send(context, login, "claimgrind-passkey", {
      authenticationExecution: written(login, /name="authenticationExecution" value="([^"]+)"/u),
    });
    const asked = {
      challenge: written(page, /challenge\s*:\s*"([^"]+)"/u),
      rpId: written(page, /rpId\s*:\s*"([^"]+)"/u),
    };
    return send(
      context,
      page,
      "webauth",
      passkey.answer(asked, person, { origin: provider, ...difference }),
    );
  });

// Each attempt's outcome, with what the provider recorded about it and about nothing else.
const watchRefusals = async (admin) => {
  const seen = new Set();
  const recorded = async () => {
    const found = await admin("GET", "/events?type=LOGIN_ERROR&max=1000");
    const added = found.filter(({ id }) => !seen.has(id));
    for (const { id } of added) {
      seen.add(id);
    }
    return added;
  };
  await recorded();
  return {
    accepts: async (what, attempt) => {
      const { signedIn } = await attempt;
      expect(await recorded(), what).toEqual([]);
      expect(signedIn, what).toBe(true);
    },
    refuses: async (what, attempt, reason) => {
      const { signedIn, page } = await attempt;
      expect(signedIn, what).toBe(false);
      expect(await recorded(), what).toEqual([expect.objectContaining(reason)]);
      return page;
    },
  };
};

// Keycloak may count a failure after it has answered. Two that it counts within a second lock the
// account whatever their number, so the next one waits until this one is counted, and a while more.
const countedFailures = async (admin, person, numFailures) => {
  const failures = `/attack-detection/brute-force/users/${person.id}`;
  let state;
  await expect
    .poll(
      async () => {
        state = await admin("GET", failures);
        return state.numFailures;
      },
      { message: `failure ${numFailures} is counted`, timeout: 15_000 },
    )
    .toBe(numFailures);
  await pause(1_500);
  return state;
};
const wrong = { error: "invalid_user_credentials" };
const passkeyError = (key) => ({
  ...wrong,
  details: expect.objectContaining({ web_authn_authentication_error: key }),
});

const codesWorkOnce = async ({ accepts, refuses }, admin, createPerson, clock) => {
  const authenticator = newAuthenticator(clock());
  const person = await createPerson("codes", [authenticator.credential]);
  // Early in a step, so that the step before it is still the last one.
  while (clock() % stepLength < 1_000 || clock() % stepLength > 10_000) {
    await pause(200);
  }
  const present = Math.floor(clock() / stepLength);
  const attempt = (step) => signInWithCode(person, authenticator.code(step));
  await accepts("the code that just ended", attempt(present - 1));
  await accepts("the present code", attempt(present));
  await refuses("the present code again", attempt(present), wrong);
  await countedFailures(admin, person, 1);
  await refuses("a code that ended a step earlier", attempt(present - 2), wrong);
  expect(Math.floor(clock() / stepLength), "the step in which it was refused").toBe(present);
  await countedFailures(admin, person, 2);
  await accepts("the next code", attempt(present + 1));
};

const guessingEnds = async ({ accepts, refuses }, admin, createPerson, clock) => {
  const authenticator = newAuthenticator(clock());
  const passkey = newPasskey();
  const person = await createPerson("guessed", [authenticator.credential, passkey.credential]);
  await inNewBrowser(async (context) => {
    let { page } = await passPassword(context, person);
    for (let guess = 1; guess <= 10; guess += 1) {
      page = await refuses(
        `guess ${guess}`,
        sendCode(context, page, authenticator.wrongCode),
        wrong,
      );
      const { disabled, numTemporaryLockouts } = await countedFailures(admin, person, guess);
      // A lock for two failures in quick succession would count no temporary lockout.
      expect({ disabled, numTemporaryLockouts }, `after guess ${guess}`).toEqual(
        guess < 10
          ? { disabled: false, numTemporaryLockouts: 0 }
          : { disabled: true, numTemporaryLockouts: 1 },
      );
    }
    const code = authenticator.code(Math.floor(clock() / stepLength));
    page = await refuses("the right code while locked", sendCode(context, page, code), {
      error: "user_temporarily_disabled",
      // Only the step that asks for the code names the authenticator.
      details: expect.objectContaining({ selected_credential_id: expect.any(String) }),
    });
    await accepts("a passkey while locked", signInWithPasskey(person, passkey));
    await admin("DELETE", `/attack-detection/brute-force/users/${person.id}`);
    await accepts("the same code once unlocked", sendCode(context, page, code));
  });
};

const passkeysProveThePerson = async ({ accepts, refuses }, admin, createPerson) => {
  const passkey = newPasskey();
  const person = await createPerson("passkey", [passkey.credential]);
  const account = `/users/${person.id}`;
  const enable = async (enabled) =>
    admin("PUT", account, { ...(await admin("GET", account)), enabled });
  await accepts("a passkey", signInWithPasskey(person, passkey));
  await accepts("a passkey that counts nothing", signInWithPasskey(person, passkey));
  await refuses(
    "a passkey that did not verify the person",
    signInWithPasskey(person, passkey, { verified: false }),
    passkeyError("webauthn-error-user-not-verified"),
  );
  await refuses(
    "a passkey used at another address",
    signInWithPasskey(person, passkey, { origin: "https://elsewhere.test" }),
    passkeyError("webauthn-error-bad-origin"),
  );
  await enable(false);
  await refuses("a passkey of a disabled account", signInWithPasskey(person, passkey), {
    error: "user_disabled",
  });
  await enable(true);
  await accepts("the passkey once enabled", signInWithPasskey(person, passkey));
  const { id } = (await admin("GET", `${account}/credentials`)).find(
    ({ type }) => type === passkey.credential.type,
  );
  await admin("DELETE", `${account}/credentials/${id}`);
  await refuses("a removed passkey", signInWithPasskey(person, passkey), {
    error: "user_not_found",
    details: expect.objectContaining({ public_key_credential_id: passkey.id }),
  });
};

await administerIdentity(
  configuration,
  "The provider was not shown to refuse what it should.",
  async ({ admin, compose }) => {
    const people = [];
    const createPerson = async (name, credentials) => {
      const username = `refused-${name}`;
      const password = randomBytes(24).toString("hex");
      await admin("POST", "/users", {
        username,
        enabled: true,
        email: `${username}@example.test`,
        emailVerified: true,
        firstName: "Synthetic",
        lastName: "Person",
        credentials: [{ type: "password", value: password }, ...credentials],
      });
      const [{ id }] = await admin("GET", `/users?username=${username}&exact=true`);
      people.push(id);
      return { id, username, password };
    };
    // Codes follow the provider's clock, which a virtual machine can keep apart from this one.
    const { stdout } = await compose(["exec", "-T", "identity", "date", "+%s%3N"]);
    const ahead = Number(stdout) - Date.now();
    expect(Number.isFinite(ahead) && stdout.trim() !== "", "the provider's clock").toBe(true);
    const clock = () => Date.now() + ahead;

    const recording = await admin("GET", "/events/config");
    await admin("PUT", "/events/config", {
      ...recording,
      enabledEventTypes: [...recording.enabledEventTypes, "LOGIN_ERROR"],
    });
    try {
      const watch = await watchRefusals(admin);
      await codesWorkOnce(watch, admin, createPerson, clock);
      await guessingEnds(watch, admin, createPerson, clock);
      await passkeysProveThePerson(watch, admin, createPerson);
    } finally {
      await admin("PUT", "/events/config", recording);
      for (const id of people) {
        await admin("DELETE", `/users/${id}`);
      }
    }
  },
);

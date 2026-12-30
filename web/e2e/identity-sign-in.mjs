// Completes the evaluation owner's sign-in at the local identity provider, as a person with a
// password manager and an authenticator app would. The first sign-in uses the generated password and
// one-time code, replaces the password and enrols TOTP; it proves no second factor, so ClaimGrind
// opens after the next one. The new password and the secret are kept beside the configuration's other
// private files (mode 0600), so later sign-ins in this or another process use the current ones.
import { createHash, createHmac, randomBytes } from "node:crypto";
import { existsSync, readFileSync, renameSync, writeFileSync } from "node:fs";
import path from "node:path";
import { passkeyContext, requireVirtualPasskey } from "./virtual-passkey.mjs";

const files = (configuration) => ({
  password: path.join(configuration, "owner-login.password"),
  code: path.join(configuration, "owner-login.code"),
  secret: path.join(configuration, "owner-totp.secret"),
  step: path.join(configuration, "owner-totp.step"),
});

const replace = (file, contents) => {
  const temporary = `${file}.${process.pid}.tmp`;
  writeFileSync(temporary, contents, { mode: 0o600, flag: "wx" });
  renameSync(temporary, file);
};

// RFC 6238 as the realm declares it: HMAC-SHA1, 6 digits, 30 second steps.
export const totp = (secret, step) => {
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(step));
  const digest = createHmac("sha1", secret).update(counter).digest();
  const offset = digest[digest.length - 1] & 0x0f;
  return String((digest.readUInt32BE(offset) & 0x7fffffff) % 1_000_000).padStart(6, "0");
};

// Keycloak refuses a code it already accepted, so each sign-in waits for an unused step.
const freshCode = async (configuration, secret) => {
  const { step } = files(configuration);
  const used = existsSync(step) ? Number(readFileSync(step, "utf8")) : -1;
  let current = Math.floor(Date.now() / 30_000);
  while (current <= used) {
    await new Promise((resolveDelay) => {
      setTimeout(resolveDelay, 1_000);
    });
    current = Math.floor(Date.now() / 30_000);
  }
  replace(step, `${current}\n`);
  return totp(secret, current);
};

/** Where the form `id` of a page of the provider sends its fields. */
export const formAction = (page, id) => {
  const action = new RegExp(`<form[^>]*id="${id}"[^>]*action="([^"]+)"`, "u").exec(page)?.[1];
  if (action === undefined) {
    throw new Error(`The provider showed no form ${id}.`);
  }
  return action.replaceAll("&amp;", "&");
};

const visible = async (locator) => (await locator.count()) > 0 && locator.first().isVisible();

const submit = (page, button) =>
  Promise.all([page.waitForEvent("load"), page.locator(button).click()]);

// Nobody should have to scroll sideways, on a phone either.
const requireFit = async (page, name) => {
  const beyond = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
  if (beyond > 0) {
    throw new Error(`The provider's page for ${name} is ${beyond} pixels too wide.`);
  }
};

// Answers the provider's pages until `done(url)`. `steps` are the pages this sign-in may show, each
// with what a person does there; the names of those that were shown are returned.
const answerPages = async (page, steps, done) => {
  const shown = [];
  await requireVirtualPasskey(page);
  for (let attempt = 0; attempt < 20; attempt += 1) {
    await page.waitForLoadState("domcontentloaded");
    if (done(new URL(page.url()))) {
      return shown;
    }
    let current;
    for (const step of steps) {
      if (await visible(page.locator(step.field))) {
        current = step;
        break;
      }
    }
    if (current === undefined) {
      await page.waitForTimeout(500);
    } else if (shown.includes(current.name)) {
      throw new Error(`The provider did not accept ${current.name}.`);
    } else {
      shown.push(current.name);
      await requireFit(page, current.name);
      await current.answer();
    }
  }
  throw new Error(`The sign-in did not end. The provider showed ${shown.join(", ") || "nothing"}.`);
};

const passwordStep = (page, username, password) => ({
  name: "the password",
  field: "#password",
  answer: async () => {
    await page.locator("#username").fill(username);
    await page.locator("#password").fill(password);
    await submit(page, "#kc-login");
  },
});

const codeStep = (page, code) => ({
  name: "the one-time code",
  field: "#recoveryCodeInput",
  answer: async () => {
    await page.locator("#recoveryCodeInput").fill(code);
    await submit(page, "#kc-login");
  },
});

const newPasswordStep = (page, keep) => ({
  name: "a new password",
  field: "#password-new",
  answer: async () => {
    const replacement = randomBytes(24).toString("hex");
    await page.locator("#password-new").fill(replacement);
    await page.locator("#password-confirm").fill(replacement);
    await submit(page, "#kc-submit");
    keep(replacement);
  },
});

const requireSteps = (shown, expected) => {
  if (shown.join() !== expected.join()) {
    throw new Error(`The sign-in asked for ${shown.join(", ")}, not ${expected.join(", ")}.`);
  }
};

export const ownerEnrolled = (configuration) => existsSync(files(configuration).secret);

/** The owner's first sign-in, from the provider's login form until `done(url)`. */
export const enrolOwner = async (page, configuration, done) => {
  const paths = files(configuration);
  const steps = [
    passwordStep(page, "owner", readFileSync(paths.password, "utf8").trim()),
    codeStep(page, readFileSync(paths.code, "utf8").trim()),
    newPasswordStep(page, (replacement) => {
      replace(paths.password, `${replacement}\n`);
    }),
    {
      name: "an authenticator",
      field: "#kc-totp-settings-form",
      answer: async () => {
        const secret = await page.locator("#totpSecret").inputValue();
        replace(paths.secret, secret);
        await page.locator("#totp").fill(await freshCode(configuration, secret));
        await page.locator("#userLabel").fill("Evaluation authenticator");
        await submit(page, "#saveTOTPBtn");
      },
    },
  ];
  const shown = await answerPages(page, steps, done);
  // The provider orders the actions it still asks for.
  requireSteps(shown.toSorted(), steps.map(({ name }) => name).toSorted());
};

/** Signs the enrolled owner in with the password and the authenticator, until `done(url)`. */
export const signInOwner = async (page, configuration, done) => {
  if (!ownerEnrolled(configuration)) {
    throw new Error("The owner has no authenticator yet; enrolOwner comes first.");
  }
  const paths = files(configuration);
  const steps = [
    passwordStep(page, "owner", readFileSync(paths.password, "utf8").trim()),
    {
      name: "an authenticator code",
      field: "#otp",
      answer: async () => {
        const secret = readFileSync(paths.secret, "utf8");
        await page.locator("#otp").fill(await freshCode(configuration, secret));
        await submit(page, "#kc-login");
      },
    },
  ];
  requireSteps(
    await answerPages(page, steps, done),
    steps.map(({ name }) => name),
  );
};

/** Signs the enrolled owner in with the password and an operator's one-time code, until `done(url)`. */
export const signInOwnerWithCode = async (page, configuration, code, done) => {
  const choice = "[role=button]:has-text('One-time code')";
  const steps = [
    passwordStep(page, "owner", readFileSync(files(configuration).password, "utf8").trim()),
    codeStep(page, code),
    // The provider asks for the authenticator first and offers the code as another way.
    { name: "the choice of factor", field: choice, answer: () => submit(page, choice) },
    {
      name: "another way",
      field: "#try-another-way",
      answer: () => submit(page, "#try-another-way"),
    },
  ];
  const shown = await answerPages(page, steps, done);
  requireSteps(shown.toSorted(), steps.map(({ name }) => name).toSorted());
};

/**
 * The first sign-in of someone whom reset-sign-in.mjs --create gave `password` and `code`: it
 * registers a passkey on the page's virtual device. Returns the password it set.
 */
export const enrolPasskey = async (page, { username, password, code }, done) => {
  let current;
  const steps = [
    passwordStep(page, username, password),
    codeStep(page, code),
    newPasswordStep(page, (replacement) => {
      current = replacement;
    }),
    {
      name: "a new passkey",
      field: "#registerWebAuthn",
      answer: async () => {
        // The page asks for the passkey's label.
        page.once("dialog", (dialog) => void dialog.accept("Synthetic passkey"));
        await submit(page, "#registerWebAuthn");
      },
    },
    {
      // The script creates an account without these.
      name: "an email address and a name",
      field: "#email",
      answer: async () => {
        await page.locator("#email").fill(`${username}@example.test`);
        await page.locator("#firstName").fill("Synthetic");
        await page.locator("#lastName").fill("Person");
        await submit(page, "#kc-submit");
      },
    },
  ];
  const shown = await answerPages(page, steps, done);
  requireSteps(shown.toSorted(), steps.map(({ name }) => name).toSorted());
  return current;
};

/** Signs in with the passkey on the page's virtual device, until `done(url)`. */
export const signInWithPasskey = async (page, done) => {
  const steps = ["#claimgrind-passkey-button", "#authenticateWebAuthnButton"].map((button) => ({
    name: button,
    field: button,
    answer: () => submit(page, button),
  }));
  requireSteps(
    await answerPages(page, steps, done),
    steps.map(({ name }) => name),
  );
};

/** Signs in with a password alone, which the declared realm lets nobody do. */
export const signInWithPasswordAlone = async (page, { username, password }, done) => {
  requireSteps(await answerPages(page, [passwordStep(page, username, password)], done), [
    "the password",
  ]);
};

/** What the provider shows after a password alone; it must not be the end of the sign-in. */
export const refusePasswordAlone = async (page, { username, password }, done) => {
  await requireVirtualPasskey(page);
  await passwordStep(page, username, password).answer();
  if (done(new URL(page.url()))) {
    throw new Error("The provider let a password alone complete a sign-in.");
  }
};

const authorization = (provider, client, redirect, parameters) => {
  const address = new URL("/realms/claimgrind/protocol/openid-connect/auth", provider);
  address.search = new URLSearchParams({
    client_id: client,
    redirect_uri: redirect,
    response_type: "code",
    scope: "openid",
    code_challenge: createHash("sha256").update(randomBytes(32)).digest("base64url"),
    code_challenge_method: "S256",
    state: randomBytes(16).toString("base64url"),
    ...parameters,
  }).toString();
  return address.href;
};

/** An address that signs in through the CLI client and ends at its unused loopback receiver. */
export const cliRedirect = "http://127.0.0.1:9";
export const cliAuthorization = (provider, parameters = {}) =>
  authorization(provider, "claimgrind-cli", cliRedirect, parameters);

/** The client whose sign-in approves one command. */
export const approvalClient = "claimgrind-cli-approval";

const cliExchange = async (context, provider, client, form) => {
  const answer = await context.request.post(
    new URL("/realms/claimgrind/protocol/openid-connect/token", provider).href,
    { form: { client_id: client, ...form } },
  );
  return { status: answer.status(), ...(await answer.json()) };
};

/**
 * The tokens of a client of the command line from one sign-in, which `signIn(page, done)` completes.
 */
export const cliTokens = async (
  context,
  provider,
  signIn,
  { client = "claimgrind-cli", ...parameters } = {},
) => {
  const verifier = randomBytes(32).toString("base64url");
  const page = await context.newPage();
  try {
    let landed;
    page.on("request", (request) => {
      if (request.url().startsWith(`${cliRedirect}/?`)) {
        landed ??= new URL(request.url());
      }
    });
    const code_challenge = createHash("sha256").update(verifier).digest("base64url");
    await page.goto(
      authorization(provider, client, cliRedirect, { ...parameters, code_challenge }),
    );
    await signIn(page, () => landed !== undefined);
    return await cliExchange(context, provider, client, {
      grant_type: "authorization_code",
      code: landed.searchParams.get("code"),
      code_verifier: verifier,
      redirect_uri: cliRedirect,
    });
  } finally {
    await page.close();
  }
};

export const refreshedCliTokens = (context, provider, { refresh_token }) =>
  cliExchange(context, provider, "claimgrind-cli", {
    grant_type: "refresh_token",
    refresh_token,
  });

const clients = (origin) => [
  ["claimgrind-cli", cliRedirect],
  [approvalClient, cliRedirect],
  ["claimgrind-web", `${origin}/signin-oidc`],
  ["claimgrind-web-approval", `${origin}/signin-approval`],
];

/**
 * The ClaimGrind clients that get a code from the session `context` holds at the provider when the
 * address does not ask for a new authentication, or asks for none. Every other client must be
 * answered with the login form, or with login_required.
 */
export const clientsReusingSession = async (context, provider, origin) => {
  const reusing = [];
  for (const [client, redirect] of clients(origin)) {
    for (const parameters of [{}, { prompt: "none" }]) {
      const answer = await context.request.get(
        authorization(provider, client, redirect, parameters),
        { maxRedirects: 0 },
      );
      const landed = new URL(answer.headers().location ?? provider).searchParams;
      const refused =
        parameters.prompt === "none"
          ? landed.get("error") === "login_required"
          : answer.status() === 200 && (await answer.text()).includes('id="password"');
      if (landed.has("code")) {
        reusing.push(client);
      } else if (!refused) {
        throw new Error(`The provider gave ${client} neither a code nor its login form.`);
      }
    }
  }
  return [...new Set(reusing)];
};

/** The ClaimGrind clients that may request a refresh token which outlives the provider's session. */
export const clientsOfferingOfflineTokens = async (context, provider, origin) => {
  const offering = [];
  for (const [client, redirect] of clients(origin)) {
    const answer = await context.request.get(
      authorization(provider, client, redirect, { scope: "openid offline_access" }),
      { maxRedirects: 0 },
    );
    const landed = new URL(answer.headers().location ?? provider).searchParams;
    if (landed.get("error") !== "invalid_scope") {
      if (!landed.has("code") && answer.status() !== 200) {
        throw new Error(
          `The provider gave ${client} neither a code, its login form nor invalid_scope.`,
        );
      }
      offering.push(client);
    }
  }
  return offering;
};

/** Proves that the provider no longer accepts the password the first sign-in replaced. */
export const verifyReplacedPassword = async (browser, provider, replaced) => {
  const context = await passkeyContext(browser, { ignoreHTTPSErrors: true });
  try {
    const page = await context.newPage();
    await page.goto(cliAuthorization(provider));
    await page.locator("#username").fill("owner");
    await page.locator("#password").fill(replaced);
    await Promise.all([page.waitForEvent("load"), page.locator("#kc-login").click()]);
    if (!(await visible(page.locator("#password")))) {
      throw new Error("The provider still accepts the password the first sign-in replaced.");
    }
  } finally {
    await context.close();
  }
};

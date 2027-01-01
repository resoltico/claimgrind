// One evaluation deployment from its configuration to its removal: the owner signs in for the first time and
// records a case, the services restart with a new database container, and the session, the case and the
// provider's pages are still there.
import { readFileSync } from "node:fs";
import path from "node:path";
import process from "node:process";
import { chromium, expect } from "@playwright/test";
import {
  expectImportConsumed,
  otherRealmName,
  verifyOtherRealm,
  writeOtherRealm,
} from "./another-realm.mjs";
import { verifyCliSignIn } from "./cli-client-sign-in.mjs";
import { enrolOwner, signInOwner } from "./identity-sign-in.mjs";
import {
  action,
  awaitIdentity,
  awaitReady,
  cleanup,
  command,
  compose,
  configuration,
  configure,
  progress,
  qualifyIdentityMemory,
  recordFailure,
  rejectUnstartedIdentity,
  root,
} from "./owned-deployment.mjs";
import { verifyProviderTheme } from "./provider-pages.mjs";
import { verifyWebMark } from "./rendered-mark.mjs";
import { passkeyContext } from "./virtual-passkey.mjs";

const { consumerContractIdentity, presentationLanguages, presentationPseudolanguage } =
  await import(path.join(root, "contracts/client.ts"));
const { operationId } = await import(path.join(root, "web/src/operation/operationId.ts"));
const businessZone = "Europe/Riga";
const payload = (response) => {
  if (response.status() !== 200) {
    throw new Error("Unexpected owned service status.");
  }
  return response.json();
};
const session = async (context, origin, fingerprint) => {
  const value = await payload(
    await context.request.get(`${origin}/api/session`, {
      headers: { "ClaimGrind-Contract": fingerprint },
    }),
  );
  if (
    value.outcome.kind !== "SUCCEEDED" ||
    !value.outcome.data.authenticated ||
    !value.outcome.data.antiforgeryToken
  ) {
    throw new Error("Owned session was not authenticated.");
  }
  return value.outcome.data.antiforgeryToken;
};
const post = (context, origin, endpoint, fingerprint, csrf) =>
  context.request.post(`${origin}/api/${endpoint}`, {
    headers: {
      "ClaimGrind-Contract": fingerprint,
      "X-ClaimGrind-Antiforgery": csrf,
      Origin: origin,
    },
    data: {},
  });
const owner = async (context, origin, fingerprint, csrf) => {
  const value = await payload(await post(context, origin, "context", fingerprint, csrf));
  if (
    value.outcome.kind !== "SUCCEEDED" ||
    value.outcome.data.requester.kind !== "ACTIVE" ||
    !value.outcome.data.requester.capabilities.includes("MANAGE_ACCESS") ||
    !value.outcome.data.requester.capabilities.includes("REGISTER") ||
    !value.outcome.data.requester.capabilities.includes("RECORD_PAYMENT") ||
    !value.outcome.data.requester.capabilities.includes("STEWARD") ||
    value.outcome.data.requester.self.displayName.kind !== "NAMED" ||
    value.outcome.data.requester.self.displayName.value !== "Authored deployment owner"
  ) {
    throw new Error("Fresh owner people was not initialized with its evaluation roles.");
  }
  return value.outcome.data.requester;
};
const login = async (context, origin, provider) => {
  const page = await context.newPage();
  const preferences = {
    version: 1,
    language: "ar",
    displayLocale: "de-DE",
    mode: "system",
    accent: "blue",
  };
  await page.addInitScript(
    ({ appOrigin, preferred }) => {
      if (
        location.origin === appOrigin &&
        localStorage.getItem("claimgrind.presentation.v1") === null
      ) {
        localStorage.setItem("claimgrind.presentation.v1", JSON.stringify(preferred));
      }
    },
    { appOrigin: origin, preferred: preferences },
  );
  const challenge = page.waitForRequest((request) =>
    new URL(request.url()).pathname.endsWith("/protocol/openid-connect/auth"),
  );
  const loginHint = page.waitForRequest(
    (request) => new URL(request.url()).pathname === "/auth/login",
  );
  await page.goto(`${origin}/cases`);
  expect(new URL((await loginHint).url()).searchParams.get("language")).toBe("ar");
  const authorization = new URL((await challenge).url());
  expect(authorization.origin).toBe(provider);
  expect(authorization.searchParams.has("request_uri")).toBe(true);
  await page.waitForURL((url) => url.origin === provider);
  await expect(page.locator("html")).toHaveAttribute("lang", "ar");
  const selection = page.locator("#login-select-toggle");
  await expect(selection.locator("option")).toHaveCount(9);
  const latvian = await selection
    .locator("option")
    .evaluateAll((options) =>
      options
        .map((option) => option.value)
        .find((value) => new URL(value, location.origin).searchParams.get("kc_locale") === "lv"),
    );
  if (latvian === undefined) {
    throw new Error("The provider must offer an explicit Latvian locale.");
  }
  await selection.selectOption(latvian);
  await expect(page.locator("html")).toHaveAttribute("lang", "lv");
  process.stdout.write(
    "An Arabic app hint reached the provider through PAR. Explicit Latvian took precedence.\n",
  );
  await page.locator("#username").fill("owner");
  await page.locator("#password").fill("intentionally-wrong-synthetic-password");
  await page.locator("#kc-login").click();
  await expect(page.locator("#password")).toBeVisible();
  const denied = await payload(
    await context.request.get(`${origin}/api/session`, {
      headers: { "ClaimGrind-Contract": consumerContractIdentity },
    }),
  );
  if (denied.outcome.kind !== "SUCCEEDED" || denied.outcome.data.authenticated) {
    throw new Error("The wrong synthetic credentials must leave the browser signed out.");
  }
  process.stdout.write("The provider refused the wrong synthetic credentials.\n");
  try {
    await signInOwner(
      page,
      configuration,
      (url) => url.origin === origin && ["/", "/people", "/cases"].includes(url.pathname),
    );
    await expect(page.locator("html")).toHaveAttribute("lang", "ar");
    expect(
      await page.evaluate(() => JSON.parse(localStorage.getItem("claimgrind.presentation.v1"))),
    ).toEqual(preferences);
  } finally {
    await page.close();
  }
};
/** The case holds what this script entered, as the owner reads it. */
const verifyRecordedCase = async (submit, { operationId: caseId, inputs }, caseReference) => {
  const reply = await payload(await submit("case.get", { target: { kind: "ID", caseId } }));
  expect(reply.outcome.kind).toBe("SUCCEEDED");
  const { data } = reply.outcome;
  expect({
    revision: data.revision,
    reference: data.caseReference,
    state: data.state.kind,
  }).toEqual({ revision: 1, reference: caseReference, state: "ACTIVE" });
  expect(data.state.fields.registration).toMatchObject({
    incidentDate: inputs["field:incidentDate"],
    receivedDate: inputs["field:receivedDate"],
    incidentCountry: inputs["field:incidentCountry"],
    claimedAmount: inputs["field:claimedAmount"],
    claimedCurrency: inputs["field:claimedCurrency"],
  });
  expect(data.parties.map(({ content }) => ({ role: content.role, name: content.name }))).toEqual(
    inputs["input:parties"].map((party) => ({
      role: party["input:partyRole"],
      name: party["input:partyName"],
    })),
  );
};
const qualify = async (origin, provider, ca) => {
  const fingerprint = consumerContractIdentity;
  if (!/^[0-9a-f]{64}$/u.test(fingerprint)) {
    throw new Error("Invalid generated consumer-contract identity.");
  }
  const browser = await chromium.launch({ headless: true });
  try {
    // Only this synthetic browser ignores fixture certificates. Readiness verifies the explicit CA and hostnames.
    const languages = presentationLanguages.filter(
      (language) => language !== presentationPseudolanguage,
    );
    await verifyProviderTheme(browser, origin, provider, languages);
    // The owner's first sign-in replaces the password and enrols the authenticator app; later ones use both.
    await verifyCliSignIn(browser, provider, (page, arrived) =>
      enrolOwner(page, configuration, arrived),
    );
    await verifyOtherRealm(browser, origin, provider);
    const context = await passkeyContext(browser, { ignoreHTTPSErrors: true });
    await login(context, origin, provider);
    await verifyWebMark(context, origin);
    progress("owner-context");
    const csrf = await session(context, origin, fingerprint);
    const dateFormat = new Intl.DateTimeFormat("sv-SE", { timeZone: businessZone });
    const before = dateFormat.format(new Date());
    const requester = await owner(context, origin, fingerprint, csrf);
    expect([before, dateFormat.format(new Date())]).toContain(requester.businessDate);
    const opening = requester.offers.find((offer) => offer.kind === "case.open");
    expect(opening).toBeDefined();
    expect(opening.editable).not.toContain("field:caseReference");
    progress("first-case");
    const input = {
      operationId: operationId(),
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: {
        "field:incidentDate": requester.businessDate,
        "field:receivedDate": requester.businessDate,
        "field:incidentCountry": "LV",
        "input:parties": [
          {
            "input:partyRole": "CLAIMANT",
            "input:partyName": "Synthetic deployment claimant",
          },
          {
            "input:partyRole": "INSURER",
            "input:partyName": "Synthetic deployment insurer",
          },
        ],
        "field:claimedAmount": "100",
        "field:claimedCurrency": "EUR",
      },
    };
    const submit = (endpoint, submission) =>
      context.request.post(`${origin}/api/${endpoint}`, {
        headers: {
          "ClaimGrind-Contract": fingerprint,
          "ClaimGrind-Installation": requester.installationId,
          "X-ClaimGrind-Antiforgery": csrf,
          Origin: origin,
        },
        data: submission,
      });
    const write = async (endpoint) => payload(await submit(endpoint, input));
    const preview = (await write("operation.preview")).outcome;
    expect(preview.kind).toBe("REVIEWED");
    expect(preview.data.review.target).toEqual({ kind: "OPENING" });
    for (const reference of ["DEPLOYMENT-001", null]) {
      const denied = await submit("operation.execute", {
        ...input,
        inputs: { ...input.inputs, "field:caseReference": reference },
      });
      expect(denied.status()).toBe(400);
      expect(await denied.json()).toEqual({
        hostFailure: {
          code: "INPUT_INVALID",
          phase: "NOT_STARTED",
          problem: { location: "BODY", pointer: "/inputs", reason: "MEMBER_UNKNOWN" },
        },
      });
    }
    const acceptance = (await write("operation.execute")).outcome;
    expect(acceptance.kind).toBe("ACCEPTED");
    expect(acceptance.data.subject.caseId).toBe(input.operationId);
    expect(acceptance.data.subject.caseReference).toMatch(
      /^CC-[0-9A-HJKMNP-TV-Z]{4}(?:-[0-9A-HJKMNP-TV-Z]{4}){3}-[0-9]{2}$/u,
    );
    progress("restart");
    writeOtherRealm(origin, "Replacement realm import must be skipped");
    // The one-shot import runs again before Keycloak: it must skip the existing realm.
    compose("run", "--rm", "--no-deps", "-T", "identity-import");
    // The database gets a new container on its kept volume, as an updated image does. A restart would keep
    // the old one, and with it a record that was written beside the volume. Its clients stop first.
    compose("stop", "web", "writer");
    compose("stop", "identity", "postgres");
    compose("rm", "--force", "postgres");
    compose("up", "--no-build", "--detach", "--wait", "--wait-timeout", "240");
    expectImportConsumed();
    progress("restart-readiness");
    await awaitReady(origin, ca);
    progress("restart-issuer");
    await awaitReady(provider, ca, "/realms/claimgrind/.well-known/openid-configuration");
    await awaitIdentity();
    progress("restart-login");
    await verifyProviderTheme(browser, origin, provider, languages);
    await verifyOtherRealm(browser, origin, provider);
    process.stdout.write(
      "The imported stock-theme realm retained its existing display name despite a conflicting import file.\n",
    );
    progress("restart-session");
    await owner(context, origin, fingerprint, csrf);
    await session(context, origin, fingerprint);
    progress("restart-case");
    await verifyRecordedCase(submit, input, acceptance.data.subject.caseReference);
    progress("logout");
    await payload(await post(context, origin, "session.logout", fingerprint, csrf));
    const ended = await payload(
      await context.request.get(`${origin}/api/session`, {
        headers: { "ClaimGrind-Contract": fingerprint },
      }),
    );
    if (ended.outcome.data.authenticated) {
      throw new Error("Owned logout retained its session.");
    }
    await context.close();
  } finally {
    await browser.close();
  }
};
let failed = false;
if (action === "cleanup") {
  try {
    cleanup();
  } catch {
    failed = true;
  }
  process.exit(failed ? 1 : 0);
}
try {
  progress("configure");
  const { webPort, identityPort } = await configure("Authored deployment owner", businessZone);
  const origin = `https://claimgrind.localhost:${webPort}`;
  writeOtherRealm(origin, otherRealmName);
  progress("build-and-start");
  command(
    "bash",
    [path.join(root, "eng/source-archive.sh"), path.join(root, "SOURCE.tar.gz")],
    120_000,
  );
  compose("build");
  progress("readiness-negative");
  rejectUnstartedIdentity();
  progress("build-and-start");
  // Administration is profiled: initialize explicitly, then `up` starts only the serving stack.
  compose("run", "--rm", "-T", "administration");
  compose("up", "--no-build", "--detach", "--wait", "--wait-timeout", "240");
  qualifyIdentityMemory();
  expectImportConsumed();
  const ca = readFileSync(path.join(configuration, "ca.pem"));
  await awaitReady(origin, ca);
  const provider = `https://identity.localhost:${identityPort}`;
  await awaitReady(provider, ca, "/realms/claimgrind/.well-known/openid-configuration");
  await awaitIdentity();
  progress("owner-login");
  await qualify(origin, provider, ca);
  progress("qualified");
} catch (error) {
  failed = true;
  recordFailure(error);
} finally {
  try {
    cleanup();
  } catch {
    failed = true;
    process.stderr.write("Fresh deployment cleanup failed for the owned project.\n");
  }
}
process.exitCode = failed ? 1 : 0;

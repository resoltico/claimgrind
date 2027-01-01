// That the check of the provider's texts finds each kind of fault. The image build runs it on the pinned
// Keycloak, whose files are not here (deployment/identity-theme/check-texts.mjs).
import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import { test } from "node:test";
import { importedRealm } from "../deployment/identity-realm.mjs";
import { faultsOf } from "../deployment/identity-theme/check-texts.mjs";
import { otherPages } from "../deployment/identity-theme/reachable-texts.mjs";
import { messagesIn } from "../deployment/identity-theme/texts.mjs";

const messageFiles = new URL("../deployment/identity-theme/messages/", import.meta.url);

test("every language of the realm has its own texts, which name ClaimGrind", () => {
  const files = importedRealm({
    ownerCode: "SYNTHETICCODE",
  }).supportedLocales.map((locale) => `messages_${locale.replace("-", "_")}.properties`);
  assert.deepEqual(readdirSync(messageFiles).toSorted(), files.toSorted());
  for (const file of files) {
    const messages = messagesIn(readFileSync(new URL(file, messageFiles), "utf8"));
    assert.match(messages.get("loginAccountTitle") ?? "", /ClaimGrind/u, file);
    assert.match(messages.get("claimgrindApprovalTitle") ?? "", /ClaimGrind/u, file);
  }
});

test("the realm is set as reachable-texts.mjs assumes", () => {
  const realm = importedRealm({ ownerCode: "SYNTHETICCODE" });
  const assumed = {
    registrationAllowed: false,
    resetPasswordAllowed: false,
    rememberMe: false,
    verifyEmail: false,
    organizationsEnabled: false,
    loginWithEmailAllowed: false,
    webAuthnPolicyPasswordlessPasskeysEnabled: false,
    otpPolicyType: "totp",
    // Absent, so that the provider sends no email and asks no other provider.
    smtpServer: undefined,
    identityProviders: undefined,
  };
  const actual = Object.fromEntries(Object.keys(assumed).map((name) => [name, realm[name]]));
  const advice = "Sort the pages and texts that this setting shows in reachable-texts.mjs.";
  assert.deepEqual(actual, assumed, advice);
  for (const client of realm.clients) {
    assert.notEqual(client.consentRequired, true, `${client.clientId}: ${advice}`);
  }
});

test("the image leaves out device sign-in, as reachable-texts.mjs assumes", () => {
  const image = readFileSync(new URL("../deployment/Dockerfile", import.meta.url), "utf8");
  const disabled = [...image.matchAll(/ --features-disabled=(\S+)/gu)].map(([, names]) => names);
  assert.equal(disabled.length, 1, "One command builds the provider and names what it leaves out.");
  assert.ok(
    disabled[0].split(",").includes("device-flow"),
    "Sort the pages and texts of device sign-in in reachable-texts.mjs.",
  );
  assert.deepEqual(otherPages["the image leaves out device sign-in"], [
    "login-oauth2-device-verify-user-code",
  ]);
});

test("a message file is read as Java reads it", () => {
  const text =
    "# A comment\n\nplain=One = two\n spaced : Three\nlong=Four \\\n    five\ncolon\\:name=\\u0101\\: {0}\n";
  assert.deepEqual(
    [...messagesIn(text)],
    [
      ["plain", "One = two"],
      ["spaced", "Three"],
      ["long", "Four five"],
      ["colon:name", "\u0101: {0}"],
    ],
  );
});

// One page that shows one text of each kind, in English and one other language.
const sound = () => ({
  reachable: {
    pages: ["login"],
    otherPages: { "nobody can register": ["register"] },
    hiddenTexts: { "nobody can register": ["doRegister"] },
    computedTexts: { "kind.name": ["passkey"] },
    raisedTexts: { "a code that is not accepted": ["wrongCode"] },
    namesEverywhere: ["appName"],
  },
  wording: {
    operatorCodeTexts: ["operatorCode"],
    appCodeTexts: ["wrongCode"],
    en: { operatorCode: /one-time/iu, appCode: /app code/iu },
    de: {
      appCode: /app-code/iu,
      operatorCode: /einmal/iu,
      otherSignIn: /login/iu,
      otherPasskey: /schl\u00FCssel/iu,
    },
  },
  template: (name) =>
    ({
      "login.ftl": `<#import "field.ftl" as field>
        \${msg("title")} \${msg(kind.name)} <#if realm.registrationAllowed>\${msg("doRegister")}</#if>`,
      "field.ftl": `<@field.input label=msg('operatorCode') error=msg("tooShort", 3) />`,
    })[name],
  pageNames: ["login", "register"],
  themeMessages: new Map([
    ["en", new Map([["operatorCode", "One-time code"]])],
    [
      "de",
      new Map([
        ["operatorCode", "Einmalcode"],
        ["title", "Anmelden"],
        ["locale_de", "Deutsch"],
      ]),
    ],
  ]),
  keycloakMessages: new Map([
    [
      "en",
      new Map([
        ["title", "Sign in"],
        ["doRegister", "Register"],
        ["tooShort", "Don\u0027\u0027t use fewer than {0}"],
        ["passkey", "Passkey"],
        ["wrongCode", "Invalid app code"],
        ["appName", "An App"],
      ]),
    ],
    [
      "de",
      new Map([
        ["tooShort", "Mindestens {0}"],
        ["passkey", "Passkey"],
        ["wrongCode", "Ung\u00FCltiger App-Code"],
      ]),
    ],
  ]),
  recordedNames: ["appName", "doRegister", "passkey", "title", "tooShort", "wrongCode"],
});

test("complete texts have no fault", () => {
  assert.deepEqual(faultsOf(sound()), []);
});

const german = (name, text) => (texts) => texts.themeMessages.get("de").set(name, text);

for (const [fault, plant, report] of [
  [
    "a text that is missing in one language",
    (texts) => texts.keycloakMessages.get("de").delete("wrongCode"),
    "de: wrongCode has no text.",
  ],
  [
    "a text that is missing in English too",
    (texts) => texts.keycloakMessages.get("en").delete("title"),
    "en: title has no text.",
  ],
  [
    "a text of ours that no page shows",
    german("doRegister", "Registrieren"),
    "de: no reachable page shows doRegister.",
  ],
  [
    "another placeholder",
    german("tooShort", "Mindestens {1}"),
    "de: tooShort has other placeholders than the English text.",
  ],
  [
    "an apostrophe that Java would drop",
    german("tooShort", "Mindestens '{0}'"),
    "de: tooShort has a single apostrophe; write two.",
  ],
  [
    "a letter lost to another encoding",
    (texts) => texts.keycloakMessages.get("de").set("wrongCode", "Ung?ltiger App-Code"),
    "de: wrongCode has damaged letters.",
  ],
  [
    "the operator's name for another code",
    german("wrongCode", "Falscher Einmalcode"),
    "de: wrongCode calls another code by the name of the operator's code.",
  ],
  [
    "another name for the code of an authenticator app",
    german("wrongCode", "Ung\u00FCltiger Best\u00E4tigungscode"),
    "de: wrongCode does not call the code of an authenticator app by its name.",
  ],
  [
    "another word for signing in",
    german("title", "Login"),
    "de: title uses another word for signing in or out than ClaimGrind.",
  ],
  [
    "another word for a passkey",
    german("passkey", "Sicherheitsschl\u00FCssel"),
    "de: passkey uses another word for a passkey than ClaimGrind.",
  ],
  [
    "a language without its words",
    (texts) => delete texts.wording.de,
    "terms.mjs does not cover de.",
  ],
  [
    "a page that nobody sorted",
    (texts) => texts.pageNames.push("invite"),
    "The page invite is not in reachable-texts.mjs.",
  ],
  [
    "a page that is gone",
    (texts) => texts.pageNames.pop(),
    "Keycloak no longer has the page register.",
  ],
  [
    "a hidden text that is gone",
    (texts) => texts.reachable.hiddenTexts["nobody can register"].push("noAccount"),
    "No reachable page names the hidden text noAccount any longer.",
  ],
  [
    "a choice that nobody explained",
    (texts) => delete texts.reachable.computedTexts["kind.name"],
    "A page chooses a text by kind.name, which reachable-texts.mjs does not explain.",
  ],
  [
    "a choice that is gone",
    (texts) => (texts.reachable.computedTexts.app = []),
    "No reachable page chooses a text by app any longer.",
  ],
]) {
  test(`the check finds ${fault}`, () => {
    const texts = sound();
    plant(texts);
    assert.ok(faultsOf(texts).includes(report), faultsOf(texts).join("\n"));
  });
}

test("a changed list of Keycloak's texts names what was added and removed", () => {
  const texts = sound();
  texts.keycloakMessages.get("en").set("newText", "New");
  texts.recordedNames.push("oldText");
  const [fault] = faultsOf(texts);
  assert.match(fault, /Added: newText\. Removed: oldText\. .*keycloak-texts\.txt/u);
});

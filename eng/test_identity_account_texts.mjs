// That the check of the account page's texts finds each kind of fault. The image build runs it on the
// pinned Keycloak, whose files are not here (deployment/identity-account/check-texts.mjs).
import assert from "node:assert/strict";
import { readdirSync } from "node:fs";
import { test } from "node:test";
import { faultsOf, textsOf } from "../deployment/identity-account/check-texts.mjs";
import { otherParts } from "../deployment/identity-account/reachable-texts.mjs";
import { importedRealm } from "../deployment/identity-realm.mjs";

test("the account page has a message file for every language of the realm", () => {
  const messages = new URL("../deployment/identity-account/messages/", import.meta.url);
  const files = importedRealm({ ownerCode: "SYNTHETICCODE" }).supportedLocales.map(
    (locale) => `messages_${locale.replace("-", "_")}.properties`,
  );
  assert.deepEqual(readdirSync(messages).toSorted(), files.toSorted());
});

test("the realm is set as reachable-texts.mjs assumes", () => {
  const realm = importedRealm({ ownerCode: "SYNTHETICCODE" });
  const advice = "Sort the parts and texts that this setting shows in reachable-texts.mjs.";
  // Absent or false: Keycloak's own default for each of them is off.
  for (const name of [
    "organizationsEnabled",
    "userManagedAccessAllowed",
    "verifiableCredentialsEnabled",
    "identityProviders",
  ]) {
    assert.ok(!realm[name], `${name}: ${advice}`);
  }
  for (const client of realm.clients) {
    assert.notEqual(client.consentRequired, true, `${client.clientId}: ${advice}`);
    assert.equal(client.name, undefined, `${client.clientId}: a name is shown as it is.`);
    assert.ok(!client.optionalClientScopes?.includes("offline_access"), advice);
  }
  const disabled = ["delete_account", "UPDATE_EMAIL"];
  for (const alias of disabled) {
    const action = realm.requiredActions.find((candidate) => candidate.alias === alias);
    assert.ok(!action?.enabled, `${alias}: ${advice}`);
  }
  assert.ok(otherParts["organizations are not switched on"].length > 0);
});

test("the texts of a source file are found however it asks for them", () => {
  const source = `
    t("plain"); t(
      "onItsOwnLine",
      { name }); addError("reported", error); reset("notOne"); i18n.t("notOurs");
    <Trans i18nKey="inMarkup" values={{}} />; label(t, client.name); t(kind as Key);`;
  assert.deepEqual(textsOf(source), {
    literal: ["plain", "onItsOwnLine", "reported", "inMarkup"],
    computed: ["kind as Key", "client.name"],
  });
});

// One part that shows one text of each kind, in English and one other language.
const sound = () => ({
  reachable: {
    parts: ["Signing.tsx"],
    otherParts: { "sharing is off": ["Sharing.tsx"] },
    hiddenMenu: ["isSharing"],
    hiddenTexts: { "nobody can leave": ["leave"] },
    computedTexts: { kind: ["passkey"] },
    raisedTexts: { "a wrong name": ["wrongName"] },
    libraryTexts: ["retry"],
    hiddenLibraryTexts: { "there is no list": ["reload"] },
  },
  wording: {
    operatorCodeTexts: [],
    appCodeTexts: ["appCode"],
    en: { operatorCode: /one-time/iu, appCode: /app code/iu },
    de: {
      operatorCode: /einmal/iu,
      appCode: /app-code/iu,
      otherSignIn: /login/iu,
      otherPasskey: /schl\u00FCssel/iu,
    },
  },
  sources: new Map([
    ["Signing.tsx", 't("title"); t("leave"); t("appCode"); t(kind)'],
    ["Sharing.tsx", 't("share")'],
    ["format.ts", "export const format = String;"],
  ]),
  library: 'n("retry");n("reload")',
  menu: [
    { label: "security", children: [{ label: "title" }] },
    { label: "share", isVisible: "isSharing" },
  ],
  themeMessages: new Map([
    ["en", new Map([["appCode", "Enter the app code."]])],
    [
      "de",
      new Map([
        ["appCode", "App-Code eingeben."],
        ["title", "Anmelden"],
      ]),
    ],
  ]),
  keycloakMessages: new Map([
    [
      "en",
      new Map([
        ["title", "Sign in"],
        ["leave", "Leave"],
        ["appCode", "Enter a code."],
        ["passkey", "Passkey"],
        ["wrongName", "'{{0}}' can't be used."],
        ["retry", "Try again"],
        ["reload", "Reload"],
        ["security", "Security"],
        ["share", "Share"],
      ]),
    ],
    [
      "de",
      new Map([
        ["passkey", "Passkey"],
        ["wrongName", "'{{0}}' geht nicht."],
        ["retry", "Erneut versuchen"],
        ["security", "Sicherheit"],
      ]),
    ],
  ]),
  recordedNames: [
    ...["appCode", "leave", "passkey", "reload", "retry"],
    ...["security", "share", "title", "wrongName"],
  ],
});

test("complete texts have no fault, and only what a person can reach is required", () => {
  assert.deepEqual(faultsOf(sound()), {
    faults: [],
    shown: ["appCode", "passkey", "retry", "security", "title", "wrongName"],
  });
});

const german = (name, text) => (texts) => texts.themeMessages.get("de").set(name, text);

for (const [fault, plant, report] of [
  [
    "a text that is missing in one language",
    (texts) => texts.keycloakMessages.get("de").delete("wrongName"),
    "de: wrongName has no text.",
  ],
  [
    "a menu entry without a text",
    (texts) => texts.keycloakMessages.get("de").delete("security"),
    "de: security has no text.",
  ],
  [
    "a text of ours that the page does not show",
    german("leave", "Verlassen"),
    "de: the page does not show leave.",
  ],
  [
    "another placeholder",
    german("wrongName", "{{1}} geht nicht."),
    "de: wrongName has other placeholders than the English text.",
  ],
  [
    "a doubled apostrophe",
    german("retry", "Versuch''s noch einmal"),
    "de: retry has a doubled apostrophe, and the page would show both.",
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
    "a part that nobody sorted",
    (texts) => texts.sources.set("Wallet.tsx", 't("share")'),
    "The part Wallet.tsx is not in reachable-texts.mjs.",
  ],
  [
    "a part that is gone",
    (texts) => texts.sources.delete("Sharing.tsx"),
    "Keycloak no longer has the part Sharing.tsx.",
  ],
  [
    "a choice that nobody explained",
    (texts) => delete texts.reachable.computedTexts.kind,
    "The page chooses a text by kind, which reachable-texts.mjs does not explain.",
  ],
  [
    "a choice that is gone",
    (texts) => (texts.reachable.computedTexts.colour = []),
    "The page no longer chooses a text by colour.",
  ],
  [
    "a hidden text that is gone",
    (texts) => texts.reachable.hiddenTexts["nobody can leave"].push("close"),
    "No reachable part names the hidden text close any longer.",
  ],
  [
    "a switch that is gone",
    (texts) => texts.menu.pop(),
    "The menu no longer has the switch isSharing.",
  ],
  [
    "a text of the library that nobody sorted",
    (texts) => (texts.library += ';n("share")'),
    "The library names share, which is not in reachable-texts.mjs.",
  ],
  [
    "a text that the library dropped",
    (texts) => (texts.library = 'n("retry")'),
    "The library no longer names reload.",
  ],
  [
    "a text that Keycloak added",
    (texts) => texts.keycloakMessages.get("en").set("wallet", "Wallet"),
    /^Keycloak's texts changed\. Added: wallet\. Removed: none\./u,
  ],
]) {
  test(`the check finds ${fault}`, () => {
    const texts = sound();
    plant(texts);
    const { faults } = faultsOf(texts);
    assert.ok(
      faults.some((found) => (report instanceof RegExp ? report.test(found) : found === report)),
      faults.join("\n") || "no fault",
    );
  });
}

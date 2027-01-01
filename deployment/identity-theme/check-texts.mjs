// Fails the image build unless the pinned Keycloak and this theme together have every text that a
// person can be shown, in every language, and the theme has no other.
//
// Usage: node check-texts.mjs KEYCLOAK
// KEYCLOAK holds theme/base/login and theme/keycloak.v2/login from Keycloak's jar of themes, and
// theme-resources/templates, which every theme shares, from its jar of services.
import { existsSync, readdirSync, readFileSync, realpathSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import * as reachableTexts from "./reachable-texts.mjs";
import { terms } from "./terms.mjs";
import { covers, faultsOfText, localesIn, readMessages } from "./texts.mjs";

// The texts that a page and what it includes name, and the expressions that choose one.
export const textsOf = (page, template) => {
  const literal = new Set();
  const computed = new Set();
  const read = new Set();
  const visit = (name) => {
    if (read.has(name)) return;
    read.add(name);
    const source = template(name);
    if (source === undefined) throw new Error(`Keycloak has no page part ${name}.`);
    for (const [, included] of source.matchAll(/<#(?:import|include)\s+"([^"]+)"/gu))
      visit(included);
    for (const [, double, single, expression] of source.matchAll(
      /\b(?:msg|advancedMsg)\(\s*(?:"([^"]*)"|'([^']*)'|([^)]*))/gu,
    )) {
      const text = double ?? single;
      if (text === undefined || /\$\{|\.$/u.test(text)) computed.add(text ?? expression.trim());
      else literal.add(text);
    }
    // The macros in buttons.ftl take a text's name.
    for (const [, label] of source.matchAll(/<@buttons\.\w+\b[^>]*\blabel="([^"$]+)"/gu)) {
      literal.add(label);
    }
    if (name === "buttons.ftl") {
      for (const [, label] of source.matchAll(/\blabel="([^"$]+)"/gu)) literal.add(label);
    }
  };
  visit(`${page}.ftl`);
  return { literal, computed };
};

// Java's MessageFormat drops a single apostrophe and shows a placeholder after it as it stands.
const loneApostrophe = (text) => text.replaceAll("''", "").includes("'");

const listed = (groups) => Object.values(groups).flat();

// `themeMessages` and `keycloakMessages` map a language to its messages. `template` gives the source of
// a page or a part of one, ours before Keycloak's. `pageNames` are the pages that Keycloak has.
export const faultsOf = ({
  reachable,
  wording,
  template,
  pageNames,
  themeMessages,
  keycloakMessages,
  recordedNames,
}) => {
  const faults = [];
  const known = new Set(recordedNames);
  const present = new Set(keycloakMessages.get("en").keys());
  const added = [...present].filter((name) => !known.has(name)).toSorted();
  const removed = [...known].filter((name) => !present.has(name)).toSorted();
  if (added.length > 0 || removed.length > 0) {
    faults.push(
      `Keycloak's texts changed. Added: ${added.join(", ") || "none"}. Removed: ${removed.join(", ") || "none"}. ` +
        "Find where Keycloak shows each added text, name it in reachable-texts.mjs if a person can see it, " +
        "take out the removed ones, and then bring keycloak-texts.txt up to date.",
    );
  }

  const placed = new Set([...reachable.pages, ...listed(reachable.otherPages)]);
  for (const page of pageNames) {
    if (!placed.has(page)) faults.push(`The page ${page} is not in reachable-texts.mjs.`);
  }
  for (const page of placed) {
    if (!pageNames.includes(page)) faults.push(`Keycloak no longer has the page ${page}.`);
  }

  const named = new Set();
  const expressions = new Set();
  for (const page of reachable.pages) {
    const { literal, computed } = textsOf(page, template);
    for (const text of literal) named.add(text);
    for (const expression of computed) expressions.add(expression);
  }
  for (const expression of expressions) {
    if (!(expression in reachable.computedTexts)) {
      faults.push(
        `A page chooses a text by ${expression}, which reachable-texts.mjs does not explain.`,
      );
    }
  }
  for (const expression of Object.keys(reachable.computedTexts)) {
    if (!expressions.has(expression)) {
      faults.push(`No reachable page chooses a text by ${expression} any longer.`);
    }
  }
  const hidden = new Set(listed(reachable.hiddenTexts));
  for (const text of hidden) {
    if (!named.has(text))
      faults.push(`No reachable page names the hidden text ${text} any longer.`);
  }

  const themeEnglish = themeMessages.get("en");
  // Keycloak names most languages in its menu itself, so a name here is allowed and not required.
  const languageNames = new Set(
    [...themeMessages.keys()].map((locale) => `locale_${locale.replace("_", "-")}`),
  );
  const onlyEnglish = new Set(reachable.namesEverywhere);
  const shown = new Set([
    ...[...named].filter((text) => !hidden.has(text)),
    ...listed(reachable.computedTexts),
    ...listed(reachable.raisedTexts),
    ...onlyEnglish,
  ]);

  for (const [locale, messages] of themeMessages) {
    if (!covers(wording, locale)) faults.push(`terms.mjs does not cover ${locale}.`);
    for (const name of messages.keys()) {
      if (!shown.has(name) && !languageNames.has(name))
        faults.push(`${locale}: no reachable page shows ${name}.`);
    }
    for (const name of [...shown].toSorted()) {
      const text = messages.get(name) ?? keycloakMessages.get(locale)?.get(name);
      const english = themeEnglish.get(name) ?? keycloakMessages.get("en").get(name);
      if (text === undefined || text === "") {
        if (locale === "en" || !onlyEnglish.has(name))
          faults.push(`${locale}: ${name} has no text.`);
        continue;
      }
      for (const fault of faultsOfText({ name, text, english, wording, locale }))
        faults.push(`${locale}: ${name} ${fault}`);
      if (loneApostrophe(text))
        faults.push(`${locale}: ${name} has a single apostrophe; write two.`);
    }
  }
  return faults;
};

const main = (keycloak) => {
  const theme = fileURLToPath(new URL(".", import.meta.url));
  // The later one wins, as in Keycloak.
  const originals = ["theme/base/login", "theme/keycloak.v2/login"].map((name) =>
    join(keycloak, name),
  );
  const locales = localesIn(theme);
  const parts = new Set(["footer", "template"]);
  const isPage = (name) =>
    !parts.has(name) &&
    originals.some(
      (directory) =>
        existsSync(join(directory, `${name}.ftl`)) &&
        /<@layout\.\w+|<html/u.test(readFileSync(join(directory, `${name}.ftl`), "utf8")),
    );
  const faults = faultsOf({
    reachable: reachableTexts,
    wording: terms,
    template: (name) => {
      const file = [theme, ...originals.toReversed(), join(keycloak, "theme-resources/templates")]
        .map((directory) => join(directory, name))
        .find((candidate) => existsSync(candidate));
      return file === undefined ? undefined : readFileSync(file, "utf8");
    },
    pageNames: [
      ...new Set(
        originals.flatMap((directory) =>
          readdirSync(directory)
            .filter((file) => file.endsWith(".ftl"))
            .map((file) => file.slice(0, -".ftl".length)),
        ),
      ),
    ].filter(isPage),
    themeMessages: new Map(locales.map((locale) => [locale, readMessages([theme], locale)])),
    keycloakMessages: new Map(locales.map((locale) => [locale, readMessages(originals, locale)])),
    recordedNames: readFileSync(join(theme, "keycloak-texts.txt"), "utf8").trimEnd().split("\n"),
  });
  for (const fault of faults) console.error(fault);
  if (faults.length > 0) {
    console.error(`The sign-in pages' texts have ${faults.length} faults.`);
    process.exit(1);
  }
  console.log(`The sign-in pages have every text in ${locales.length} languages.`);
};

if (process.argv[1] && realpathSync(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main(process.argv[2]);
}

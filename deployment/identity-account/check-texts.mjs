// Checks that the provider's account page has every text it can show in this realm, in every language.
// Run by the image build: node check-texts.mjs DIRECTORY-WITH-KEYCLOAK'S-FILES
import { readdirSync, readFileSync, realpathSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { terms } from "../identity-theme/terms.mjs";
import { covers, faultsOfText, localesIn, readMessages } from "../identity-theme/texts.mjs";
import * as reachableTexts from "./reachable-texts.mjs";

const listed = (groups) => Object.values(groups).flat();
const unique = (values) => [...new Set(values)];
const quoted = (text) => /^(["'`])([^"'`$]+)\1$/u.exec(text)?.[2];

/** The texts that one source file names, and the expressions by which it chooses others. */
export const textsOf = (source) => {
  const arguments_ = [
    ...source.matchAll(/(?<![\w.])(?:t|addError)\(\s*([^,()]+?)\s*[,)]/gu),
    ...source.matchAll(/\blabel\(\s*t,\s*([^,()]+?)\s*[,)]/gu),
    ...source.matchAll(/\bi18nKey=("[^"]+")/gu),
  ].map(([, argument]) => argument);
  return {
    literal: unique(arguments_.map(quoted).filter((name) => name !== undefined)),
    computed: unique(arguments_.filter((argument) => quoted(argument) === undefined)),
  };
};

const menuEntries = (menu) =>
  menu.flatMap((entry) => [entry, ...(entry.children ? menuEntries(entry.children) : [])]);

/** Every fault of the texts, in words. */
export const faultsOf = ({
  reachable,
  wording,
  sources,
  library,
  menu,
  themeMessages,
  keycloakMessages,
  recordedNames,
}) => {
  const faults = [];
  const keycloakEnglish = keycloakMessages.get("en");
  const added = [...keycloakEnglish.keys()].filter((name) => !recordedNames.includes(name));
  const removed = recordedNames.filter((name) => !keycloakEnglish.has(name));
  if (added.length > 0 || removed.length > 0) {
    faults.push(
      `Keycloak's texts changed. Added: ${added.toSorted().join(", ") || "none"}. Removed: ${removed.toSorted().join(", ") || "none"}. ` +
        "Find where the account page shows each added text, name it in reachable-texts.mjs if a person can see it, " +
        "take out the removed ones, and then bring keycloak-texts.txt up to date.",
    );
  }

  const placed = [...reachable.parts, ...listed(reachable.otherParts)];
  for (const [part, source] of sources) {
    const { literal, computed } = textsOf(source);
    if (literal.length + computed.length > 0 && !placed.includes(part))
      faults.push(`The part ${part} is not in reachable-texts.mjs.`);
  }
  for (const part of placed) {
    if (!sources.has(part)) faults.push(`Keycloak no longer has the part ${part}.`);
  }

  const found = reachable.parts.map((part) => textsOf(sources.get(part) ?? ""));
  const named = new Set(found.flatMap(({ literal }) => literal));
  const expressions = new Set(found.flatMap(({ computed }) => computed));
  for (const expression of expressions) {
    if (!Object.hasOwn(reachable.computedTexts, expression))
      faults.push(
        `The page chooses a text by ${expression}, which reachable-texts.mjs does not explain.`,
      );
  }
  for (const expression of Object.keys(reachable.computedTexts)) {
    if (!expressions.has(expression))
      faults.push(`The page no longer chooses a text by ${expression}.`);
  }
  const hidden = new Set(listed(reachable.hiddenTexts));
  for (const name of hidden) {
    if (!named.has(name))
      faults.push(`No reachable part names the hidden text ${name} any longer.`);
  }

  const entries = menuEntries(menu);
  const switches = entries.map(({ isVisible }) => isVisible);
  for (const name of reachable.hiddenMenu) {
    if (!switches.includes(name)) faults.push(`The menu no longer has the switch ${name}.`);
  }

  const inLibrary = [...keycloakEnglish.keys()].filter((name) =>
    ['"', "'", "`"].some((quote) => library.includes(`(${quote}${name}${quote}`)),
  );
  const sorted = [...reachable.libraryTexts, ...listed(reachable.hiddenLibraryTexts)];
  for (const name of inLibrary) {
    if (!sorted.includes(name) && !named.has(name))
      faults.push(`The library names ${name}, which is not in reachable-texts.mjs.`);
  }
  for (const name of sorted) {
    if (!inLibrary.includes(name)) faults.push(`The library no longer names ${name}.`);
  }

  const shown = unique([
    ...[...named].filter((name) => !hidden.has(name)),
    ...listed(reachable.computedTexts),
    ...listed(reachable.raisedTexts),
    ...reachable.libraryTexts,
    ...entries
      .filter(({ isVisible }) => !reachable.hiddenMenu.includes(isVisible))
      .map(({ label }) => label),
  ]).toSorted();

  const themeEnglish = themeMessages.get("en");
  for (const [locale, messages] of themeMessages) {
    if (!covers(wording, locale)) faults.push(`terms.mjs does not cover ${locale}.`);
    for (const name of messages.keys()) {
      if (!shown.includes(name)) faults.push(`${locale}: the page does not show ${name}.`);
    }
    for (const name of shown) {
      const text = messages.get(name) ?? keycloakMessages.get(locale)?.get(name);
      const english = themeEnglish.get(name) ?? keycloakEnglish.get(name);
      if (!text) {
        faults.push(`${locale}: ${name} has no text.`);
        continue;
      }
      for (const fault of faultsOfText({ name, text, english, wording, locale }))
        faults.push(`${locale}: ${name} ${fault}`);
      // Unlike the sign-in pages, this page does not read a text as Java's MessageFormat does.
      if (text.includes("''"))
        faults.push(`${locale}: ${name} has a doubled apostrophe, and the page would show both.`);
    }
  }
  return { faults, shown };
};

// The page's own sources and the library, from the source maps that Keycloak delivers with them.
const sourcesIn = (assets) => {
  const sources = new Map();
  let library = "";
  for (const file of readdirSync(assets).filter((name) => name.endsWith(".map"))) {
    const map = JSON.parse(readFileSync(join(assets, file), "utf8"));
    for (const [index, source] of map.sources.entries()) {
      const content = map.sourcesContent?.[index] ?? "";
      const [, part] = /^(?:\.\.\/)+src\/(.+\.tsx?)$/u.exec(source) ?? [];
      if (part !== undefined) sources.set(part, content);
      else if (source.endsWith("/keycloak-ui-shared.js")) library = content;
    }
  }
  return { sources, library };
};

const main = (keycloak) => {
  const theme = fileURLToPath(new URL(".", import.meta.url));
  const original = join(keycloak, "theme/keycloak.v3/account");
  // The later one wins, as in Keycloak.
  const originals = [join(keycloak, "theme/base/account"), original];
  const locales = localesIn(theme);
  const { faults, shown } = faultsOf({
    reachable: reachableTexts,
    wording: terms,
    ...sourcesIn(join(original, "resources/assets")),
    menu: JSON.parse(readFileSync(join(original, "resources/content.json"), "utf8")),
    themeMessages: new Map(locales.map((locale) => [locale, readMessages([theme], locale)])),
    keycloakMessages: new Map(locales.map((locale) => [locale, readMessages(originals, locale)])),
    recordedNames: readFileSync(join(theme, "keycloak-texts.txt"), "utf8").trimEnd().split("\n"),
  });
  for (const fault of faults) console.error(fault);
  if (faults.length > 0) {
    console.error(`The account page's texts have ${faults.length} faults.`);
    process.exit(1);
  }
  console.log(`The account page has its ${shown.length} texts in ${locales.length} languages.`);
};

if (process.argv[1] && realpathSync(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main(process.argv[2]);
}

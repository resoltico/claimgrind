// The message files of the provider's pages: how they are read, and what each text in them must keep to.
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";

const escapes = { t: "\t", n: "\n", r: "\r", f: "\f" };
const unescaped = (text) =>
  text.replaceAll(/\\(?:u([0-9a-fA-F]{4})|(.))/gsu, (_, code, character) =>
    code === undefined
      ? (escapes[character] ?? character)
      : String.fromCharCode(Number.parseInt(code, 16)),
  );

// A file of Java properties, as far as message files use the format.
export const messagesIn = (text) => {
  const messages = new Map();
  for (const line of text.replaceAll(/\\\r?\n[ \t]*/gu, "").split(/\r?\n/u)) {
    if (/^\s*(?:[#!]|$)/u.test(line)) continue;
    const [, name, value] = /^\s*((?:\\.|[^\\=:\s])+)\s*[=:]?\s*(.*)$/su.exec(line);
    messages.set(unescaped(name), unescaped(value));
  }
  return messages;
};

// Places for values, as Java or the account page writes them, and the parts that the page formats.
const placeholders = (text) =>
  [...new Set(text.match(/\{\{\w+\}\}|\{\d+[^}]*\}|<\/?\d+>/gu) ?? [])].toSorted().join(" ");

// A letter that was lost when a file changed its encoding.
const damaged = (text) => /\p{L}\?\p{L}|\uFFFD/u.test(text);

/** Whether terms.mjs has the words of a language. */
export const covers = (wording, locale) =>
  wording[locale]?.appCode !== undefined && wording[locale].operatorCode !== undefined;

/** What is wrong with one text, whichever page shows it. */
export const faultsOfText = ({ name, text, english, wording, locale }) => {
  const { appCode, operatorCode, otherSignIn, otherPasskey } = wording[locale] ?? {};
  const faults = [];
  if (damaged(text)) faults.push("has damaged letters.");
  if (english !== undefined && placeholders(text) !== placeholders(english))
    faults.push("has other placeholders than the English text.");
  if (operatorCode?.test(text) && !wording.operatorCodeTexts.includes(name))
    faults.push("calls another code by the name of the operator's code.");
  if (appCode?.test(text) === false && wording.appCodeTexts.includes(name))
    faults.push("does not call the code of an authenticator app by its name.");
  if (otherSignIn?.test(text))
    faults.push("uses another word for signing in or out than ClaimGrind.");
  if (otherPasskey?.test(text)) faults.push("uses another word for a passkey than ClaimGrind.");
  return faults;
};

/** The texts of one language from the theme parts in `directories`. The later one wins, as in Keycloak. */
export const readMessages = (directories, locale) => {
  const messages = new Map();
  for (const directory of directories) {
    const file = join(directory, `messages/messages_${locale}.properties`);
    if (!existsSync(file)) continue;
    for (const [name, text] of messagesIn(readFileSync(file, "utf8"))) messages.set(name, text);
  }
  return messages;
};

/** The languages that a theme part has a file for. */
export const localesIn = (directory) =>
  readdirSync(join(directory, "messages")).map((file) => {
    const [, locale] = /^messages_(\w+)\.properties$/u.exec(file) ?? [];
    if (locale === undefined) throw new Error(`messages/${file} is not a message file.`);
    return locale;
  });

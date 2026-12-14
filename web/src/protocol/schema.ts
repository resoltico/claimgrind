import { isInterchangeText, strictByteProfile } from "@contracts/client";

const jsonMedia = new RegExp(strictByteProfile.mediaTypePattern, "iu");
export const acceptsJsonMedia = (headers: { get: (name: string) => string | null }): boolean =>
  jsonMedia.test(headers.get("content-type") ?? "");

const invalid = (): never => {
  throw new Error("JSON violates its byte profile.");
};

export const admitBytes = (bytes: Uint8Array): unknown => {
  if (bytes.length > strictByteProfile.maximumResponseBytes) {
    return invalid();
  }
  // Preserve a leading BOM so the tokenizer rejects it as a non-JSON token.
  const text = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(bytes);
  const token = new RegExp(
    String.raw`[ \t\r\n]*("|${strictByteProfile.integerGrammar}|true|false|null|[{}\[\],:])?`,
    "uy",
  );
  const next = (): string | undefined => token.exec(text)?.[1];

  const readString = (): string => {
    const start = token.lastIndex - 1;
    for (let position = token.lastIndex; position < text.length; position += 1) {
      const character = text[position];
      if (character === "\\") {
        position += 1;
      } else if (character === '"') {
        token.lastIndex = position + 1;
        const value: unknown = JSON.parse(text.slice(start, token.lastIndex));
        return typeof value === "string" && isInterchangeText(value) ? value : invalid();
      }
    }
    return invalid();
  };

  const readMembers = (end: string, readMember: (raw: string | undefined) => void): void => {
    let item = next();
    if (item === end) {
      return;
    }
    while (true) {
      readMember(item);
      const delimiter = next();
      if (delimiter === end) {
        return;
      }
      if (delimiter !== ",") {
        invalid();
      }
      item = next();
    }
  };

  const readScalar = (raw: string | undefined): void => {
    if (raw === '"') {
      readString();
    } else if (
      raw !== "null" &&
      raw !== "true" &&
      raw !== "false" &&
      (raw === undefined || !Number.isSafeInteger(Number(raw)))
    ) {
      invalid();
    }
  };

  const read = (raw: string | undefined, depth: number): void => {
    if (raw !== "{" && raw !== "[") {
      readScalar(raw);
      return;
    }
    if (depth >= strictByteProfile.maximumDepth) {
      invalid();
    }

    if (raw === "[") {
      readMembers("]", (item) => {
        read(item, depth + 1);
      });
    } else {
      const names = new Set<string>();
      readMembers("}", (item) => {
        if (item !== '"') {
          invalid();
        }
        const name = readString();
        if (names.has(name) || next() !== ":") {
          invalid();
        }
        names.add(name);
        read(next(), depth + 1);
      });
    }
  };

  read(next(), 0);
  if (next() !== undefined || token.lastIndex !== text.length) {
    return invalid();
  }
  const value: unknown = JSON.parse(text);
  return value;
};

import type { PresentedMessage } from "@contracts/client";
import {
  diagnosticMessageKeys,
  diagnosticGuiMessageKeys,
  messageListArguments,
} from "@contracts/messages";
import { PresentedValue } from "../components/PresentedValue";
import { usePresentation } from "../presentation/context";
import { hasMessage, renderIsolatedValues } from "../presentation/messages";

const primaryMessages: Readonly<Record<string, string>> = diagnosticMessageKeys;
const listArguments: Readonly<Record<string, ReadonlyArray<string>>> = messageListArguments;
const inputVariants: Readonly<Record<string, string>> = Object.fromEntries(
  Object.entries(diagnosticGuiMessageKeys).flatMap(([code, variant]) => {
    const primary = primaryMessages[code];
    return primary === undefined ? [] : [[primary, variant]];
  }),
);

/** Catalog word order with server-supplied typed arguments, independent of business fields. */
export const SuppliedMessage = ({
  message,
  timeZone,
  inputIssue = false,
}: {
  message: PresentedMessage;
  timeZone: string;
  inputIssue?: boolean;
}) => {
  const p = usePresentation();
  const identity = inputIssue
    ? (inputVariants[message.messageId] ?? message.messageId)
    : message.messageId;
  if (!hasMessage(identity)) {
    return p.text("notice.unknownDiagnostic");
  }
  const values = Object.fromEntries(message.arguments.map((argument) => [argument.key, ""]));
  const references = Object.fromEntries(
    message.arguments.map(({ key, value }) => [
      key,
      value.kind === "CODES" && listArguments[identity]?.includes(key) === true ? (
        <span key={key}>
          {new Intl.ListFormat(p.language, { type: "disjunction" }).format(
            value.tokens.map((token) => p.term(value.vocabulary, token)),
          )}
        </span>
      ) : (
        <PresentedValue key={key} value={value} timeZone={timeZone} />
      ),
    ]),
  );
  return renderIsolatedValues(p, identity, values, references);
};

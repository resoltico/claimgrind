import { ChipList, chipValues } from "../ui/ChipList";
import { Chip, chipTone } from "../ui/Chip";
import type { PresentedValue as Value } from "@contracts/client";
import { usePresentation } from "../presentation/context";
import { renderCatalogKey } from "../presentation/messages";
import { Fragment } from "react";
import { moneyGroups } from "../presentation/format";
import { ActorIdentity } from "./ActorIdentity";
import { CharacterWarning } from "./CharacterWarning";
import { CountryValue } from "./CountryValue";
import { IdentifierValue } from "./IdentifierValue";
import { breakAfter } from "./ValueBreaks";
import "./money-value.css";

type Scalar = Extract<
  Value,
  {
    kind:
      | "DATE"
      | "INSTANT"
      | "PRECISE_INSTANT"
      | "PARTY"
      | "PARTY_NAMES"
      | "TEXT"
      | "NARRATIVE"
      | "REFERENCE"
      | "IDENTIFIER"
      | "COUNT"
      | "COUNTRY"
      | "CURRENCY";
  }
>;
const Timestamp = ({
  value,
  timeZone,
  seconds = false,
}: {
  value: string;
  timeZone: string;
  seconds?: boolean;
}) => {
  const p = usePresentation();
  return (
    <time dateTime={value} title={value}>
      {p.recordedTime(value, timeZone, seconds)}
    </time>
  );
};

type TextLike = Extract<Value, { kind: "PARTY" | "PARTY_NAMES" | "TEXT" | "NARRATIVE" }>;

const PlainTextValue = ({ value }: { value: TextLike }) => (
  <>
    <bdi dir="auto" className="plain-text-value">
      {breakAfter(value.value, /[-‐–—/._:@]+/gu)}
    </bdi>
    <CharacterWarning value={value.value} allowLineFeed={value.kind === "NARRATIVE"} />
  </>
);

const ScalarValue = ({ value, timeZone }: { value: Scalar; timeZone: string }) => {
  const p = usePresentation();
  switch (value.kind) {
    case "DATE":
      return <time dateTime={value.value}>{p.date(value.value)}</time>;
    case "INSTANT":
    case "PRECISE_INSTANT":
      return (
        <Timestamp
          value={value.value}
          timeZone={timeZone}
          seconds={value.kind === "PRECISE_INSTANT"}
        />
      );
    case "COUNT":
      return <bdi>{p.integer(value.value)}</bdi>;
    case "REFERENCE":
      return (
        <bdi className="identifier-value" dir="ltr">
          {value.value}
        </bdi>
      );
    case "IDENTIFIER":
    case "CURRENCY":
      return <IdentifierValue value={value.value} />;
    case "COUNTRY":
      return <CountryValue value={value.value} />;
    default:
      return <PlainTextValue value={value} />;
  }
};

const MoneyAmount = ({ value }: { value: Extract<Value, { kind: "MONEY" | "MONEY_TOTAL" }> }) => {
  const p = usePresentation();
  const groups = moneyGroups(value.amount, value.displayScale, p.displayLocale);
  let offset = 0;
  const content = [];
  for (const [index, group] of groups.entries()) {
    content.push(
      <Fragment key={offset}>
        {index === 0 ? null : <wbr />}
        <span>{index === groups.length - 1 ? `${group} ${value.currency}` : group}</span>
      </Fragment>,
    );
    offset += group.length;
  }
  return (
    <bdi dir="ltr" className="money-value">
      {content}
    </bdi>
  );
};

const CodeValue = ({ value }: { value: Extract<Value, { kind: "CODE" }> }) => {
  const p = usePresentation();
  return chipTone(value) === undefined ? (
    <span>{p.term(value.vocabulary, value.token)}</span>
  ) : (
    <Chip value={value} />
  );
};

/** Exhaustive presentation of supplied tagged values; no comparison, inference or name lookup. */
export const PresentedValue = ({
  value,
  timeZone,
  avatar = false,
}: {
  value: Value;
  timeZone: string;
  avatar?: boolean;
}) => {
  const p = usePresentation();
  switch (value.kind) {
    case "MONEY":
    case "MONEY_TOTAL":
      return <MoneyAmount value={value} />;
    case "DATE_WITH_CODE":
      return (
        <span className="date-with-code">
          <time dateTime={value.value}>{p.date(value.value)}</time>
          <Chip value={value.code} />
        </span>
      );
    case "ACTOR":
      return <ActorIdentity actor={value.value} avatar={avatar} />;
    case "STATE":
      return <ChipList values={[value]} />;
    case "CODE":
      return <CodeValue value={value} />;
    case "CODES":
      return <ChipList values={chipValues(value)} />;
    case "ABSENT":
      return <span>{renderCatalogKey(p, value.reasonId)}</span>;
    case "ABSENT_BALANCE":
      return <span>{p.text(value.messageId, { currency: value.currency })}</span>;
    case "MESSAGE":
      return <span>{renderCatalogKey(p, value.messageId)}</span>;
    default:
      return <ScalarValue value={value} timeZone={timeZone} />;
  }
};

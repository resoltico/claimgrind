import type { RegionContent } from "@contracts/client";
import { Chip, chipText, type ChipValue } from "./Chip";
import { usePresentation } from "../presentation/context";
import "./chip-list.css";

export const chipValues = (
  content: Extract<RegionContent, { kind: "CODES" }>,
): ReadonlyArray<ChipValue> =>
  content.tokens.map((token) => ({ vocabulary: content.vocabulary, token }));

export const ChipList = ({
  values,
  condensed = false,
}: {
  values: ReadonlyArray<ChipValue>;
  condensed?: boolean;
}) => {
  const p = usePresentation();
  if (values.length === 0) {
    return null;
  }
  const shown = condensed ? values.slice(0, 2) : values;
  const hiddenCount = values.length - shown.length;
  const label =
    hiddenCount === 0
      ? undefined
      : new Intl.ListFormat(p.language).format(values.map((value) => chipText(p, value)));
  return (
    <ul className="chip-list" data-condensed={condensed || undefined} aria-label={label}>
      {shown.map((value) => (
        <li key={`${value.vocabulary}:${value.token}`}>
          <Chip value={value} />
        </li>
      ))}
      {hiddenCount === 0 ? null : (
        <li aria-hidden="true">
          <span className="chip">
            <bdi>+{p.integer(hiddenCount)}</bdi>
          </span>
        </li>
      )}
    </ul>
  );
};

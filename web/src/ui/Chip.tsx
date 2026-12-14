import { codeTones, type PresentedCode, type PresentedScalar_STATE } from "@contracts/client";
import { usePresentation } from "../presentation/context";
import "./chip.css";

export type ChipValue = Pick<PresentedCode | PresentedScalar_STATE, "vocabulary" | "token"> &
  Pick<PresentedScalar_STATE, "detail">;

export const chipTone = ({ vocabulary, token }: ChipValue): string | undefined => {
  const tones: Readonly<Record<string, Readonly<Record<string, string>>>> = codeTones;
  return tones[vocabulary]?.[token];
};

export const chipText = (p: ReturnType<typeof usePresentation>, value: ChipValue) => {
  const state = p.term(value.vocabulary, value.token);
  return value.detail === undefined
    ? state
    : p.text("headline.withDetail", {
        state,
        detail: p.term(value.detail.vocabulary, value.detail.token),
      });
};

export const Chip = ({ value }: { value: ChipValue }) => {
  const p = usePresentation();
  return (
    <span className="chip" data-tone={(chipTone(value) ?? "NEUTRAL").toLowerCase()}>
      {chipText(p, value)}
    </span>
  );
};

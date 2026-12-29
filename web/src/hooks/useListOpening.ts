import { useState } from "react";

/** A list that the person unfolded, and what it belongs to. Its number is used for no other one. */
type Opening = Readonly<{ number: number; subject: string }>;
export type ListOpening = Readonly<{
  /** Null while the list is folded. */
  number: number | null;
  open: () => void;
}>;
let openings = 0;
/**
 * Keeps a list unfolded while a mask takes it off the page, so it must live in a component that a
 * mask leaves in place. Another subject folds it. Unfolding it again starts at its first page.
 */
export const useListOpening = (subject: string | null): ListOpening => {
  const [opening, setOpening] = useState<Opening | null>(null);
  return {
    number: subject !== null && opening?.subject === subject ? opening.number : null,
    open: () => {
      if (subject !== null) {
        openings += 1;
        setOpening({ number: openings, subject });
      }
    },
  };
};

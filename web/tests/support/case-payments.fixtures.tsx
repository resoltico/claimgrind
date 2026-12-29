import type { ComponentProps } from "react";
import { CasePayments } from "../../src/features/case/CasePayments";
import { useListOpening } from "../../src/hooks/useListOpening";

/** The payments as a case page shows them: a mask takes them away, and the page itself stays. */
export const PaymentsOnPage = ({
  masked = false,
  ...props
}: Omit<ComponentProps<typeof CasePayments>, "opening"> & { masked?: boolean }) => {
  const { subject } = props.current;
  const opening = useListOpening(masked ? null : `${subject.caseId}:${subject.revision}`);
  return masked ? null : <CasePayments {...props} opening={opening} />;
};

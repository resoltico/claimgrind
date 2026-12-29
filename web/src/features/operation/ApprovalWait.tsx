import { useEffect, useRef } from "react";
import { usePresentation } from "../../presentation/context";
import { Button } from "../../ui/Button";

/** The page waits for the second window. The link stays for a window that was blocked or closed. */
export const ApprovalWait = ({
  message,
  location,
  cancel,
}: {
  message: "ui.approval.waiting" | "ui.approval.waitingToRead";
  location: string;
  cancel: () => void;
}) => {
  const p = usePresentation();
  const status = useRef<HTMLParagraphElement>(null);
  useEffect(() => {
    status.current?.focus();
  }, []);
  return (
    <>
      <p ref={status} role="status" tabIndex={-1}>
        {p.text(message)}
      </p>
      <a href={location} target="_blank" rel="noopener noreferrer">
        {p.text("ui.approval.open")}
      </a>
      <Button variant="secondary" onPress={cancel}>
        {p.text("ui.cancelChanges")}
      </Button>
    </>
  );
};

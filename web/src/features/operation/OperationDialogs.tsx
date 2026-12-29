import { usePresentation } from "../../presentation/context";
import { ButtonControl as Button } from "../../ui/ButtonControl";
import { useEffect, useRef } from "react";
import type { OutcomeNotice } from "../../protocol/notices";
import { NoticeView } from "../../presentation/Message";
import type { ProductMetadata, CaseLinkedReceipt } from "../../api/service";
import { ScreenView } from "../../ui/ScreenView";
type AcceptedOperationProps = {
  definition: ProductMetadata;
  receipt: CaseLinkedReceipt;
  message: OutcomeNotice | null;
  onCommitted: (receipt: CaseLinkedReceipt) => void;
};
export const AcceptedOperation = ({ receipt, message, onCommitted }: AcceptedOperationProps) => {
  const p = usePresentation();
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    heading.current?.focus();
  }, []);
  return (
    <section aria-labelledby="accepted-title" className="receipt">
      {message === null ? null : (
        <p role="alert">
          <NoticeView value={message} />
        </p>
      )}
      <h1 ref={heading} tabIndex={-1} id="accepted-title">
        {p.text("label.recordedChange")}
      </h1>
      <ScreenView
        copyReferences
        view={receipt.document.screen}
        timeZone={
          receipt.document.basis.kind === "SNAPSHOT"
            ? receipt.document.basis.observation.timeZone
            : "UTC"
        }
      />
      <Button
        onPress={() => {
          onCommitted(receipt);
        }}
      >
        {p.text("ui.returnToCase")}
      </Button>
    </section>
  );
};

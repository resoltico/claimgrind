import { useContext, useId, type ReactNode } from "react";
import { usePresentation } from "../presentation/context";
import { Button } from "./Button";
import { detailsOrigin, ListDetails, useDetails } from "./Details";
import { InsideDialog } from "./Dialog";

export const TechnicalDetails = ({
  subject,
  children,
  className,
}: {
  /** Tells these details from others on the same page. */
  subject: string;
  children: ReactNode;
  className?: string | undefined;
}) => {
  const p = usePresentation();
  const source = useId();
  const inline = useContext(InsideDialog);
  const { open } = useDetails();
  const label = p.text("label.technicalDetails");
  return inline ? (
    <details className={className} data-region="DETAILS">
      <summary>{label}</summary>
      {children}
    </details>
  ) : (
    <>
      <Button
        variant="quiet"
        compact
        {...detailsOrigin(subject, subject)}
        onPress={() => {
          open(subject, subject, label, source);
        }}
      >
        {label}
      </Button>
      <ListDetails list={subject} source={source} items={[{ key: subject }]}>
        {() => (
          <div className={className} data-region="DETAILS">
            {children}
          </div>
        )}
      </ListDetails>
    </>
  );
};

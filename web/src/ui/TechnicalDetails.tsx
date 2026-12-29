import { useContext, useId, useState, type ReactNode } from "react";
import { usePresentation } from "../presentation/context";
import { Button } from "./Button";
import { detailsOrigin, ListDetails, useDetails } from "./Details";
import { InsideDialog } from "./Dialog";

/** Details within a dialog. They are open again when the facts of the dialog come back. */
export const InlineDetails = ({
  subject,
  className,
  region,
  children,
}: {
  subject: string;
  className?: string | undefined;
  region?: "DETAILS";
  children: ReactNode;
}) => {
  const p = usePresentation();
  const opened = useContext(InsideDialog);
  const [isOpen, setIsOpen] = useState(() => opened?.current.has(subject) === true);
  return (
    <details
      className={className}
      data-region={region}
      open={isOpen}
      onToggle={({ currentTarget }) => {
        setIsOpen(currentTarget.open);
        if (currentTarget.open) {
          opened?.current.add(subject);
        } else {
          opened?.current.delete(subject);
        }
      }}
    >
      <summary>{p.text("label.technicalDetails")}</summary>
      {children}
    </details>
  );
};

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
  const inline = useContext(InsideDialog) !== null;
  const { open } = useDetails();
  const label = p.text("label.technicalDetails");
  return inline ? (
    <InlineDetails subject={subject} className={className} region="DETAILS">
      {children}
    </InlineDetails>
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

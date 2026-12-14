import { usePresentation } from "../presentation/context";
import { followLink } from "../routing/followLink";
import { IdentifierValue } from "./IdentifierValue";
import "./cases-breadcrumb.css";

export const CasesBreadcrumb = ({
  href,
  onFollow,
  reference,
}: {
  href: string;
  onFollow: () => void;
  reference?: string | undefined;
}) => {
  const p = usePresentation();
  return (
    <nav className="cases-breadcrumb" aria-label={p.text("ui.breadcrumb")}>
      <a
        href={href}
        onClick={(event) => {
          followLink(event, onFollow);
        }}
      >
        {p.text("label.cases")}
      </a>
      {reference === undefined ? null : (
        <>
          <span aria-hidden="true"> › </span>
          <IdentifierValue value={reference} />
        </>
      )}
    </nav>
  );
};

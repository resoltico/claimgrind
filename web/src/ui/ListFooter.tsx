import { listCountMessages, type WorkDateBasis } from "@contracts/client";
import { usePresentation } from "../presentation/context";
import { Button } from "./Button";
import { Icon } from "./icons";
import { PageMoves } from "./PageMoves";
import type { PageMoves as Moves } from "../hooks/useEndpointPage";
import "./list-footer.css";

export const ListFooter = ({
  subject,
  count,
  basis,
  moves,
  top,
  refreshFailed = false,
  refresh,
}: {
  basis: WorkDateBasis | null;
  moves: Moves;
  /** The id of the heading or control that the list begins with. */
  top: string;
  /** The refresh the person asked for failed. The rows stay as long as access to them does. */
  refreshFailed?: boolean;
  refresh: () => void;
} & (
  { subject: keyof typeof listCountMessages; count: number } | { subject?: never; count?: never }
)) => {
  const p = usePresentation();
  const message =
    subject === undefined
      ? null
      : listCountMessages[subject][new Intl.PluralRules(p.language).select(count)];
  return (
    <footer className="list-footer">
      {message === null || count === undefined ? null : (
        <span>{p.text(message, { count: p.integer(count) })}</span>
      )}
      <PageMoves moves={moves} top={top} />
      <span className="list-footer-update">
        {basis === null ? null : (
          <time dateTime={basis.observedAt}>
            {p.text("ui.updatedAt", { time: p.recordedTime(basis.observedAt, basis.timeZone) })}
          </time>
        )}
        {refreshFailed ? <span role="status">{p.text("ui.refreshFailed")}</span> : null}
        <Button
          variant="quiet"
          compact
          isDisabled={moves.loading}
          aria-label={p.text(refreshFailed ? "ui.retryRefresh" : "ui.refresh")}
          onPress={refresh}
        >
          {refreshFailed ? p.text("ui.retryRefresh") : <Icon name="refresh" />}
        </Button>
      </span>
    </footer>
  );
};

import type { PageMoves as Moves } from "../hooks/useEndpointPage";
import { usePresentation } from "../presentation/context";
import { Button } from "./Button";
import "./page-moves.css";

/** Focuses the start of the list and shows it at the top, where the page that comes begins. */
const showStart = (id: string) => {
  const start = document.getElementById(id);
  start?.focus({ preventScroll: true });
  start?.scrollIntoView?.({ block: "start" });
};

/** The way between the pages of a list. Both buttons keep their place while a list has several. */
export const PageMoves = ({
  moves,
  top,
  disabled = false,
}: {
  moves: Moves;
  /** The id of the heading or control that the list begins with. It must accept focus. */
  top: string;
  disabled?: boolean;
}) => {
  const p = usePresentation();
  const { number, loading, listChanged, restarted, previous, next, first } = moves;
  if (previous === null && next === null && !restarted) {
    return null;
  }
  const notices = [
    ...(restarted ? [p.text("ui.listRestarted")] : []),
    ...(listChanged ? [p.text("notice.listChanged")] : []),
  ];
  const button = (
    label: "ui.previousPage" | "ui.nextPage" | "ui.firstPage",
    move: Moves["next"],
  ) => (
    <Button
      variant="secondary"
      compact
      isDisabled={disabled || loading || move === null}
      onPress={() => {
        showStart(top);
        move?.();
      }}
    >
      {p.text(label)}
    </Button>
  );
  return (
    <div className="page-moves" role="group" aria-label={p.text("ui.pages")}>
      {button("ui.previousPage", previous)}
      <span role="status">{p.text("ui.pageNumber", { page: p.integer(number) })}</span>
      {button("ui.nextPage", next)}
      {/* Always there, so that a notice is announced when it comes, and only then. */}
      <span role="status">{notices.join(" ")}</span>
      {listChanged ? button("ui.firstPage", first) : null}
    </div>
  );
};

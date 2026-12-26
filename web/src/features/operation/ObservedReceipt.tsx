import { OperationIdentity } from "./OperationIdentity";
import { useOperationObservation } from "../../hooks/useOperationObservation";
import { usePresentation } from "../../presentation/context";
import { NoticeView } from "../../presentation/Message";
import { ScreenView } from "../../ui/ScreenView";

/** Every disclosure comes from the current caller's operation observation. */
export const ObservedReceipt = ({ operationId }: { operationId: string }) => {
  const observation = useOperationObservation(operationId);
  const p = usePresentation();
  const notice = observation.message;
  const retryable =
    notice !== null &&
    ((notice.kind === "diagnostic" && notice.diagnostic.code === "RATE_LIMITED") ||
      (notice.kind === "local" &&
        (notice.reason === "unreachable" || notice.reason === "responseTimeout")));
  const { receipt } = observation;
  return (
    <>
      {receipt?.basis.kind === "SNAPSHOT" ? (
        <ScreenView
          embedded
          copyReferences
          view={receipt.screen}
          timeZone={receipt.basis.observation.timeZone}
        />
      ) : (
        <p>{p.text("label.recordedChange")}</p>
      )}
      <OperationIdentity operationId={operationId} view={receipt?.screen} />
      {observation.loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      {observation.message === null ? null : (
        <p role="alert">
          <NoticeView value={observation.message} />
        </p>
      )}
      {retryable ? (
        <button
          type="button"
          disabled={observation.loading}
          onClick={() => void observation.observe()}
        >
          {p.text("ui.tryAgain")}
        </button>
      ) : null}
    </>
  );
};

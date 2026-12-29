import { OperationIdentity } from "./OperationIdentity";
import { withoutTechnicalRegions } from "./technicalRegions";
import { useOperationObservation } from "../../hooks/useOperationObservation";
import { usePresentation } from "../../presentation/context";
import { NoticeView } from "../../presentation/Message";
import { ScreenView } from "../../ui/ScreenView";

type Observation = ReturnType<typeof useOperationObservation>;
const isRetryable = (notice: Observation["message"]): boolean =>
  notice !== null &&
  ((notice.kind === "diagnostic" && notice.diagnostic.code === "RATE_LIMITED") ||
    (notice.kind === "local" &&
      (notice.reason === "unreachable" || notice.reason === "responseTimeout")));
/** What the receipt says and in which time zone, once it may be shown. */
const shownReceipt = ({ receipt }: Observation) =>
  receipt?.basis.kind === "SNAPSHOT"
    ? { screen: receipt.screen, timeZone: receipt.basis.observation.timeZone }
    : { screen: null, timeZone: "UTC" };
/** Every disclosure comes from the current caller's operation observation. */
export const ObservedReceipt = ({ operationId }: { operationId: string }) => {
  const observation = useOperationObservation(operationId);
  const p = usePresentation();
  const { screen, timeZone } = shownReceipt(observation);
  return (
    <>
      {screen === null ? (
        <p>{p.text("label.recordedChange")}</p>
      ) : (
        <ScreenView
          embedded
          copyReferences
          view={withoutTechnicalRegions(screen)}
          timeZone={timeZone}
        />
      )}
      <OperationIdentity operationId={operationId} view={screen} timeZone={timeZone} />
      {observation.loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      {observation.message === null ? null : (
        <p role="alert">
          <NoticeView value={observation.message} />
        </p>
      )}
      {isRetryable(observation.message) ? (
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

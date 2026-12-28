import { recommendedActions, type HumanAdvice } from "@contracts/client";
import { TechnicalDetails } from "../ui/TechnicalDetails";
import { ScreenView } from "../ui/ScreenView";
import { SuppliedMessage } from "../ui/SuppliedMessage";
import { IdentifierValue } from "../components/IdentifierValue";
import { CopyValue } from "../components/CopyValue";
import type { OutcomeNotice } from "../protocol/notices";
import { usePresentation } from "./context";
import type { MessageArgs, MessageKey, Values } from "./types";

type Props<K extends MessageKey> = { id: K } & (MessageArgs[K] extends Readonly<
  Record<string, never>
>
  ? { values?: never }
  : { values: MessageArgs[K] });
export const Message = <K extends MessageKey>({ id, values }: Props<K>) => {
  const p = usePresentation();
  // oxlint-disable-next-line typescript/no-unsafe-type-assertion -- The prop union is checked at call sites and rendering uses the catalog shape validator.
  return <>{p.text(id, ...([values] as Values<K>))}</>;
};
const NextStep = ({ action }: { action: HumanAdvice["action"] }) => {
  const p = usePresentation();
  const key = recommendedActions[action].guidanceKey;
  return key === null ? null : (
    <>
      {" "}
      <span>{p.text(key)}</span>
    </>
  );
};

export const NoticeView = ({ value }: { value: OutcomeNotice }) => {
  const p = usePresentation();
  if (value.kind === "pending") {
    return <ScreenView view={value.screen} timeZone="UTC" />;
  }
  if (value.kind === "humanIssues") {
    return (
      <>
        {value.issues.map((issue) => (
          <span key={JSON.stringify(issue)} className="input-issue">
            <SuppliedMessage message={issue.message} timeZone="UTC" inputIssue />
          </span>
        ))}
      </>
    );
  }
  if (value.kind === "human") {
    return (
      <>
        <SuppliedMessage message={value.advice.message} timeZone="UTC" />
        <NextStep action={value.advice.action} />
      </>
    );
  }
  return (
    <>
      {value.kind === "accepted" ? (
        <>
          <span className="recovery-state" data-state="RECORDED">
            {p.text("label.recorded")}
          </span>
          <TechnicalDetails subject={`operation ${value.operationId}`}>
            <IdentifierValue value={value.operationId} />
            <CopyValue label={p.fieldLabel("operationId")} value={value.operationId} />
          </TechnicalDetails>
        </>
      ) : (
        <>
          {p.notice(value)}
          {value.kind === "fault" ? <NextStep action={value.fault.action} /> : null}
        </>
      )}
      {value.kind === "local" && value.reason === "definitionMismatch" ? (
        <button
          type="button"
          onClick={() => {
            window.location.reload();
          }}
        >
          {p.text("ui.reloadContract")}
        </button>
      ) : null}
    </>
  );
};

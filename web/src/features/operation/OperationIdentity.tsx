import type { Screen } from "@contracts/client";
import { CopyValue } from "../../components/CopyValue";
import { IdentifierValue } from "../../components/IdentifierValue";
import { usePresentation } from "../../presentation/context";
import { TechnicalDetails } from "../../ui/TechnicalDetails";

/** The operation's ID, unless the screen beside it shows it among its own details. */
export const OperationIdentity = ({
  operationId,
  view,
}: {
  operationId: string;
  view: Screen | undefined | null;
}) => {
  const p = usePresentation();
  if (view?.regions.some((region) => region.role === "DETAILS") === true) {
    return null;
  }
  return (
    <TechnicalDetails>
      <dl>
        <dt>{p.fieldLabel("operationId")}</dt>
        <dd>
          <IdentifierValue value={operationId} />
          <CopyValue label={p.fieldLabel("operationId")} value={operationId} />
        </dd>
      </dl>
    </TechnicalDetails>
  );
};

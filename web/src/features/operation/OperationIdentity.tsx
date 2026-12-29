import type { Screen } from "@contracts/client";
import { CopyValue } from "../../components/CopyValue";
import { IdentifierValue } from "../../components/IdentifierValue";
import { usePresentation } from "../../presentation/context";
import { RegionBody } from "../../ui/regions/RegionBody";
import { TechnicalDetails } from "../../ui/TechnicalDetails";
import { technicalRegions } from "./technicalRegions";

/**
 * The operation's ID, or the receipt's own technical details once they may be shown. Details that
 * the person opened stay open when an answer arrives or leaves the page.
 */
export const OperationIdentity = ({
  operationId,
  view,
  timeZone,
}: {
  operationId: string;
  view: Screen | undefined | null;
  timeZone: string;
}) => {
  const p = usePresentation();
  const regions = technicalRegions(view);
  return (
    <TechnicalDetails subject={`operation ${operationId}`} className="screen-details">
      {regions.length > 0 ? (
        regions.map((region) => (
          <RegionBody key={region.role} region={region} timeZone={timeZone} />
        ))
      ) : (
        <dl>
          <dt>{p.fieldLabel("operationId")}</dt>
          <dd>
            <IdentifierValue value={operationId} />
            <CopyValue label={p.fieldLabel("operationId")} value={operationId} />
          </dd>
        </dl>
      )}
    </TechnicalDetails>
  );
};

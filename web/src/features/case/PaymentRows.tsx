import type { Affordance, RegionContent } from "@contracts/client";
import { DataTable } from "../../ui/DataTable";

export const PaymentRows = ({
  content,
  emptyId,
  zone,
  onAction,
}: {
  content: Extract<RegionContent, { kind: "TABLE" }>;
  emptyId?: string | undefined;
  zone: string;
  onAction: (action: Affordance, origin?: string) => void;
}) => (
  <DataTable
    view={{ kind: "TABLE", columns: content.columns, rows: content.rows }}
    emptyId={emptyId}
    timeZone={zone}
    onAction={(action, _row, origin) => {
      onAction(action, origin);
    }}
  />
);

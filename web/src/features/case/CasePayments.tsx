import { Section } from "../../ui/Section";
import type { Affordance, Region } from "@contracts/client";
import { useState, type ReactNode } from "react";
import { CasePaymentPages } from "./CasePaymentPages";
import { PaymentRows } from "./PaymentRows";

import type { CurrentCase } from "../../protocol/types";
import { usePresentation } from "../../presentation/context";
import { renderCatalogKey } from "../../presentation/messages";
import { Entries } from "../../ui/regions/Entries";
import { MoneyMeter } from "../../ui/regions/MoneyMeter";
import { Button } from "../../ui/Button";
import { TaskControls } from "../../ui/TaskControls";
import {} from "./payments.css";
type PaymentTable = Extract<Region["content"], { kind: "TABLE" }>;
const PaymentPreview = ({
  content,
  emptyId,
  total,
  zone,
  onAction,
  onExpand,
}: {
  content: PaymentTable;
  emptyId: string | undefined;
  total: number | null;
  zone: string;
  onAction: (action: Affordance, origin?: string) => void;
  onExpand: () => void;
}) => {
  const p = usePresentation();
  return (
    <>
      {content.rows.length > 0 ? (
        <PaymentRows content={content} emptyId={emptyId} zone={zone} onAction={onAction} />
      ) : null}
      {content.rows.length === 0 && emptyId !== undefined ? (
        <p className="payments-empty">{renderCatalogKey(p, emptyId)}</p>
      ) : null}
      {total !== null && total > content.rows.length ? (
        <Button variant="secondary" onPress={onExpand}>
          {p.text("ui.showAllPayments")}
        </Button>
      ) : null}
    </>
  );
};
const PaymentDecisionEntries = ({
  sections,
  zone,
}: {
  sections: NonNullable<PaymentTable["sections"]>;
  zone: string;
}) => {
  const p = usePresentation();
  const entries = sections.flatMap((section) => section.entries);
  return (
    <>
      {entries.length === 0 ? null : <Entries entries={entries} timeZone={zone} />}
      {sections.map((section) =>
        section.entries.length === 0 && section.emptyId !== undefined ? (
          <p key={section.titleId} className="payments-empty">
            {renderCatalogKey(p, section.emptyId)}
          </p>
        ) : null,
      )}
    </>
  );
};
export const CasePayments = ({
  children,
  region,
  current,
  onAct,
  onChanged,
}: {
  children?: ReactNode;
  region: Region;
  current: CurrentCase;
  onAct: (action: Affordance, origin?: string) => void;
  onChanged: () => void;
}) => {
  const p = usePresentation();
  const owner = `${current.subject.caseId}:${current.subject.revision}`;
  const [expanded, setExpanded] = useState<string | null>(null);
  if (region.content.kind !== "TABLE") {
    return null;
  }
  const { content } = region;
  const { meter } = content;
  const total = region.count?.value ?? null;
  const zone = current.basis.observation.timeZone;
  return (
    <Section
      id="case-payments-title"
      className="case-payments"
      data-region="PAYMENTS"
      count={region.count}
      title={renderCatalogKey(p, region.titleId ?? "label.paymentDecisionAndPayments")}
      actions={<TaskControls actions={region.actions ?? []} compact onAction={onAct} />}
    >
      <PaymentDecisionEntries sections={content.sections ?? []} zone={zone} />
      {children}
      {meter === undefined ? null : <MoneyMeter meter={meter} timeZone={zone} />}
      {expanded === owner && total !== null ? (
        <CasePaymentPages current={current} onAction={onAct} onChanged={onChanged} />
      ) : (
        <PaymentPreview
          content={content}
          emptyId={region.emptyId}
          total={total}
          zone={zone}
          onAction={onAct}
          onExpand={() => {
            setExpanded(owner);
          }}
        />
      )}
    </Section>
  );
};

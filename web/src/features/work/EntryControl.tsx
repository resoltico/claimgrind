import type { OperationBinding } from "@contracts/client";
import { useCallback, useEffect, useEffectEvent, useMemo } from "react";
import type { ServiceResponse } from "../../api/service";
import { useEndpointPage } from "../../hooks/useEndpointPage";
import { allActions, type OperationAffordance } from "../../operation/affordances";
import type { entryReadOf, EntryRead } from "../../operation/entryControls";
import { sameCaseAction } from "../../operation/operationConflict";

const entryPage = (reply: ServiceResponse<EntryRead["from"]>) => {
  if (reply.outcome.kind !== "SUCCEEDED") {
    return null;
  }
  const { document } = reply.outcome;
  return document.basis.kind === "SNAPSHOT"
    ? {
        items: allActions(document),
        nextCursor: document.nextCursor,
        basis: document.basis.observation,
        screen: document.screen,
        disclosure: document.disclosure,
      }
    : null;
};
type Offered = ReturnType<typeof allActions>[number];
type EntryPage = NonNullable<ReturnType<typeof entryPage>>;

/**
 * Reads one entry again whose control a refusal took, page by page until it is found. The answer
 * about its case does not hold every entry. A read that fails is tried again with the next answer
 * about the case.
 */
export const EntryControl = ({
  read,
  entry,
  caseId,
  onOffered,
  onWithdrawn,
}: {
  read: NonNullable<ReturnType<typeof entryReadOf>>;
  entry: Readonly<{ task: string; binding: OperationBinding }>;
  caseId: string;
  onOffered: (action: OperationAffordance) => void;
  /** Must stay the same function, because another one starts the read again. */
  onWithdrawn: () => void;
}) => {
  const { from, input: request, identity } = read;
  const target = useMemo(() => ({ kind: "ID" as const, caseId }), [caseId]);
  const input = useCallback(
    (cursor: string | null) => request(target, identity, cursor),
    [request, target, identity],
  );
  const page = useEndpointPage<EntryRead["from"], Offered, EntryPage>(
    from,
    input,
    entryPage,
    onWithdrawn,
  );
  const offered = page.items.find(
    (action): action is OperationAffordance =>
      action.blocked === null && sameCaseAction(entry, action),
  );
  const answered = !page.loading && page.message === null && page.page !== null;
  const settle = useEffectEvent((next: string | null) => {
    if (offered !== undefined) {
      onOffered(offered);
    } else if (next === null) {
      onWithdrawn();
    } else {
      void page.load(next);
    }
  });
  const { cursor } = page;
  useEffect(() => {
    if (answered) {
      settle(cursor);
    }
  }, [answered, cursor]);
  return null;
};

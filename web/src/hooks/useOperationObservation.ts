import type { HumanDocument } from "@contracts/client";
import { apiEndpoints } from "../api/service";
import { useRequesterContext } from "./useRequesterContext";
import { useLayoutEffect, useState } from "react";
import { useEndpointCache } from "./EndpointProvider";
import { useEndpoint } from "./useEndpoint";
const useObservedAttachmentReceipt = (receipt: HumanDocument | null) => {
  const cache = useEndpointCache();
  useLayoutEffect(() => {
    if (receipt !== null) {
      cache?.observeAttachmentReceipt(receipt);
    }
  }, [cache, receipt]);
  return receipt !== null && cache?.permitsAttachmentReceipt(receipt) !== false ? receipt : null;
};

type Lookup = NonNullable<
  ReturnType<typeof useEndpoint<typeof apiEndpoints.operationGet>>["value"]
>["outcome"];
const recordedDocument = (outcome: Lookup | undefined) =>
  outcome?.kind === "ACCEPTED" ? outcome.document : null;
/** A pending operation has its own screen, which tells until when it may still be recorded. */
const pendingScreen = (outcome: Lookup | undefined) =>
  outcome?.kind === "PENDING" ? outcome.document.screen : null;

export const useOperationObservation = (initialOperationId = "") => {
  const [operationId, setOperationId] = useState(initialOperationId);
  const [submitted, setSubmitted] = useState<string | null>(
    initialOperationId === "" ? null : initialOperationId,
  );
  const requester = useRequesterContext();
  const installationId = requester?.subject.installationId;
  const query = useEndpoint(
    apiEndpoints.operationGet,
    { operationId: submitted ?? "" },
    submitted !== null && installationId !== undefined,
    JSON.stringify([installationId, requester?.subject.actorId]),
    installationId,
  );
  const outcome = submitted === null ? undefined : query.value?.outcome;
  const receipt = useObservedAttachmentReceipt(recordedDocument(outcome));
  const pending = pendingScreen(outcome);
  const changeOperationId = (value: string): void => {
    setOperationId(value);
    setSubmitted(null);
  };
  const observe = (): Promise<void> => {
    if (operationId !== "") {
      if (submitted === operationId && !query.loading) {
        query.reload();
      } else if (submitted !== operationId) {
        setSubmitted(operationId);
      }
    }
    return Promise.resolve();
  };
  return {
    operationId,
    setOperationId: changeOperationId,
    receipt,
    pending,
    message: submitted === null || pending !== null ? null : query.message,
    loading: submitted !== null && query.loading,
    observe,
  };
};

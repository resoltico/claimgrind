import { useEffect, useEffectEvent, useRef } from "react";
import { useHeldFacts } from "../hooks/EndpointProvider";
import { useRequesterContext } from "../hooks/useRequesterContext";
import type { RecoveryRecord } from "../protocol/recoveryJournal";
import { objectIdentity } from "../utils/objectIdentity";
import { useRecovery } from "./RecoveryContext";

/**
 * While a card is on screen, its answer is renewed with the rest of the page. After a mask, or when
 * its time ended all the same, the operation is asked about again once access is confirmed.
 */
export const useAnswerRenewal = (record: RecoveryRecord) => {
  const { answered, renew, expire } = useRecovery();
  const requester = useRequesterContext();
  const sent = answered[record.attemptId];
  useHeldFacts(sent ?? null, { refresh: () => renew(record), expire });
  // One attempt for each confirmation, so that a failing server is not asked at once.
  const attempted = useRef<number | null>(null);
  const granted = requester === null ? null : objectIdentity(requester);
  const hidden = sent === null;
  const askAgain = useEffectEvent(() => {
    void renew(record);
  });
  useEffect(() => {
    if (hidden && granted !== null && attempted.current !== granted) {
      attempted.current = granted;
      askAgain();
    }
  }, [hidden, granted]);
};

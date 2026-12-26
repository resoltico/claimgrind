import { useEffect, useEffectEvent, useState } from "react";
import { useOpenings } from "../../hooks/EndpointProvider";
import { openedWith, type OperationOpening } from "../../operation/opening";

type Opened = NonNullable<ReturnType<typeof openedWith>>;
type Contents = Pick<Opened, "current"> & Partial<Opened>;

/**
 * What an editor works from. A refusal releases the facts. An editor that is on the page then goes
 * on with the case's identifier and what the person entered. One that mounts later does not open.
 */
export const useOpened = (
  opening: OperationOpening,
  onReleased: () => void,
): (Pick<OperationOpening, "caseId" | "binding"> & Contents) | null => {
  const contents = openedWith(useOpenings(), opening);
  const [opens, setOpens] = useState(contents !== null);
  if (!opens && contents !== null) {
    // The page forgot the released opening and gives a fresh one.
    setOpens(true);
  }
  const released = useEffectEvent(onReleased);
  useEffect(() => {
    if (!opens) {
      released();
    }
  }, [opens]);
  if (!opens) {
    return null;
  }
  const { caseId, binding } = opening;
  return contents === null ? { caseId, binding, current: null } : { ...contents, caseId, binding };
};

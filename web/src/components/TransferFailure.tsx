import { useEffect, useMemo } from "react";
import type { TransferFailed, Transfers } from "../hooks/transfers";
import { NoticeView } from "../presentation/Message";

/** Why a transfer ended without a file. It is announced once, and only shown again after a mask. */
export const TransferFailure = ({
  transfers,
  end,
}: {
  transfers: Transfers;
  end: TransferFailed;
}) => {
  const announces = useMemo(() => !transfers.announced(end), [transfers, end]);
  useEffect(() => {
    transfers.announce(end);
  }, [transfers, end]);
  return (
    <p role={announces ? "alert" : undefined}>
      <NoticeView value={end.notice} />
    </p>
  );
};

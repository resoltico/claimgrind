import type { RegionContent } from "@contracts/client";
import { SuppliedMessage } from "../SuppliedMessage";
import { PresentedValue } from "../../components/PresentedValue";
import { Icon } from "../icons";
import "./notice.css";
export const Notice = ({
  content,
  timeZone,
  isAnnounced,
}: {
  content: Extract<RegionContent, { kind: "NOTICE" }>;
  timeZone: string;
  isAnnounced: boolean;
}) => {
  const occurrences = new Map<string, number>();
  return content.notices.map((notice) => {
    const occurrence = occurrences.get(notice.messageId) ?? 0;
    occurrences.set(notice.messageId, occurrence + 1);
    return (
      <div
        key={`${notice.messageId}:${occurrence}`}
        className="region-notice"
        data-tone={notice.tone}
        role={isAnnounced ? undefined : "status"}
      >
        <Icon name="check" />
        <div>
          <p>
            <SuppliedMessage
              message={{ messageId: notice.messageId, arguments: notice.arguments ?? [] }}
              timeZone={timeZone}
            />
          </p>
          {notice.reason === undefined ? null : (
            <PresentedValue value={notice.reason} timeZone={timeZone} />
          )}
        </div>
      </div>
    );
  });
};

import type { Notice, OutcomeNotice } from "../protocol/notices";
import { diagnosticMessageKeys } from "@contracts/messages";
import { exactInteger, recordedTime } from "./format";
import { renderKey, translate, renderCatalogKey } from "./messages";
import type { MessageKey } from "./types";
import type { Preferences } from "./preferences";

const localMessageKey = (reason: Extract<Notice, { kind: "local" }>["reason"]): MessageKey => {
  switch (reason) {
    case "invalidAmountFormat":
      return "ui.invalidAmountFormat";
    case "downloadFailed":
      return "ui.downloadFailed";
    case "reviewChanged":
      return "diagnostic.REVISION_CONFLICT";
    case "resourceUnavailable":
      return "ui.resourceUnavailable";
    case "recoveryCleanupUnavailable":
      return "notice.recoveryCleanupUnavailable";
    case "recoveryCoordinationUnavailable":
      return "ui.recoveryCoordinationUnavailable";
    case "recoveryListingUnavailable":
      return "ui.recoveryListingUnavailable";
    case "recoveryUnavailable":
      return "ui.recoveryUnavailable";
    case "approvalMissed":
      return "ui.approval.missed";
    case "unresolved":
      return "ui.operationUnresolved";
    case "incomplete":
      return "ui.incompleteResponse";
    default:
      return `notice.${reason}`;
  }
};
const renderClientNotice = (
  preferences: Preferences,
  notice: Extract<Notice, { kind: "client" }>,
): string => {
  switch (notice.reason) {
    case "attachmentTooLarge":
      return translate(preferences, "label.attachmentFileTooLarge", {
        actualBytes: exactInteger(String(notice.actualBytes), preferences.displayLocale),
        maximumBytes: exactInteger(String(notice.maximumBytes), preferences.displayLocale),
      });
    case "attachmentChanged":
      return renderKey(preferences, "label.attachmentFileChanged");
    case "attachmentUnreadable":
      return renderKey(preferences, "label.attachmentFileUnreadable");
    case "attachmentPreparationFailed":
      return renderKey(preferences, "ui.attachmentPreparationFailed");
    case "attachmentSingleFile":
      return renderKey(preferences, "label.attachmentSingleFile");
    case "attachmentPreviewFailed":
      return renderKey(preferences, "ui.attachmentPreviewFailed");
    case "attachmentPreviewEnded":
      return renderKey(preferences, "ui.attachmentPreviewEnded");
    case "sessionTerminationUnconfirmed":
      return renderKey(preferences, "ui.sessionTerminationUnconfirmed");
  }
};
export const renderNotice = (
  preferences: Preferences,
  notice: Exclude<OutcomeNotice, { kind: "human" | "humanIssues" }>,
): string => {
  switch (notice.kind) {
    case "local": {
      const key = localMessageKey(notice.reason);
      return renderKey(preferences, key);
    }
    case "client":
      return renderClientNotice(preferences, notice);
    case "fault":
      return renderKey(preferences, notice.fault.messageId);
    case "diagnostic":
      return renderKey(preferences, diagnosticMessageKeys[notice.diagnostic.code]);
    case "invalidHttp":
      return translate(preferences, "notice.invalidHttp", {
        status: exactInteger(String(notice.status), preferences.displayLocale),
      });
    case "pending":
      return notice.screen.regions
        .flatMap((region) =>
          region.content.kind === "NOTICE"
            ? region.content.notices.flatMap((item) => [
                renderCatalogKey(preferences, item.messageId),
                ...(item.reason?.kind === "INSTANT"
                  ? [recordedTime(item.reason.value, "UTC", preferences.displayLocale)]
                  : []),
              ])
            : [],
        )
        .join(" ");
    case "accepted":
      return translate(preferences, "notice.accepted", { operationId: notice.operationId });
  }
};

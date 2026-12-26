import { Button } from "../ui/Button";
import { ActionMenu } from "../ui/ActionMenu";
import type { ExportRequest } from "@contracts/client";
import { routeRevisionSnapshot } from "../routing/navigation";
import { useTransfer } from "../hooks/EndpointProvider";
import { transferFailed } from "../hooks/transfers";
import { useSettingsDetour } from "../hooks/SettingsDetourContext";
import { useRequesterContext } from "../hooks/useRequesterContext";
import { useSessionContext } from "../session/SessionContext";
import { csvExportNotice, requestCsvExport } from "../api/csvExport";
import { saveFile } from "../api/saveFile";
import type { OwnerScope } from "../protocol/ownerScope";
import { localNotice } from "../protocol/notices";
import { NoticeView } from "../presentation/Message";
import { usePresentation } from "../presentation/context";

const exportOwner = (
  state: ReturnType<typeof useSessionContext>["state"],
  requester: ReturnType<typeof useRequesterContext>,
): OwnerScope | null =>
  state.kind === "authenticated" && requester !== null
    ? {
        serviceOrigin: window.location.origin,
        installationId: requester.subject.installationId,
        actorId: requester.subject.actorId,
        sessionEpoch: state.epoch,
      }
    : null;

const ExportFeedback = ({ view }: { view: ReturnType<typeof useTransfer>["view"] }) => {
  const p = usePresentation();
  return (
    <>
      <p className="sr-only" aria-live="polite" aria-atomic="true">
        {view.kind === "SAVED" ? p.text("ui.csvDownloadStarted") : ""}
      </p>
      {view.kind === "FAILED" ? (
        <p role="alert">
          <NoticeView value={view.notice} />
        </p>
      ) : null}
    </>
  );
};

export const CsvExportButton = ({
  selection,
  available = true,
  label = "label.exportCsv",
  menu,
}: {
  selection: ExportRequest;
  available?: boolean;
  menu?: { label: string; report: string; onReport: () => void };
  label?: "label.exportCsv" | "ui.exportCasesCsv" | "ui.exportReportCsv";
}) => {
  const p = usePresentation();
  const requester = useRequesterContext();
  const { state } = useSessionContext();
  const owner = exportOwner(state, requester);
  const paused = useSettingsDetour()?.paused === true;
  const admitted = available && !paused && owner !== null;
  const name = `csv:${selection.query}`;
  const { transfers, view } = useTransfer(name, owner);
  const download = () => {
    if (!admitted || state.kind !== "authenticated") {
      return;
    }
    void transfers.start(
      name,
      {
        subject: selection.query,
        owner,
        visit: routeRevisionSnapshot(),
        failure: localNotice("downloadFailed"),
      },
      async (signal) => {
        const result = await requestCsvExport(selection, state.token, owner, signal);
        return () => {
          if (result.kind === "outcome" && result.value.kind === "DOWNLOAD") {
            const { bytes, filename } = result.value.document;
            saveFile(bytes, "text/csv;charset=utf-8", filename);
            return { kind: "SAVED" };
          }
          return transferFailed(csvExportNotice(result) ?? localNotice("downloadFailed"));
        };
      },
    );
  };
  const disabled = !admitted || view.kind === "RUNNING";
  return (
    <div className="csv-export">
      {menu === undefined ? (
        <Button variant="secondary" isDisabled={disabled} onPress={download}>
          {p.text(label)}
        </Button>
      ) : (
        <ActionMenu
          variant="secondary"
          compact={false}
          label={menu.label}
          items={[
            {
              id: "csv",
              label: p.text(label),
              disabled,
              select: download,
            },
            { id: "report", label: menu.report, select: menu.onReport },
          ]}
        />
      )}
      <ExportFeedback view={view} />
    </div>
  );
};

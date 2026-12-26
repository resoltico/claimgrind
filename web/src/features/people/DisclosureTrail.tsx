import { DirectoryPersonPicker } from "../../components/DirectoryPersonPicker";
import { isCanonicalUuid } from "../../protocol/uuid";
import { useDocumentTitle } from "../../hooks/useDocumentTitle";
import { Page } from "../../ui/Page";
import { TextInput } from "../../ui/TextField";
import { useCallback, useState } from "react";
import type { RegionRow, RequestByEndpoint } from "@contracts/client";
import { termKeys } from "@contracts/messages";
import { apiEndpoints, type ServiceResponse } from "../../api/service";
import { useEndpointPage } from "../../hooks/useEndpointPage";
import { usePresentation } from "../../presentation/context";
import { NoticeView } from "../../presentation/Message";
import { isTerm } from "../../presentation/terms";
import { ListFooter } from "../../ui/ListFooter";
import { Toolbar } from "../../ui/Toolbar";
import { ResultPages } from "../../ui/ResultPages";
import { Select } from "../../ui/Select";

const endpoint = apiEndpoints.disclosureTrail;
type TrailSelection = Omit<RequestByEndpoint[typeof endpoint], "cursor" | "limit">;

const select = (reply: ServiceResponse<typeof endpoint>) => {
  if (reply.outcome.kind !== "SUCCEEDED") {
    return null;
  }
  const { document } = reply.outcome;
  if (document.basis.kind !== "SNAPSHOT") {
    return null;
  }
  return {
    items: document.screen.regions.flatMap((region) =>
      region.content.kind === "TABLE" ? region.content.rows : [],
    ),
    nextCursor: document.nextCursor,
    basis: document.basis.observation,
    screen: document.screen,
    disclosure: document.disclosure,
  };
};

const textField = (data: FormData, name: string) => {
  const value = data.get(name);
  return typeof value === "string" && value.trim() !== "" ? value.trim() : undefined;
};

const trailSelection = (form: HTMLFormElement, kind: string, actorId: string): TrailSelection => {
  const fields = new FormData(form);
  const caseTarget = textField(fields, "caseTarget");
  const fromDate = textField(fields, "fromDate");
  const throughDate = textField(fields, "throughDate");
  let target: Pick<TrailSelection, "caseId" | "caseReference"> = {};
  if (caseTarget !== undefined) {
    target = isCanonicalUuid(caseTarget) ? { caseId: caseTarget } : { caseReference: caseTarget };
  }
  return {
    ...(actorId === "" ? {} : { actorId }),
    ...target,
    ...(fromDate === undefined ? {} : { fromDate }),
    ...(throughDate === undefined ? {} : { throughDate }),
    ...(isTerm("disclosureKind", kind) ? { kind } : {}),
  };
};

const trailKinds = Object.keys(termKeys.disclosureKind).filter((kind) =>
  isTerm("disclosureKind", kind),
);

const TrailFilters = ({ apply }: { apply: (selection: TrailSelection) => void }) => {
  const p = usePresentation();
  const [kind, setKind] = useState("");
  const [actor, setActor] = useState("");
  const [rangeError, setRangeError] = useState(false);
  return (
    <form
      aria-label={p.text("endpoint.disclosure.trail.label")}
      onSubmit={(event) => {
        event.preventDefault();
        const selection = trailSelection(event.currentTarget, kind, actor);
        if (
          selection.fromDate !== undefined &&
          selection.throughDate !== undefined &&
          selection.fromDate > selection.throughDate
        ) {
          setRangeError(true);
        } else {
          setRangeError(false);
          apply(selection);
        }
      }}
    >
      <Toolbar>
        <DirectoryPersonPicker selected={actor} change={setActor} />
        <div className="text-field">
          <label htmlFor="trail-case">{p.text("ui.disclosureCaseSelector")}</label>
          <TextInput id="trail-case" name="caseTarget" type="text" autoComplete="off" dir="ltr" />
        </div>
        <Select
          id="trail-kind"
          label={p.text("input.disclosureKind.label")}
          value={kind}
          options={[
            { value: "", label: p.text("label.disclosureAnyKind") },
            ...trailKinds.map((eventKind) => ({
              value: eventKind,
              label: p.term("disclosureKind", eventKind),
            })),
          ]}
          onChange={setKind}
        />
        <div className="text-field">
          <label htmlFor="trail-from">{p.text("input.disclosureFromDate.label")}</label>
          <TextInput
            id="trail-from"
            name="fromDate"
            type="date"
            onChange={() => {
              setRangeError(false);
            }}
          />
        </div>
        <div className="text-field">
          <label htmlFor="trail-through">{p.text("input.disclosureThroughDate.label")}</label>
          <TextInput
            id="trail-through"
            name="throughDate"
            type="date"
            aria-invalid={rangeError || undefined}
            aria-describedby={rangeError ? "trail-date-range" : undefined}
            onChange={() => {
              setRangeError(false);
            }}
          />
        </div>
        {rangeError ? (
          <p id="trail-date-range" role="alert">
            {p.text("diagnostic.DISCLOSURE_DATE_RANGE")}
          </p>
        ) : null}
        <button type="submit">{p.text("ui.applyFilters")}</button>
      </Toolbar>
    </form>
  );
};

type TrailPage = NonNullable<ReturnType<typeof select>>;
export const DisclosureTrail = () => {
  const p = usePresentation();
  useDocumentTitle(p.text("endpoint.disclosure.trail.label"));
  const [selection, setSelection] = useState<TrailSelection>({});
  const input = useCallback(
    (cursor: string | null) => ({
      ...selection,
      limit: 50,
      ...(cursor === null ? {} : { cursor }),
    }),
    [selection],
  );
  const page = useEndpointPage<typeof endpoint, RegionRow, TrailPage>(endpoint, input, select);
  const load = (cursor: string) => {
    document.getElementById("disclosure-trail-title")?.focus({ preventScroll: true });
    void page.load(cursor);
  };
  return (
    <Page
      id="disclosure-trail-title"
      title={p.text("endpoint.disclosure.trail.label")}
      className="disclosure-trail"
    >
      <TrailFilters apply={setSelection} />
      {page.loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      {page.message === null ? null : (
        <div role="alert">
          <NoticeView value={page.message} />
        </div>
      )}
      <ResultPages views={page.views} />
      <ListFooter
        basis={page.page?.basis ?? null}
        continuation={page.cursor}
        loading={page.loading}
        refreshFailed={page.refreshFailed}
        load={load}
        refresh={
          page.page === null || page.message !== null
            ? () => {
                void page.load(null);
              }
            : page.refresh
        }
      />
    </Page>
  );
};

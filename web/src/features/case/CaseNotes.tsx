import { Section } from "../../ui/Section";
import { TextArea } from "../../ui/TextArea";
import { isNarrativeCreationId } from "../../operation/metadata";
import { apiEndpoints } from "../../api/service";
import { isOperationAffordance, type OperationAffordance } from "../../operation/affordances";
import { caseLinkId } from "../../routing/coreLinks";
import { useInlineNoteDraft, type NoteIntent } from "./InlineNoteDraft";

import type { RegionRow, HumanResponseByEndpoint, Screen } from "@contracts/client";
import { TaskControls } from "../../ui/TaskControls";
import { useCallback, useId, useLayoutEffect, useState } from "react";

import type { CurrentCase } from "../../protocol/types";
import { useEndpointPage, useNewRefusal } from "../../hooks/useEndpointPage";
import { usePresentation } from "../../presentation/context";
import { renderCatalogKey } from "../../presentation/messages";
import { PresentedValue } from "../../components/PresentedValue";
import { NoticeView } from "../../presentation/Message";
import { Button } from "../../ui/Button";
import {} from "./notes.css";

type NoteRow = RegionRow;
const select = (reply: HumanResponseByEndpoint[typeof apiEndpoints.caseNotes]) => {
  if (reply.outcome.kind !== "SUCCEEDED") {
    return null;
  }
  const doc = reply.outcome.document;
  if (doc.basis.kind !== "SNAPSHOT") {
    return null;
  }
  return {
    items: doc.screen.regions.flatMap((region) =>
      region.content.kind === "TABLE" ? region.content.rows : [],
    ),
    caseId:
      doc.links.flatMap((named) =>
        named.rel === "OPEN_CASE" && caseLinkId(named.link) !== undefined
          ? [caseLinkId(named.link)!]
          : [],
      )[0] ?? null,
    nextCursor: doc.nextCursor,
    basis: doc.basis.observation,
    screen: doc.screen,
    disclosure: doc.disclosure,
  };
};
type Page = NonNullable<ReturnType<typeof select>>;

const noteCounts = (view: Screen) => {
  const region = view.regions.find((item) => item.role === "NOTES");
  const content = region?.content;
  return {
    shown: content?.kind === "TABLE" ? content.rows.length : 0,
    total: region?.count?.value ?? null,
  };
};

const pageKey = (view: Screen): string => {
  const content = view.regions.find((item) => item.role === "NOTES")?.content;
  return content?.kind === "TABLE" ? (content.rows[0]?.key ?? "empty") : "empty";
};
const NoteRows = ({
  view,
  zone,
  onRemove,
}: {
  view: Screen;
  zone: string;
  onRemove?: (action: OperationAffordance) => void;
}) => {
  const id = useId();
  const p = usePresentation();
  const content = view.regions.find((region) => region.role === "NOTES")?.content;
  if (content?.kind !== "TABLE") {
    return null;
  }
  return (
    <ul className="note-list">
      {content.rows.map((row) => (
        <li key={row.key}>
          {row.values.map((value, index) =>
            content.columns[index]?.key === "noteText" ? (
              <div className="note-text" key={content.columns[index]?.key}>
                <PresentedValue value={value} timeZone={zone} />
              </div>
            ) : null,
          )}
          <div className="note-author" id={`${id}-${row.key}`}>
            {row.values.map((value, index) =>
              content.columns[index]?.key === "noteText" ? null : (
                <span key={content.columns[index]?.key}>
                  <PresentedValue value={value} timeZone={zone} />
                </span>
              ),
            )}
          </div>
          {onRemove === undefined ? null : (
            <TaskControls
              rowLabel={p.text("section.notes.label")}
              actions={row.actions ?? []}
              onAction={(action) => {
                if (
                  isOperationAffordance(action) &&
                  action.binding.kind === "NOTE" &&
                  "noteId" in action.binding
                ) {
                  onRemove(action);
                }
              }}
            />
          )}
        </li>
      ))}
    </ul>
  );
};
const AllNotes = ({
  current,
  onRemove,
  onDisclosureRefused,
}: {
  current: CurrentCase;
  onRemove?: (action: OperationAffordance) => void;
  onDisclosureRefused: () => void;
}) => {
  const p = usePresentation();
  const input = useCallback(
    (cursor: string | null) => ({
      target: { kind: "ID" as const, caseId: current.subject.caseId },
      limit: 20,
      ...(cursor === null ? {} : { cursor }),
    }),
    [current.subject.caseId],
  );
  const result = useEndpointPage<typeof apiEndpoints.caseNotes, NoteRow, Page>(
    apiEndpoints.caseNotes,
    input,
    select,
    useNewRefusal(onDisclosureRefused),
  );
  const { page: latestPage } = result;
  const matches =
    latestPage === null ||
    (latestPage.caseId === current.subject.caseId && latestPage.disclosure === current.disclosure);
  useLayoutEffect(() => {
    if (!matches) {
      onDisclosureRefused();
    }
  }, [matches, onDisclosureRefused]);
  if (!matches) {
    return null;
  }
  return (
    <>
      {result.views.map((page) => (
        <NoteRows
          key={pageKey(page.view)}
          view={page.view}
          zone={page.basis.timeZone}
          {...(onRemove === undefined ? {} : { onRemove })}
        />
      ))}
      {result.message === null ? null : (
        <p role="alert">
          <NoticeView value={result.message} />
        </p>
      )}
      {result.loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      {result.cursor === null && result.message === null ? null : (
        <Button
          variant="secondary"
          isDisabled={result.loading}
          onPress={() => {
            void result.load(result.cursor);
          }}
        >
          {p.text(result.message === null ? "ui.moreNotes" : "ui.tryAgain")}
        </Button>
      )}
    </>
  );
};
const useCaseNoteComposer = (caseId: string) => {
  const { draft, observe, edit, capture } = useInlineNoteDraft();
  useLayoutEffect(() => {
    observe(caseId);
  }, [observe, caseId]);
  const text = draft?.caseId === caseId ? draft.text : "";
  return { text, edit, capture };
};
const NoteDisclosure = ({
  current,
  editing,
  onRemove,
  onDisclosureRefused,
}: {
  current: CurrentCase;
  editing: boolean;
  onRemove: (action: OperationAffordance) => void;
  onDisclosureRefused: () => void;
}) => {
  const p = usePresentation();
  const [expanded, setExpanded] = useState(false);
  const { total, shown } = noteCounts(current.screen);
  return expanded ? (
    <AllNotes
      current={current}
      onDisclosureRefused={onDisclosureRefused}
      {...(editing ? {} : { onRemove })}
    />
  ) : (
    <>
      <NoteRows
        view={current.screen}
        zone={current.basis.observation.timeZone}
        {...(editing ? {} : { onRemove })}
      />
      {(total ?? 0) > shown ? (
        <Button
          variant="secondary"
          onPress={() => {
            setExpanded(true);
          }}
        >
          {p.text("ui.showAllNotes")}
        </Button>
      ) : null}
    </>
  );
};

const NoteComposer = ({
  caseId,
  editing,
  available,
  canAdd,
  onAdd,
}: {
  caseId: string;
  editing: boolean;
  available: boolean;
  canAdd: boolean;
  onAdd: (intent: NoteIntent) => void;
}) => {
  const p = usePresentation();
  const id = useId();
  const { text, edit, capture } = useCaseNoteComposer(caseId);
  return (
    <div
      className="note-composer"
      data-expanded={text.length > 0 || undefined}
      hidden={!available}
      inert={!available}
    >
      <label htmlFor={`${id}-text`}>{p.fieldLabel("noteText")}</label>
      <TextArea
        id={`${id}-text`}
        rows={1}
        value={text}
        placeholder={p.text("ui.notePlaceholder")}
        disabled={editing}
        onChange={(event) => {
          edit(caseId, event.target.value);
        }}
      />
      <Button
        variant="secondary"
        isDisabled={editing || !canAdd || text.length === 0}
        onPress={() => {
          const intent = capture(caseId);
          if (intent !== null) {
            onAdd(intent);
          }
        }}
      >
        {p.text("task.note.add.label")}
      </Button>
    </div>
  );
};
const notesRegion = (current: CurrentCase | null) =>
  current?.screen.regions.find((item) => item.role === "NOTES");
const mayAddNote = (current: CurrentCase | null) =>
  current === null ||
  current.actions.some((action) => isNarrativeCreationId(action.task) && action.blocked === null);
export const CaseNotes = ({
  caseId,
  current,
  editing,
  onAdd,
  onRemove,
  onDisclosureRefused,
  disclosureAvailable = true,
  authoringAvailable = disclosureAvailable,
  refresh = 0,
}: {
  disclosureAvailable?: boolean;
  authoringAvailable?: boolean;
  refresh?: number;
  caseId: string;
  /** Null while access is checked. The note being written stays. */
  current: CurrentCase | null;
  editing: boolean;
  onAdd: (intent: NoteIntent) => void;
  onRemove: (action: OperationAffordance) => void;
  onDisclosureRefused: () => void;
}) => {
  const p = usePresentation();
  const id = useId();
  const readable = disclosureAvailable ? current : null;
  const region = notesRegion(current);
  if (current !== null && region === undefined) {
    return null;
  }
  return (
    <Section
      id={`${id}-title`}
      className="case-notes"
      data-region="NOTES"
      title={renderCatalogKey(p, region?.titleId ?? "section.notes.label")}
      count={region?.count}
    >
      {mayAddNote(current) ? (
        <NoteComposer
          caseId={caseId}
          editing={editing}
          available={authoringAvailable}
          canAdd={disclosureAvailable}
          onAdd={onAdd}
        />
      ) : null}
      {readable === null ? null : (
        <NoteDisclosure
          key={refresh}
          current={readable}
          editing={editing}
          onRemove={onRemove}
          onDisclosureRefused={onDisclosureRefused}
        />
      )}
    </Section>
  );
};

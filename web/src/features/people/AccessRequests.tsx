import { Section } from "../../ui/Section";
import { PresentedValue } from "../../components/PresentedValue";
import { renderCatalogKey } from "../../presentation/messages";
import { assembleDismissal } from "../../api/commandControl";
import {
  taskDefinitions,
  type Affordance,
  type HumanDocument,
  type RegionRow,
  type TaskDefinition,
} from "@contracts/client";
import { operationTask } from "../../protocol/taskCatalog";
import {
  apiEndpoints,
  resultNotice,
  type ApiResult,
  type ServiceResponse,
} from "../../api/service";
import { isOperationAffordance, type OperationAffordance } from "../../operation/affordances";

import { ScreenView } from "../../ui/ScreenView";
import { pageItemIndex } from "../../ui/ResultPages";
import { PageRow } from "../../ui/PageRow";
import { useCallback, useEffect, useRef, useState } from "react";

export type AccessRequestControl = OperationAffordance;
type Command = Extract<TaskDefinition, { kind: "COMMAND" }>;
const commandDefinition = (action: Affordance) =>
  taskDefinitions.find(
    (task): task is Command => task.id === action.task && task.kind === "COMMAND",
  );

import { accessNotice, isDisclosureRefused } from "../../api/outcomes";
import { useEndpointPage } from "../../hooks/useEndpointPage";
import { useAskPrivately, useKeptAnswer, useViewNotice } from "../../hooks/usePrivateAnswer";
import { useSessionContext } from "../../session/SessionContext";
import { usePresentation } from "../../presentation/context";
import { NoticeView } from "../../presentation/Message";
import { localNotice, type Notice, type OpenNotice } from "../../protocol/notices";
import { Button } from "../../ui/Button";
import { Dialog } from "../../ui/Dialog";
import {} from "./access-requests.css";

type Props = {
  available: boolean;
  busy: boolean;
  mayAdmit?: boolean;
  onAdmit: (request: AccessRequestControl) => void;
  onDisclosureRefused: (notice?: OpenNotice) => void;
};
const input = (cursor: string | null) => ({ limit: 50, ...(cursor === null ? {} : { cursor }) });
const select = (reply: ServiceResponse<typeof apiEndpoints.peopleRequests>) => {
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
    nextCursor: doc.nextCursor,
    basis: doc.basis.observation,
    screen: doc.screen,
    disclosure: doc.disclosure,
  };
};
type RequestPage = NonNullable<ReturnType<typeof select>>;
/** `pages` is how many were shown at the time. */
type Choice = Readonly<{ rowKey: string; task: Affordance["task"]; pages: number }>;
/** The chosen command as the current pages offer it, or null once they no longer do. */
const currentChoice = (pages: ReadonlyArray<RequestPage>, choice: Choice | null) => {
  if (choice === null) {
    return null;
  }
  for (const page of pages) {
    const row = page.items.find(({ key }) => key === choice.rowKey);
    const control = row?.actions?.find(
      (action) => action.task === choice.task && action.blocked === null,
    );
    const definition = control === undefined ? undefined : commandDefinition(control);
    if (row !== undefined && control !== undefined && definition !== undefined) {
      return { control, definition, row, view: { view: page.screen, basis: page.basis } };
    }
  }
  return null;
};
const completedDocument = (
  result: ApiResult<ServiceResponse<typeof apiEndpoints.peopleRequestsDismiss>> | null,
): HumanDocument | null =>
  result?.kind === "outcome" && result.value.outcome.kind === "SUCCEEDED"
    ? result.value.outcome.document
    : null;
const NoticeAlert = ({ value }: { value: Notice | null }) =>
  value === null ? null : (
    <p role="alert">
      <NoticeView value={value} />
    </p>
  );
const RequestFeedback = ({
  loading,
  completion,
  dismissed,
  choiceGone,
  message,
  notice,
  empty,
}: {
  loading: boolean;
  completion: HumanDocument | null;
  dismissed: boolean;
  choiceGone: boolean;
  message: OpenNotice | null;
  notice: Notice | null;
  empty: boolean;
}) => {
  const p = usePresentation();
  return (
    <>
      {loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      {completion === null && dismissed ? (
        <p role="status">{p.text("endpoint.people.requests.dismiss.done")}</p>
      ) : null}
      {completion === null ? null : (
        <ScreenView
          view={completion.screen}
          timeZone={
            completion.basis.kind === "SNAPSHOT" ? completion.basis.observation.timeZone : "UTC"
          }
        />
      )}
      {choiceGone ? <p role="alert">{p.text("label.recordChanged")}</p> : null}
      <NoticeAlert value={message} />
      <NoticeAlert value={notice} />
      {!loading && message === null && notice === null && empty ? (
        <p>{p.text("label.noAccessRequests")}</p>
      ) : null}
    </>
  );
};
const RequestContinuation = ({
  page,
  disabled,
}: {
  page: Pick<ReturnType<typeof useEndpointPage>, "cursor" | "load" | "loading" | "message">;
  disabled: boolean;
}) => {
  const p = usePresentation();
  const restart =
    page.message?.kind === "human" &&
    ["diagnostic.TRAVERSAL_CHANGED", "diagnostic.INVALID_CURSOR"].includes(
      page.message.advice.message.messageId,
    );
  if (!restart && page.cursor === null) {
    return null;
  }
  return (
    <Button
      variant={restart ? "secondary" : "quiet"}
      compact
      isDisabled={disabled || page.loading}
      onPress={() => {
        void page.load(restart ? null : page.cursor);
      }}
    >
      {p.text(restart ? "ui.tryAgain" : "ui.loadMore")}
    </Button>
  );
};
const succeeded = (result: ApiResult<ServiceResponse<typeof apiEndpoints.peopleRequestsDismiss>>) =>
  result.kind === "outcome" && result.value.outcome.kind === "SUCCEEDED";
type Requests = Pick<
  ReturnType<typeof useEndpointPage<typeof apiEndpoints.peopleRequests, RegionRow, RequestPage>>,
  "page" | "pages" | "loading" | "cursor" | "load"
>;
/** The chosen request as the current list shows it. */
const useCurrentChoice = (
  requests: Requests,
  pending: boolean,
  choice: Choice | null,
  setChoice: (choice: Choice | null) => void,
) => {
  const [gone, setGone] = useState(false);
  const selected = currentChoice(requests.pages, choice);
  const { cursor, load, loading, page, pages } = requests;
  // A masked list says nothing about the request, so only a current one can end the choice.
  const missing =
    choice !== null && selected === null && page !== null && !loading && !pending ? choice : null;
  // After a mask only the first page is read again. A newer request may have moved this one on by
  // one page, so that many are searched before it counts as gone.
  const next = missing !== null && pages.length <= missing.pages ? cursor : null;
  useEffect(() => {
    if (next !== null) {
      void load(next);
    }
  }, [load, next]);
  if (missing !== null && next === null) {
    // Another person may have decided the request. The old copy must not be acted on.
    setChoice(null);
    setGone(true);
  }
  return { selected, gone, setGone };
};
const DismissalDialog = ({
  open,
  selected,
  pending,
  disabled,
  close,
  dismiss,
}: {
  open: boolean;
  selected: ReturnType<typeof currentChoice>;
  pending: boolean;
  disabled: boolean;
  close: () => void;
  dismiss: () => void;
}) => {
  const p = usePresentation();
  const commandText = (part: "labelId" | "meaningId") =>
    renderCatalogKey(p, selected?.definition[part] ?? "label.accessRequest");
  return (
    <Dialog
      title={commandText("labelId")}
      description={commandText("meaningId")}
      closeLabel={p.text("ui.close")}
      isOpen={open}
      isDismissable={!pending}
      onOpenChange={(next) => {
        if (!next && !pending) {
          close();
        }
      }}
      footer={
        <>
          <Button variant="secondary" isDisabled={pending} onPress={close}>
            {p.text("ui.close")}
          </Button>
          <Button variant="danger" isDisabled={disabled || selected === null} onPress={dismiss}>
            {commandText("labelId")}
          </Button>
        </>
      }
    >
      {selected === null ? null : (
        <PageRow
          views={[selected.view]}
          index={pageItemIndex([selected.view], selected.row.key)}
          titleId="label.accessRequest"
        />
      )}
    </Dialog>
  );
};
const AvailableRequests = ({
  busy,
  mayAdmit = true,
  onAdmit,
  onDisclosureRefused,
}: Omit<Props, "available">) => {
  const p = usePresentation();
  const ask = useAskPrivately();
  const [choice, setChoice] = useState<Choice | null>(null);
  const [dismissed, setDismissed] = useState(false);
  const completion =
    useKeptAnswer<ApiResult<ServiceResponse<typeof apiEndpoints.peopleRequestsDismiss>>>();
  const { drop: dropCompletion } = completion;
  const [pending, setPending] = useState(false);
  const [refused, setRefused] = useState(false);
  const controller = useRef<AbortController | null>(null);
  const refuseDisclosure = useCallback(
    (message?: OpenNotice) => {
      controller.current?.abort();
      controller.current = null;
      setPending(false);
      setChoice(null);
      dropCompletion();
      setRefused(true);
      onDisclosureRefused(message);
    },
    [onDisclosureRefused, dropCompletion],
  );
  const page = useEndpointPage<typeof apiEndpoints.peopleRequests, RegionRow, RequestPage>(
    apiEndpoints.peopleRequests,
    input,
    select,
    refuseDisclosure,
  );
  const notice = useViewNotice(page.page !== null);
  const { selected, gone, setGone } = useCurrentChoice(page, pending, choice, setChoice);
  useEffect(() => () => controller.current?.abort(), []);
  const dismiss = async () => {
    if (busy || selected === null || controller.current !== null) {
      return;
    }
    const command = assembleDismissal(selected.control);
    if (command === null) {
      notice.keep(localNotice("incomplete"));
      return;
    }
    const current = new AbortController();
    controller.current = current;
    setPending(true);
    notice.drop();
    const answer = await ask(command.endpoint, command.input, current.signal);
    if (current.signal.aborted) {
      return;
    }
    controller.current = null;
    setPending(false);
    setChoice(null);
    if (answer.read(isDisclosureRefused)) {
      refuseDisclosure(answer.read((result) => accessNotice(resultNotice(result))));
    } else if (answer.read(succeeded)) {
      completion.keep(answer);
      setDismissed(true);
      await page.load(null);
    } else {
      // A delivery failure may have removed the request. Refresh is explicit; never repeat the write automatically.
      notice.keep(answer.derive(resultNotice));
    }
  };
  if (refused) {
    return null;
  }
  const disabled = busy || pending;
  return (
    <Section
      className="access-requests"
      id="access-requests-title"
      title={p.text("endpoint.people.requests.label")}
      count={page.page?.screen.regions.find((region) => region.role === "RESULTS")?.count}
    >
      <RequestFeedback
        loading={page.loading}
        completion={completedDocument(completion.value)}
        dismissed={dismissed}
        choiceGone={gone}
        message={page.message}
        notice={notice.value}
        empty={page.page !== null && page.cursor === null && page.items.length === 0}
      />
      {page.pages.flatMap((observed, pageIndex) =>
        observed.screen.regions.flatMap(({ content }) =>
          content.kind === "TABLE"
            ? content.rows.map((row) => (
                <article className="access-request-card" key={`${pageIndex}:${row.key}`}>
                  <dl>
                    {content.columns.flatMap((column, index) => {
                      const field = row.values[index];
                      return field === undefined || column.prominence === "DETAIL" ? (
                        []
                      ) : (
                        <div key={column.key}>
                          <dt>{renderCatalogKey(p, column.labelId)}</dt>
                          <dd>
                            <PresentedValue value={field} timeZone={observed.basis.timeZone} />
                          </dd>
                        </div>
                      );
                    })}
                  </dl>
                  <div className="actions">
                    {(row.actions ?? []).map((action) => (
                      <Button
                        key={action.task}
                        variant="secondary"
                        compact
                        isDisabled={disabled || action.blocked !== null}
                        onPress={() => {
                          if (
                            isOperationAffordance(action) &&
                            operationTask(action.task).creates &&
                            mayAdmit
                          ) {
                            onAdmit(action);
                          }
                          if (commandDefinition(action) !== undefined) {
                            dropCompletion();
                            setDismissed(false);
                            setGone(false);
                            setChoice({
                              rowKey: row.key,
                              task: action.task,
                              pages: page.pages.length,
                            });
                          }
                        }}
                      >
                        {renderCatalogKey(p, action.labelId)}
                      </Button>
                    ))}
                  </div>
                </article>
              ))
            : [],
        ),
      )}
      <RequestContinuation page={page} disabled={disabled} />
      {page.refreshFailed ? (
        <p role="status">
          {p.text("ui.refreshFailed")}{" "}
          <Button variant="quiet" compact onPress={page.refresh}>
            {p.text("ui.retryRefresh")}
          </Button>
        </p>
      ) : null}
      <DismissalDialog
        open={choice !== null}
        selected={selected}
        pending={pending}
        disabled={disabled}
        close={() => {
          setChoice(null);
        }}
        dismiss={() => {
          void dismiss();
        }}
      />
    </Section>
  );
};
/** Availability and the session epoch bound all disclosed request data and in-flight mutations. */
export const AccessRequests = ({ available, ...props }: Props) => {
  const { state } = useSessionContext();
  return available && state.kind === "authenticated" ? (
    <AvailableRequests key={`${state.epoch}:${state.token}`} {...props} />
  ) : null;
};

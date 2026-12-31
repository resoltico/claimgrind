import { TextField, TextInput } from "../../ui/TextField";
import { useEffect, useEffectEvent, useId, useLayoutEffect, useRef, useState } from "react";
import { Autocomplete } from "react-aria-components/Autocomplete";
import { ListBox, ListBoxItem } from "react-aria-components/ListBox";
import type {
  CaseSummary,
  ExactCaseReference,
  PresentedScalar_STATE,
  ResponseFor,
} from "@contracts/client";
import { apiEndpoints, readerNotice, type ApiResult } from "../../api/service";
import { useDisplayGeneration, useEndpointCache } from "../../hooks/EndpointProvider";
import { useAskForData, useKeptAnswer } from "../../hooks/usePrivateAnswer";
import { useSessionContext } from "../../session/SessionContext";
import { usePresentation } from "../../presentation/context";
import { NoticeView } from "../../presentation/Message";
import type { OpenNotice } from "../../protocol/notices";
import { casePath } from "../../routing/routes";
import { navigate } from "../../routing/navigation";
import { worklistPath } from "../../routing/worklistQuery";
import { Chip } from "../../ui/Chip";
import { IdentifierValue } from "../../components/IdentifierValue";
import { Button } from "../../ui/Button";
import { Dialog } from "../../ui/Dialog";
import "./find-case.css";

type Suggestion = {
  id: string;
  path: string;
  reference: string;
  claimant: string | null;
  policyNumber: string | null;
  insurerClaimReference: string | null;
  state: PresentedScalar_STATE | null;
};

const suggestionsFrom = (rows: ReadonlyArray<CaseSummary>): ReadonlyArray<Suggestion> =>
  rows.map((row) => ({
    id: row.caseId,
    path: casePath(row.caseId),
    reference: row.caseReference,
    claimant: row.state.kind === "ERASED" ? null : (row.state.parties.CLAIMANT?.[0] ?? null),
    policyNumber: row.state.kind === "ERASED" ? null : row.state.policyNumber,
    insurerClaimReference: row.state.kind === "ERASED" ? null : row.state.insurerClaimReference,
    state: { kind: "STATE", vocabulary: "headline", token: row.headline },
  }));

const FindStatus = ({ empty, wrongDigits }: { empty: boolean; wrongDigits: boolean }) => {
  const p = usePresentation();
  if (!empty && !wrongDigits) {
    return null;
  }
  return (
    <div role="status">
      {wrongDigits ? <p>{p.text("notice.caseReferenceCheckDigits")}</p> : null}
      {empty ? <p>{p.text("label.noCases")}</p> : null}
    </div>
  );
};

const foundCases = (result: ApiResult<ResponseFor<typeof apiEndpoints.caseList, "DATA">>) =>
  result.kind === "outcome" && result.value.outcome.kind === "SUCCEEDED"
    ? result.value.outcome.data
    : null;
const FindControl = ({
  close,
  returnFocusId,
  titleId,
}: {
  close: () => void;
  returnFocusId: string;
  titleId: string;
}) => {
  const p = usePresentation();
  const { state } = useSessionContext();
  const credential = state.kind === "authenticated" ? state.token : null;
  const cache = useEndpointCache()!;
  const display = useDisplayGeneration();
  const [query, setQuery] = useState({ value: "", attempt: 0 });
  const askForData = useAskForData();
  const {
    value: suggestions,
    keep: keepSuggestions,
    drop: dropSuggestions,
  } = useKeptAnswer<{
    rows: ReadonlyArray<Suggestion>;
    exact: ExactCaseReference | null;
    wrongReferenceCheckDigits: boolean;
  }>();
  const results = suggestions?.rows ?? [];
  const [notice, setNotice] = useState<OpenNotice | null>(null);
  const [suggestionFailed, setSuggestionFailed] = useState(false);
  const field = useRef<HTMLInputElement>(null);
  const suggestionRequest = useRef<AbortController | null>(null);
  // A search that was asked for goes on through a mask, and asks again once access is granted.
  const [exact, setExact] = useState<{ text: string; epoch: number } | null>(null);
  const flight = useRef<Promise<void>>(Promise.resolve());
  const search = query.value;
  const suggestionsId = `${titleId}-suggestions`;

  useEffect(() => {
    const request = new AbortController();
    suggestionRequest.current = request;
    const text = query.value.trim();
    if (credential === null || !cache.admitsDisplay(display) || text.length < 2) {
      return () => {
        request.abort();
      };
    }
    const timer = window.setTimeout(() => {
      flight.current = flight.current.then(async () => {
        if (request.signal.aborted) {
          return;
        }
        const answer = await askForData(
          apiEndpoints.caseList,
          { view: "ALL", text, limit: 8 },
          request.signal,
        );
        if (!request.signal.aborted && cache.admitsDisplay(display)) {
          if (answer.read((result) => foundCases(result) !== null)) {
            keepSuggestions(
              answer.derive((result) => {
                const { items, exactReference, wrongReferenceCheckDigits } = foundCases(result)!;
                return {
                  rows: suggestionsFrom(items),
                  exact: exactReference,
                  wrongReferenceCheckDigits,
                };
              }),
            );
          } else {
            setSuggestionFailed(true);
          }
        }
      });
    }, 250);
    return () => {
      window.clearTimeout(timer);
      request.abort();
    };
  }, [query, credential, cache, display, askForData, keepSuggestions]);

  useEffect(() => {
    field.current?.focus();
  }, []);
  const open = (path: string) => {
    if (navigate(path, false, undefined, undefined, returnFocusId)) {
      close();
    }
  };
  const openObservation = (match: ExactCaseReference | null) => {
    open(match === null ? worklistPath({ view: "ALL", text: search }) : casePath(match.caseId));
  };
  const exactOrFilter = () => {
    if (search.trim() === "" || credential === null || !cache.admitsDisplay(display)) {
      return;
    }
    if (suggestions !== null) {
      openObservation(suggestions.exact);
      return;
    }
    suggestionRequest.current?.abort();
    setExact({ text: search.trim(), epoch: state.epoch });
  };
  const settleExact = useEffectEvent(
    (answer: Awaited<ReturnType<typeof askForData<typeof apiEndpoints.caseList>>>) => {
      setExact(null);
      if (answer.read((result) => foundCases(result) !== null)) {
        openObservation(answer.read((result) => foundCases(result)?.exactReference ?? null));
      } else {
        setNotice(answer.read((result) => readerNotice(apiEndpoints.caseList, result)));
      }
    },
  );
  useEffect(() => {
    if (exact === null || exact.epoch !== state.epoch || !cache.admitsDisplay(display)) {
      return;
    }
    const request = new AbortController();
    void (async () => {
      await flight.current;
      if (request.signal.aborted) {
        return;
      }
      const answer = await askForData(
        apiEndpoints.caseList,
        { view: "ALL", text: exact.text, limit: 8 },
        request.signal,
      );
      if (!request.signal.aborted && cache.admitsDisplay(display)) {
        settleExact(answer);
      }
    })();
    return () => {
      request.abort();
    };
  }, [exact, state.epoch, cache, display, askForData]);
  useLayoutEffect(
    () =>
      cache.subscribeRefusal(() => {
        setExact(null);
      }),
    [cache],
  );

  return (
    <div className="find-control">
      <Autocomplete
        inputValue={query.value}
        onInputChange={(value) => {
          suggestionRequest.current?.abort();
          setExact(null);
          setQuery({ value, attempt: 0 });
          setNotice(null);
          setSuggestionFailed(false);
          dropSuggestions();
        }}
      >
        <TextField aria-labelledby={titleId}>
          <TextInput
            aria-labelledby={titleId}
            role="combobox"
            aria-expanded={results.length > 0}
            aria-controls={suggestionsId}
            className="find-input"
            ref={field}
            onKeyDownCapture={(event) => {
              if (
                (event.ctrlKey || event.metaKey) &&
                !event.altKey &&
                event.key.toLowerCase() === "k"
              ) {
                event.preventDefault();
                event.stopPropagation();
                event.currentTarget.select();
              } else if (
                event.key === "Enter" &&
                event.currentTarget.getAttribute("aria-activedescendant") === null
              ) {
                event.preventDefault();
                event.stopPropagation();
                exactOrFilter();
              }
            }}
          />
        </TextField>
        <ListBox<Suggestion>
          className="find-options"
          id={suggestionsId}
          aria-labelledby={titleId}
          items={results}
          onAction={(key) => {
            const selection = results.find(({ id }) => id === key);
            if (selection !== undefined) {
              open(selection.path);
            }
          }}
        >
          {(item) => (
            <ListBoxItem id={item.id} textValue={item.reference} className="find-option">
              <IdentifierValue value={item.reference} />
              {item.claimant === null ? null : <bdi>{item.claimant}</bdi>}
              {item.policyNumber === null ? null : (
                <span>
                  {p.fieldLabel("policyNumber")} <bdi>{item.policyNumber}</bdi>
                </span>
              )}
              {item.insurerClaimReference === null ? null : (
                <span>
                  {p.fieldLabel("insurerClaimReference")} <bdi>{item.insurerClaimReference}</bdi>
                </span>
              )}
              {item.state === null ? null : <Chip value={item.state} />}
            </ListBoxItem>
          )}
        </ListBox>
      </Autocomplete>
      {suggestions === null ? null : (
        <FindStatus
          empty={results.length === 0}
          wrongDigits={suggestions.wrongReferenceCheckDigits}
        />
      )}
      {suggestionFailed ? (
        <Button
          variant="quiet"
          compact
          onPress={() => {
            setSuggestionFailed(false);
            setQuery(({ value, attempt }) => ({ value, attempt: attempt + 1 }));
          }}
        >
          {p.text("ui.tryAgain")}
        </Button>
      ) : null}
      {notice === null ? null : (
        <p role="alert">
          <NoticeView value={notice} />
        </p>
      )}
    </div>
  );
};

export const FindCase = ({
  open,
  returnFocusId,
  setOpen,
}: {
  open: boolean;
  returnFocusId: string;
  setOpen: (open: boolean) => void;
}) => {
  const p = usePresentation();
  const titleId = useId();
  return (
    <Dialog
      title={p.text("ui.findCase")}
      headingId={titleId}
      closeInHeader
      placement="top"
      className="find-dialog"
      closeLabel={p.text("ui.close")}
      isOpen={open}
      isDismissable
      onOpenChange={setOpen}
    >
      {open ? (
        <FindControl
          returnFocusId={returnFocusId}
          titleId={titleId}
          close={() => {
            setOpen(false);
          }}
        />
      ) : null}
    </Dialog>
  );
};

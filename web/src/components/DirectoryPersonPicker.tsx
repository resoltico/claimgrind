import { ComboBox, type PickerItem } from "../ui/ComboBox";
import { apiEndpoints, type ServiceResponse } from "../api/service";
import { actorName } from "../presentation/actorName";
import { personLinkActorId } from "../routing/coreLinks";
import { isCanonicalUuid } from "../protocol/uuid";
import { useEffect, useRef, useState } from "react";
import { useEndpoint } from "../hooks/useEndpoint";
import { useRequesterContext } from "../hooks/useRequesterContext";
import { usePresentation } from "../presentation/context";
import type { HumanDocument } from "@contracts/client";

const directoryChoices = (
  document: HumanDocument,
  p: ReturnType<typeof usePresentation>,
): PickerItem[] =>
  document.screen.regions.flatMap(({ content }) => {
    if (content.kind !== "TABLE") {
      return [];
    }
    return content.rows.flatMap((row) => {
      const actor = row.values.find((value) => value.kind === "ACTOR");
      const id = row.link === undefined ? undefined : personLinkActorId(row.link);
      return actor?.kind === "ACTOR" && id !== undefined
        ? [{ id, label: actorName(p, actor.value) }]
        : [];
    });
  });

const documentChoices = (
  value: ServiceResponse<typeof apiEndpoints.peopleList> | null,
  p: ReturnType<typeof usePresentation>,
) => (value?.outcome.kind === "SUCCEEDED" ? directoryChoices(value.outcome.document, p) : []);

/** Finds people by the typed text. The search that found the choice stays, for its name. */
const usePersonSearch = (typed: string | null, selected: string) => {
  const p = usePresentation();
  const [query, setQuery] = useState("");
  const search = (typed ?? "").trim();
  const exact = search.toLowerCase();
  const isExact = isCanonicalUuid(exact);
  const maySearch = search.length >= 2 && !isExact;
  useEffect(() => {
    if (!maySearch) {
      return;
    }
    const delay = window.setTimeout(() => {
      setQuery(search);
    }, 250);
    return () => {
      window.clearTimeout(delay);
    };
  }, [search, maySearch]);
  const searching = maySearch && query === search;
  // The name of the choice comes from the current answer, so the search that found it stays.
  const named = typed === null && selected !== "" && query !== "";
  const list = useEndpoint(apiEndpoints.peopleList, { text: query, limit: 8 }, searching || named);
  const found = documentChoices(list.value, p);
  const choices: PickerItem[] = searching ? found : [];
  if (isExact) {
    choices.push({ id: exact, label: p.text("label.useAccountId", { id: exact }) });
  }
  return { choices, found, search, exact, isExact, isNaming: named && list.loading };
};
export const DirectoryPersonPicker = ({
  selected,
  change,
}: {
  selected: string;
  change: (id: string) => void;
}) => {
  const p = usePresentation();
  // Null shows the choice. A typed account ID is a choice too, so it needs no name.
  const [typed, setTyped] = useState<string | null>(null);
  const chosen = useRef(selected);
  const { choices, found, search, exact, isExact, isNaming } = usePersonSearch(typed, selected);
  // An account ID identifies a person too. Neither is shown while access is checked.
  const isHidden = useRequesterContext() === null || isNaming;
  const nameOf = (id: string) => {
    if (id !== "" && isHidden) {
      return p.text("label.account");
    }
    return found.find((choice) => choice.id === id)?.label ?? id;
  };
  const clearOrUseId = () => {
    change(isExact ? exact : "");
  };
  return (
    <ComboBox
      id="history-actor"
      label={p.text("label.account")}
      value={typed ?? nameOf(selected)}
      items={choices}
      onChange={(text) => {
        // The list also reports the name of the entry that was just chosen.
        const id = chosen.current;
        const reported = [nameOf(id), p.text("label.useAccountId", { id })];
        if (id === "" || !reported.includes(text)) {
          setTyped(text);
        }
      }}
      onSelect={(id) => {
        chosen.current = id;
        setTyped(null);
        change(id);
      }}
      onSubmit={isExact || search === "" ? clearOrUseId : undefined}
    />
  );
};

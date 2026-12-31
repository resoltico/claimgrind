import { limits } from "@contracts/client";
import { SearchField } from "../../ui/SearchField";
import { Toolbar } from "../../ui/Toolbar";
import { ListFooter } from "../../ui/ListFooter";
import { apiEndpoints, type ApiResult, type ServiceResponse } from "../../api/service";
import { personLinkActorId } from "../../routing/coreLinks";
import type { RegionRow, ActorListRequest } from "@contracts/client";
import { isTerm } from "../../presentation/terms";
import { ResultPage } from "../../ui/ResultPage";
import { renderCatalogKey } from "../../presentation/messages";

import { Select } from "../../ui/Select";
import { queryInput } from "../../protocol/taskCatalog";
import { useCallback, useState } from "react";
import type { OpenNotice } from "../../protocol/notices";

import { useEndpointPage } from "../../hooks/useEndpointPage";
import { NoticeView } from "../../presentation/Message";
import { usePresentation } from "../../presentation/context";
const peoplePage = (response: ServiceResponse<typeof apiEndpoints.peopleList>) => {
  if (response.outcome.kind !== "SUCCEEDED") {
    return null;
  }
  const doc = response.outcome.document;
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
type Actor = RegionRow;
type ListingProps = {
  titleId?: string;
  onSelect: (actorId: string) => void;
  onDisclosureRefused: (notice?: OpenNotice) => void;
  onDisclosureRestored: (source: "listing") => void;
  search: DirectorySearch;
};
type DirectorySearch = ReturnType<typeof useDirectorySearch>;
/** The person's search. It belongs to the page, because a mask takes the list away. */
export const useDirectorySearch = () => {
  const [draft, setDraft] = useState("");
  const [filter, setFilter] = useState<DirectoryFilter>({ text: "", role: "" });
  return { draft, setDraft, filter, setFilter };
};
type DirectoryFilter = { text: string; role: NonNullable<ActorListRequest["role"]> | "" };
const usePeoplePage = (
  { onDisclosureRefused, onDisclosureRestored }: ListingProps,
  filter: DirectoryFilter,
) => {
  const input = useCallback(
    (cursor: string | null) => ({
      ...(cursor === null ? {} : { cursor }),
      limit: limits.maximumPageSize,
      ...(filter.text === "" ? {} : { text: filter.text }),
      ...(filter.role === "" ? {} : { role: filter.role }),
    }),
    [filter.text, filter.role],
  );
  const restored = useCallback(
    (result: ApiResult<ServiceResponse<typeof apiEndpoints.peopleList>>) => {
      if (result.kind === "outcome" && result.value.outcome.kind === "SUCCEEDED") {
        onDisclosureRestored("listing");
      }
    },
    [onDisclosureRestored],
  );
  return useEndpointPage<
    typeof apiEndpoints.peopleList,
    Actor,
    NonNullable<ReturnType<typeof peoplePage>>
  >(apiEndpoints.peopleList, input, peoplePage, onDisclosureRefused, restored);
};
const DirectoryResults = (props: ListingProps & { filter: DirectoryFilter }) => {
  const p = usePresentation();
  const page = usePeoplePage(props, props.filter);
  return (
    <section>
      <ResultPage
        showTableSections={false}
        labelledBy={props.titleId ?? "people-actors-title"}
        page={page.view}
        linkNavigation={(link) => {
          const actor = personLinkActorId(link);
          return actor === undefined
            ? undefined
            : {
                id: `actor-grants-${actor}`,
                follow: () => {
                  props.onSelect(actor);
                },
              };
        }}
      />
      {page.message === null ? null : (
        <p role="alert">
          <NoticeView value={page.message} />
        </p>
      )}
      {page.loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      {page.page === null ? null : (
        <ListFooter
          subject="people"
          count={page.items.length}
          basis={page.page.basis}
          moves={page.moves}
          top={props.titleId ?? "people-actors-title"}
          refreshFailed={page.refreshFailed}
          refresh={page.refresh}
        />
      )}
    </section>
  );
};

const roleFilter = queryInput(apiEndpoints.peopleList, "input:roleFilter");
export const PeopleListing = (props: ListingProps) => {
  const p = usePresentation();
  const { draft, setDraft, filter, setFilter } = props.search;
  return (
    <section>
      {props.titleId === undefined ? (
        <h2 id="people-actors-title" tabIndex={-1}>
          {p.text("view.PEOPLE.label")}
        </h2>
      ) : null}
      <Toolbar
        className="directory-toolbar"
        activeFilters={Number(filter.role !== "")}
        filter={
          <SearchField
            id="people-search"
            label={p.fieldLabel("directorySearch")}
            description={p.fieldHint("directorySearch")}
            clearLabel={p.text("ui.clearFilters")}
            value={draft}
            onChange={setDraft}
            onSubmit={(text) => {
              setFilter((prior) => ({ ...prior, text }));
            }}
            onClear={() => {
              setFilter((prior) => ({ ...prior, text: "" }));
            }}
          />
        }
      >
        <Select
          id="people-role-filter"
          label={renderCatalogKey(p, roleFilter.labelId)}
          inlineLabel
          {...(roleFilter.hintId === null
            ? {}
            : { description: renderCatalogKey(p, roleFilter.hintId) })}
          value={filter.role}
          options={[
            { value: "", label: p.text("ui.anyFilter") },
            ...roleFilter.choices
              .filter((role) => isTerm("role", role))
              .map((role) => ({
                value: role,
                label: p.term("role", role),
              })),
          ]}
          onChange={(value) => {
            const selected = roleFilter.choices.find(
              (role) => role === value && isTerm("role", role),
            );
            setFilter((prior) => ({
              ...prior,
              role: selected !== undefined && isTerm("role", selected) ? selected : "",
            }));
          }}
        />
      </Toolbar>
      <DirectoryResults key={JSON.stringify(filter)} {...props} filter={filter} />
    </section>
  );
};

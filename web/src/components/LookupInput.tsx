import { limits } from "@contracts/client";
import { useCallback, useState } from "react";
import { Button } from "../ui/Button";
import { PageMoves } from "../ui/PageMoves";
import { Select } from "../ui/Select";
import { FieldGroup } from "../ui/Field";
import type { TypedFieldProps } from "../ui/DateField";
import { usePresentation } from "../presentation/context";
import { renderCatalogKey } from "../presentation/messages";
import { actorName } from "../presentation/actorName";
import { NoticeView } from "../presentation/Message";
import { useEndpoint } from "../hooks/useEndpoint";
import { useEndpointPage } from "../hooks/useEndpointPage";
import type { HumanReadReply, OperationTaskDefinition, PresentedValue } from "@contracts/client";

type Props = Omit<TypedFieldProps, "field"> & {
  metadata: { labelId: string; hintId: string | null };
  caseId: string;
  /** The choices are hidden while access is checked; the control keeps its place and focus. */
  checking?: boolean;
  retainedChoice?: { value: string; labelId: string };
  lookup: NonNullable<OperationTaskDefinition["inputs"][number]["choicesFrom"]>;
};

const choiceArgument = (p: ReturnType<typeof usePresentation>, value: PresentedValue) => {
  switch (value.kind) {
    case "ACTOR":
      return actorName(p, value.value);
    case "PARTY":
    case "TEXT":
      return value.value;
    case "CODE":
      return p.term(value.vocabulary, value.token);
    default:
      throw new Error("Unsupported lookup label argument.");
  }
};

const choices = (reply: HumanReadReply) => {
  if (reply.outcome.kind !== "SUCCEEDED") {
    return null;
  }
  const { document } = reply.outcome;
  const region = document.screen.regions.find(({ role }) => role === "RESULTS");
  if (document.basis.kind !== "SNAPSHOT" || region?.content.kind !== "TABLE") {
    return null;
  }
  return {
    items: region.content.rows.flatMap(({ choice }) => (choice === undefined ? [] : [choice])),
    nextCursor: document.nextCursor,
    basis: document.basis.observation,
    screen: document.screen,
    disclosure: document.disclosure,
    emptyId: region.emptyId,
  };
};

type LookupPage = NonNullable<ReturnType<typeof choices>>;

type LookupResult = ReturnType<
  typeof useEndpointPage<Props["lookup"], LookupPage["items"][number], LookupPage>
>;
const LookupFeedback = ({ result, fieldId }: { result: LookupResult; fieldId: string }) => {
  const p = usePresentation();
  return (
    <>
      {result.loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      {result.page?.emptyId === undefined || result.items.length > 0 ? null : (
        <p>{renderCatalogKey(p, result.page.emptyId)}</p>
      )}
      {result.message === null ? null : (
        <p role="alert">
          <NoticeView value={result.message} />
        </p>
      )}
      {result.message === null ? null : (
        <Button variant="secondary" onPress={result.retry}>
          {p.text("ui.tryAgain")}
        </Button>
      )}
      <PageMoves moves={result.moves} top={fieldId} />
    </>
  );
};

const lookupUnavailable = (result: LookupResult, options: ReadonlyArray<unknown>) =>
  result.page === null || options.length === 0;
type Offered = LookupPage["items"][number];
const offeredOption = (p: ReturnType<typeof usePresentation>, { value, label }: Offered) => ({
  value,
  label: renderCatalogKey(
    p,
    label.messageId,
    Object.fromEntries(
      label.arguments.map(({ key, value: argument }) => [key, choiceArgument(p, argument)]),
    ),
  ),
});
const lookupOptions = (
  p: ReturnType<typeof usePresentation>,
  items: ReadonlyArray<Offered>,
  elsewhere: Offered | undefined,
  { retainedChoice: retained, optional }: Pick<Props, "retainedChoice" | "optional">,
) => {
  const options = [...(elsewhere === undefined ? [] : [elsewhere]), ...items].map((item) =>
    offeredOption(p, item),
  );
  if (
    retained !== undefined &&
    retained.value !== "" &&
    !options.some((option) => option.value === retained.value)
  ) {
    options.unshift({ value: retained.value, label: renderCatalogKey(p, retained.labelId) });
  }
  if (optional === true) {
    options.unshift({ value: "", label: p.text("label.notRecorded") });
  }
  return options;
};
/**
 * The choice made on a page that the person has left. Its page is read again for as long as the
 * choice stands, so its name is as fresh as everything else on screen, and goes with it.
 */
const useChoiceElsewhere = (
  lookup: Props["lookup"],
  input: (cursor: string | null) => { target: { kind: "ID"; caseId: string }; limit: number },
  result: LookupResult,
  value: string,
) => {
  const [chosen, setChosen] = useState<{ value: string; cursor: string | null } | null>(null);
  const elsewhere =
    result.page !== null &&
    value !== "" &&
    chosen?.value === value &&
    !result.items.some((item) => item.value === value);
  const reply = useEndpoint(lookup, input(chosen?.cursor ?? null), elsewhere).value;
  const choice =
    !elsewhere || reply === null
      ? undefined
      : choices(reply)?.items.find((item) => item.value === value);
  return {
    choice,
    /** Nothing on screen says yet what was chosen, nor that it is no longer offered. */
    hidden: result.page === null || (elsewhere && reply === null),
    remember: (next: string) => {
      setChosen({ value: next, cursor: result.cursor });
    },
  };
};
const LookupChoices = ({ caseId, lookup, checking = false, ...props }: Props) => {
  const p = usePresentation();
  const input = useCallback(
    (cursor: string | null) => ({
      target: { kind: "ID" as const, caseId },
      limit: limits.maximumPageSize,
      ...(cursor === null ? {} : { cursor }),
    }),
    [caseId],
  );
  const result = useEndpointPage<Props["lookup"], LookupPage["items"][number], LookupPage>(
    lookup,
    input,
    choices,
  );
  const { metadata, inputName, disabled, error, value, onChange, sharedErrorId } = props;
  const errorId = sharedErrorId ?? `field-${inputName}-error`;
  const describedBy = [error === undefined ? undefined : errorId, props.readOnlyReason]
    .filter((id) => id !== undefined)
    .join(" ");
  const fieldId = `field-${inputName}`;
  const name = renderCatalogKey(p, metadata.labelId);
  const { choice, hidden, remember } = useChoiceElsewhere(lookup, input, result, value);
  const unlisted = hidden ? name : p.text("label.choiceNotListed");
  const options = lookupOptions(p, result.items, choice, props);
  return (
    <FieldGroup>
      <div className="text-field lookup-input">
        <Select
          id={fieldId}
          label={name}
          value={value}
          fallbackLabel={value === "" ? "" : unlisted}
          invalid={error !== undefined}
          {...(describedBy === "" ? {} : { describedBy })}
          options={options}
          description={metadata.hintId === null ? undefined : renderCatalogKey(p, metadata.hintId)}
          readOnly={checking}
          disabled={disabled || (!checking && lookupUnavailable(result, options))}
          onChange={(next) => {
            remember(next);
            onChange(next);
          }}
        />
        {checking ? null : <LookupFeedback result={result} fieldId={fieldId} />}
        {error === undefined ? null : (
          <p id={errorId} role="alert">
            <NoticeView value={error} />
          </p>
        )}
      </div>
    </FieldGroup>
  );
};

export const LookupInput = (props: Props) => {
  const p = usePresentation();
  if (props.disabled) {
    return (
      <Select
        id={`field-${props.inputName}`}
        label={renderCatalogKey(p, props.metadata.labelId)}
        value=""
        options={[]}
        disabled
        onChange={props.onChange}
      />
    );
  }
  return <LookupChoices {...props} />;
};

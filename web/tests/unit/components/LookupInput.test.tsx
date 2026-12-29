import { act } from "@testing-library/react";
import { useLayoutEffect, useState } from "react";
import { afterEach, expect, it, vi } from "vitest";
import { useEndpointCache } from "../../../src/hooks/EndpointProvider";
import { requestText } from "../../support/transport-response.fixtures";
import userEvent from "@testing-library/user-event";
import type { HumanResponseByEndpoint } from "@contracts/client";
import { fireEvent, render, screen } from "../../support/presentation-test-support";
import { LookupInput } from "../../../src/components/LookupInput";
import { TaskInputs } from "../../../src/components/TaskInputs";
import { operationAffordance } from "../../support/affordances.fixtures";
import { current } from "../../support/presentation-state.fixtures";
import { operationTask, taskInput } from "../../../src/protocol/taskCatalog";
const choice = "00000000-0000-4000-8000-000000000002";
const caseId = "00000000-0000-4000-8000-000000000003";
const page: HumanResponseByEndpoint["case.assignees"] = {
  representation: "HUMAN",
  outcome: {
    kind: "SUCCEEDED",
    document: {
      screen: {
        regions: [
          {
            role: "RESULTS",
            content: {
              kind: "TABLE",
              columns: [
                {
                  key: "caption",
                  labelId: "field.profile.displayName.label",
                  prominence: "PRIMARY",
                  joins: null,
                  isMoney: false,
                },
              ],
              rows: [
                {
                  key: "irrelevant-row-key",
                  choice: {
                    value: choice,
                    label: {
                      messageId: "label.personChoice",
                      arguments: [
                        { key: "person", value: { kind: "TEXT", value: "Core opaque choice Ψ" } },
                      ],
                    },
                  },
                  values: [{ kind: "TEXT", value: "Table cell" }],
                },
              ],
            },
          },
        ],
      },
      subject: { kind: "LIST" },
      actions: [],
      links: [],
      history: null,
      nextCursor: null,
      basis: {
        kind: "SNAPSHOT",
        observation: {
          observedAt: "2026-11-09T12:00:00.000000Z",
          businessDate: "2026-11-09",
          timeZone: "Etc/UTC",
        },
      },
      disclosure: "CURRENT",
    },
  },
};
afterEach(() => vi.unstubAllGlobals());
const supply = () => {
  vi.stubGlobal(
    "fetch",
    vi.fn().mockResolvedValue(
      new Response(JSON.stringify(page), {
        status: 200,
        headers: {
          "Content-Type": "application/json",
        },
      }),
    ),
  );
};

it.each([
  ["case.assignees", "field:responsibleActor"],
  ["case.parties", "input:payee"],
] as const)(
  "renders choices from %s with their supplied labels and values",
  async (lookup, input) => {
    supply();
    const change = vi.fn();
    render(
      <LookupInput
        lookup={lookup}
        caseId={caseId}
        metadata={taskInput(input)}
        inputName="responsible"
        value={choice}
        disabled={false}
        optional
        onChange={change}
      />,
    );
    const selected = screen.getByRole("combobox");
    expect(await screen.findByText("Core opaque choice Ψ")).toBeVisible();
    expect(screen.queryByText(choice)).not.toBeInTheDocument();
    await userEvent.click(selected);
    await userEvent.click(await screen.findByRole("option", { name: "Not recorded" }));
    expect(change).toHaveBeenCalledWith("");
  },
);

it("keeps an unlisted value and omits canonical typing guidance", async () => {
  supply();
  const change = vi.fn();
  const previous = "00000000-0000-4000-8000-000000000004";
  render(
    <LookupInput
      lookup="case.parties"
      caseId={caseId}
      metadata={taskInput("input:payee")}
      inputName="payee"
      value={previous}
      disabled={false}
      onChange={change}
    />,
  );
  const picker = screen.getByRole("combobox", { name: "Payee" });
  expect(await screen.findByText("The current choice is not among those listed.")).toBeVisible();
  expect(picker).toHaveValue(previous);
  fireEvent.focus(picker);
  expect(screen.queryByText("Use a current party's ID.")).not.toBeInTheDocument();
  expect(change).not.toHaveBeenCalled();
});

it("does not list the unavailable assignee carried forward by a work affordance", async () => {
  supply();
  const unavailable = "00000000-0000-4000-8000-000000000004";
  const change = vi.fn();
  const binding = {
    kind: "WORK",
    target: { kind: "ID", caseId: current.subject.caseId },
    expectedRevision: current.subject.workRevision,
  } as const;
  render(
    <TaskInputs
      task={operationTask("work.update")}
      binding={binding}
      current={current}
      caseId={current.subject.caseId}
      affordance={operationAffordance("work.update", binding, {
        "field:responsibleActor": unavailable,
      })}
      values={{ "field:responsibleActor": unavailable }}
      disabled={false}
      errors={{}}
      onChange={change}
      onFieldsChange={vi.fn()}
    />,
  );

  const picker = screen.getByRole("combobox");
  expect(await screen.findByText("The current choice is not among those listed.")).toBeVisible();
  await userEvent.click(picker);
  expect(screen.getAllByRole("option")).toHaveLength(2);
  expect(screen.getByRole("option", { name: "Not recorded" })).toBeVisible();
  expect(screen.queryByRole("option", { name: "Keep current selection" })).not.toBeInTheDocument();
  await userEvent.click(screen.getByRole("option", { name: "Core opaque choice Ψ" }));
  expect(change).toHaveBeenCalledExactlyOnceWith("field:responsibleActor", choice);
});

it("names a choice made on another page only while that page is renewed", async () => {
  const other = "00000000-0000-4000-8000-000000000005";
  const listing = (value: string, caption: string, nextCursor: string | null) => {
    const text = JSON.stringify(page)
      .replace(`"value":"${choice}"`, `"value":"${value}"`)
      .replace("Core opaque choice Ψ", caption)
      .replace('"nextCursor":null', `"nextCursor":${JSON.stringify(nextCursor)}`);
    expect(text).toContain(caption);
    return text;
  };
  const pages: Record<string, string> = {
    "": listing(choice, "Chosen on page one", "second"),
    second: listing(other, "Offered on page two", null),
  };
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>((_url, init) => {
      const { cursor = "" } = JSON.parse(requestText(init?.body)) as { cursor?: string };
      return Promise.resolve(
        new Response(pages[cursor], {
          headers: { "Content-Type": "application/json" },
        }),
      );
    }),
  );
  let cache: ReturnType<typeof useEndpointCache> = null;
  const Field = () => {
    const provided = useEndpointCache();
    useLayoutEffect(() => {
      cache = provided;
    }, [provided]);
    const [value, setValue] = useState("");
    return (
      <LookupInput
        lookup="case.parties"
        caseId={caseId}
        metadata={taskInput("input:payee")}
        inputName="payee"
        value={value}
        disabled={false}
        onChange={setValue}
      />
    );
  };
  render(<Field />);
  const user = userEvent.setup();
  const picker = screen.getByRole("combobox", { name: "Payee" });
  await user.click(await screen.findByRole("button", { name: "Next page" }));
  await user.click(await screen.findByRole("button", { name: "Previous page" }));
  await user.click(picker);
  await user.click(await screen.findByRole("option", { name: "Chosen on page one" }));
  await user.click(screen.getByRole("button", { name: "Next page" }));
  await screen.findByText("Page 2");
  expect(await screen.findByText("Chosen on page one")).toBeVisible();
  expect(picker).toHaveValue(choice);
  act(() => {
    cache!.maskDisplay();
  });
  expect(screen.queryByText("Chosen on page one")).toBeNull();
  expect(screen.queryByText("The current choice is not among those listed.")).toBeNull();
  expect(picker).toHaveTextContent("Payee");
  expect(await screen.findByText("Chosen on page one")).toBeVisible();
  expect(screen.getByText("Page 2")).toBeVisible();
  pages[""] = listing(other, "Somebody else", "second");
  act(() => {
    cache!.maskDisplay();
  });
  expect(await screen.findByText("The current choice is not among those listed.")).toBeVisible();
});

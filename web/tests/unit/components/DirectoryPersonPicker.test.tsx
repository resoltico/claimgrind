import type { HumanDocument } from "@contracts/client";
import { onPage } from "../../support/page-content";
import { act } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { expect, it } from "vitest";
import { DirectoryPersonPicker } from "../../../src/components/DirectoryPersonPicker";
import { RequesterContext } from "../../../src/hooks/useRequesterContext";
import { activeRequester } from "../../support/human-requester.fixtures";
import { mockEndpoint } from "../../support/endpoint-mocks";
import { humanReadReply } from "../../support/human-read-reply.fixtures";
import { workBasis } from "../../support/inputs";
import { render, screen, waitFor } from "../../support/presentation-test-support";

const actorId = "10000000-0000-4000-8000-000000000001";
const name = "PRIVATE-PERSON-NAME";
const directory: HumanDocument = {
  screen: {
    regions: [
      {
        role: "RESULTS",
        content: {
          kind: "TABLE",
          columns: [
            {
              key: "account",
              labelId: "label.account",
              prominence: "PRIMARY",
              joins: null,
              isMoney: false,
            },
          ],
          rows: [
            {
              key: actorId,
              link: { endpoint: "people.grants", input: { actorId } },
              values: [
                {
                  kind: "ACTOR",
                  value: {
                    actorId,
                    displayName: { kind: "NAMED", value: name },
                    principalKind: "HUMAN",
                    availability: "AVAILABLE",
                  },
                },
              ],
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
  basis: { kind: "SNAPSHOT", observation: workBasis },
  disclosure: "CURRENT",
};
const pageEvent = (event: "offline" | "online") => {
  act(() => {
    window.dispatchEvent(new Event(event));
  });
};
const Picker = () => {
  const [selected, setSelected] = useState("");
  return (
    <>
      <DirectoryPersonPicker selected={selected} change={setSelected} />
      <output>{selected}</output>
    </>
  );
};

it("hides the name of the chosen person while access is checked and keeps the choice", async () => {
  mockEndpoint("people.list").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: humanReadReply("people.list", directory),
  });
  render(<Picker />);
  const user = userEvent.setup();
  const field = screen.getByRole("combobox");
  await user.type(field, "PRIV");
  await user.click(await screen.findByRole("option", { name }));
  expect(field).toHaveValue(name);
  expect(screen.getByRole("status")).toHaveTextContent(actorId);

  pageEvent("offline");
  expect(field).toHaveValue("Account");
  expect(onPage()).not.toContain(name);
  expect(screen.getByRole("status")).toHaveTextContent(actorId);

  pageEvent("online");
  await waitFor(() => {
    expect(field).toHaveValue(name);
  });
  expect(screen.getByRole("status")).toHaveTextContent(actorId);
});

it("shows no account ID while the requester's access is checked", () => {
  const picker = (requester: typeof activeRequester | null) => (
    <RequesterContext value={requester}>
      <DirectoryPersonPicker selected={actorId} change={() => undefined} />
    </RequesterContext>
  );
  const { rerender } = render(picker(activeRequester));
  const field = screen.getByRole("combobox");
  expect(field).toHaveValue(actorId);
  rerender(picker(null));
  expect(field).toHaveValue("Account");
  expect(onPage()).not.toContain(actorId);
  rerender(picker(activeRequester));
  expect(field).toHaveValue(actorId);
});

import { mockEndpoint as mockFindEndpoint } from "../support/endpoint-mocks";
import { humanReadHttpReply as response } from "../support/human-read-reply.fixtures";
import { endpointResponse } from "../support/transport-response.fixtures";
import { caseListData, stubWorklistSummary } from "../support/worklist-summary.fixtures";
import { caseDocumentInput, caseIdentityScreen } from "../support/case-document.fixtures";
import { act } from "@testing-library/react";
import { render, screen, waitFor } from "../support/presentation-test-support";
import userEvent from "@testing-library/user-event";
import { beforeEach, expect, it, vi } from "vitest";
import { CaseDetail } from "../../src/features/case/CaseDetail";
import { OperationLookup } from "../../src/features/recovery/OperationLookup";
import { hostCases } from "../support/host-failure.fixtures";
import { FindCase } from "../../src/features/work/FindCase";
import { definition, fields, operationId } from "../support/service-ui.fixtures";
const unavailable = {
  representation: "HUMAN",
  outcome: {
    kind: "REJECTED",
    rejection: {
      kind: "REFUSED",
      advice: {
        message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
        action: "ASK_FOR_ACCESS",
      },
    },
  },
} as const;
beforeEach(() => vi.stubGlobal("fetch", vi.fn()));
it("does not request history or acts for a missing case", async () => {
  const fetch = vi.mocked(globalThis.fetch);
  fetch.mockResolvedValueOnce(endpointResponse("case.get", unavailable));
  render(
    <CaseDetail
      target={{ kind: "REFERENCE", caseReference: "MISSING" }}
      reloadSignal={0}
      definition={definition.catalog}
      onBack={vi.fn()}
      onAct={vi.fn()}
    />,
  );
  expect(
    await screen.findByText("This item does not exist, or you do not have access to it."),
  ).toBeVisible();
  expect(
    screen.queryByRole("heading", {
      name: "Activity",
    }),
  ).toBeNull();
  expect(fetch).toHaveBeenCalledTimes(1);
  expect(
    screen.queryByRole("heading", {
      name: /^Available actions/u,
    }),
  ).toBeNull();
});
it("keeps a failed history page request-local without erasing current case data", async () => {
  const fetch = vi.mocked(globalThis.fetch);
  fetch.mockResolvedValueOnce(response("case.get", caseDocumentInput({ history: "FULL" })));
  fetch.mockResolvedValueOnce(
    new Response("invalid", {
      headers: {
        "content-type": "application/json",
      },
    }),
  );
  render(
    <CaseDetail
      target={{ kind: "REFERENCE", caseReference: "CC-55KW-SSJ4-8HMS-G1BH-73" }}
      reloadSignal={0}
      definition={definition.catalog}
      onBack={vi.fn()}
      onAct={vi.fn()}
    />,
  );
  expect(await screen.findByRole("heading", { name: "CC-55KW-SSJ4-8HMS-G1BH-73" })).toBeVisible();
  expect(await screen.findByRole("alert")).toBeVisible();
});
const readableCurrent = (history: "NONE" | "FULL" = "FULL") =>
  response(
    "case.get",
    caseDocumentInput(
      { history },
      {
        regions: [
          ...caseIdentityScreen.regions,
          {
            role: "FACTS",
            content: {
              kind: "ENTRIES",
              entries: [
                {
                  key: "policyNumber",
                  labelId: "field.policyNumber.label",
                  prominence: "PRIMARY",
                  value: { kind: "PARTY", value: fields.registration.policyNumber! },
                },
              ],
            },
          },
        ],
      },
    ),
  );
it("revalidates readable current fields and drops the old history after current access is withdrawn", async () => {
  const fetch = vi.mocked(globalThis.fetch);
  let release: ((value: Response) => void) | undefined;
  const revalidation = new Promise<Response>((resolve) => {
    release = resolve;
  });
  fetch.mockResolvedValueOnce(readableCurrent());
  fetch.mockResolvedValueOnce(endpointResponse("case.timeline", unavailable));
  fetch.mockReturnValueOnce(revalidation);
  render(
    <CaseDetail
      target={{ kind: "REFERENCE", caseReference: "CC-55KW-SSJ4-8HMS-G1BH-73" }}
      reloadSignal={0}
      definition={definition.catalog}
      onBack={vi.fn()}
      onAct={vi.fn()}
    />,
  );
  await waitFor(() => {
    expect(fetch).toHaveBeenCalledTimes(3);
  });
  await waitFor(() => {
    expect(document.querySelector("[data-region=FACTS]")).toBeNull();
  });
  await act(async () => {
    release?.(readableCurrent("NONE"));
    await revalidation;
  });
  expect(
    await waitFor(() => {
      const facts = document.querySelector("[data-region=FACTS]");
      expect(facts).not.toBeNull();
      return facts;
    }),
  ).toBeVisible();
  expect(screen.queryByRole("heading", { name: "Activity" })).toBeNull();
  expect(screen.queryByRole("alert")).toBeNull();
  expect(fetch).toHaveBeenCalledTimes(3);
  expect(fetch.mock.calls[2]?.[0]).toBe("/api/case.get");
});
it("reports absent and malformed operation observations without leaving stale receipts", async () => {
  const user = userEvent.setup();
  const fetch = vi.mocked(globalThis.fetch);
  fetch.mockResolvedValueOnce(endpointResponse("operation.get", unavailable));
  render(<OperationLookup definition={definition} />);
  expect(
    screen.getByRole("button", {
      name: "Look up recorded result",
    }),
  ).toBeDisabled();
  await user.type(screen.getByLabelText("Exact operation ID"), operationId);
  await user.click(
    screen.getByRole("button", {
      name: "Look up recorded result",
    }),
  );
  expect(
    await screen.findByText("This item does not exist, or you do not have access to it."),
  ).toBeVisible();
  expect(screen.getByRole("alert")).toHaveTextContent(
    "This item does not exist, or you do not have access to it.",
  );
  expect(screen.queryByText(/Accepted operation/u)).toBeNull();
});

it("focuses and describes invalid operation identity then clears the stale error", async () => {
  const sample = hostCases().find((value) => value.id === "input-invalid");
  if (sample === undefined) {
    throw new Error("UUID host diagnostic fixture is required.");
  }
  vi.mocked(globalThis.fetch).mockResolvedValueOnce(
    new Response(JSON.stringify(sample.value), {
      status: sample.status,
      headers: {
        "content-type": "application/json",
      },
    }),
  );
  const user = userEvent.setup();
  render(<OperationLookup definition={definition} />);
  const input = screen.getByLabelText("Exact operation ID");
  await user.type(input, "invalid");
  await user.click(
    screen.getByRole("button", {
      name: "Look up recorded result",
    }),
  );
  await waitFor(() => {
    expect(input).toHaveFocus();
  });
  expect(input).toHaveAttribute("aria-invalid", "true");
  expect(input).toHaveAttribute("aria-describedby");
  expect(document.getElementById(input.getAttribute("aria-describedby")!)).toHaveTextContent(
    "The request is not in the expected format.",
  );
  await user.type(input, "a");
  expect(input).not.toHaveAttribute("aria-invalid", "true");
  expect(screen.queryByRole("alert")).toBeNull();
});
it("uses Core exact matching even when the matched case is outside suggestion rows", async () => {
  const caseId = "20000000-0000-4000-8000-000000000001";
  const caseReference = "CC-0000-0000-0000-0000-98";
  const list = mockFindEndpoint("case.list", "DATA")
    .mockResolvedValueOnce(caseListData(null))
    .mockResolvedValueOnce(caseListData({ caseId, caseReference }));
  const user = userEvent.setup();
  const view = render(<FindCase open returnFocusId="workspace-find" setOpen={vi.fn()} />);
  const input = screen.getByRole("combobox", { name: "Find a case" });
  await user.click(input);
  await user.keyboard("{Enter}");
  expect(list).not.toHaveBeenCalled();
  await user.type(input, " REF {Enter}");
  await waitFor(() => {
    expect(new URLSearchParams(location.search).get("q")).toBe(" REF ");
  });
  view.unmount();
  render(<FindCase open returnFocusId="workspace-find" setOpen={vi.fn()} />);
  await user.type(screen.getByRole("combobox", { name: "Find a case" }), `${caseReference}{Enter}`);
  await waitFor(() => {
    expect(location.pathname).toBe(`/cases/id/${caseId}`);
  });
  expect(list).toHaveBeenLastCalledWith(
    "token",
    { view: "ALL", text: caseReference, limit: 8 },
    expect.any(AbortSignal),
  );
});

beforeEach(() => {
  stubWorklistSummary();
});

import { afterEach, expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { within } from "@testing-library/react";
import type { CurrentCase } from "../../../../src/protocol/types";
import { useEffect } from "react";
import { useInlineNoteDraft } from "../../../../src/features/case/InlineNoteDraft";
import { useCaseWorkPanels } from "../../../../src/features/case/useCaseWorkPanels";
import { operationAffordance } from "../../../support/affordances.fixtures";
import { withReviewContext } from "../../../support/review-context.fixtures";
import { operationRequest, requestAddress } from "../../../support/transport-response.fixtures";
import { render, screen, waitFor } from "../../../support/presentation-test-support";
import type { OperationSubmission } from "@contracts/client";

const caseId = "00000000-0000-4000-8000-000000000001";
const binding = { kind: "NOTE", target: { kind: "ID", caseId } } as const;
const action = operationAffordance("note.add", binding, {}, ["input:noteText"]);
const basis = {
  kind: "SNAPSHOT",
  observation: {
    observedAt: "2026-11-09T12:00:00.000000Z",
    businessDate: "2026-11-09",
    timeZone: "Etc/UTC",
  },
} as const;
const current: CurrentCase = {
  subject: { kind: "CASE", caseId, revision: 4, workRevision: 6 },
  screen: {
    regions: [
      {
        role: "NOTES",
        titleId: "section.notes.label",
        count: { kind: "notes", value: 0 },
        content: { kind: "TABLE", columns: [], rows: [] },
      },
    ],
  },
  actions: [action],
  links: [],
  history: "NONE",
  nextCursor: null,
  basis,
  disclosure: "CURRENT",
};
afterEach(() => vi.unstubAllGlobals());

it.each([
  { name: "normally disclosed", lateDisclosure: false, replacement: false },
  { name: "disclosure denied while waiting", lateDisclosure: true, replacement: false },
  { name: "a replacement draft created while waiting", lateDisclosure: false, replacement: true },
])(
  "settles only the captured note without a receipt when $name",
  async ({ lateDisclosure, replacement }) => {
    const submitted: OperationSubmission[] = [];
    const withheld = Promise.withResolvers<void>();
    vi.stubGlobal(
      "fetch",
      vi.fn<typeof fetch>().mockImplementation(async (url, options) => {
        const endpoint = requestAddress(url);
        if (!endpoint.endsWith("operation.preview") && !endpoint.endsWith("operation.execute")) {
          return Response.json(
            { hostFailure: { code: "RUNTIME_STOPPING", phase: "NOT_STARTED" } },
            { status: 503 },
          );
        }
        const request = operationRequest(options?.body);
        let outcome: unknown;
        if (endpoint.endsWith("operation.preview")) {
          const review = withReviewContext(
            {
              presentation: { changes: [] },
              document: {
                screen: { regions: [] },
                subject: {
                  kind: "REVIEW",
                  confirmation: { kind: "ACKNOWLEDGEMENT" },
                  consequence: "ROUTINE",
                },
                actions: [action],
                links: [],
                history: null,
                nextCursor: null,
                basis,
                disclosure: "CURRENT",
              },
            },
            request,
          );
          outcome = { kind: "REVIEWED", review };
        } else {
          submitted.push(request);
          await withheld.promise;
          outcome = { kind: "RECEIPT_UNAVAILABLE" };
        }
        return Response.json({
          representation: "HUMAN",
          operationId: request.operationId,
          outcome,
        });
      }),
    );
    const changed = vi.fn();
    const CaseWork = ({
      available = true,
      replace = false,
    }: {
      available?: boolean;
      replace?: boolean;
    }) => {
      const { edit } = useInlineNoteDraft();
      useEffect(() => {
        if (replace) {
          edit(caseId, "A separate note draft");
        }
      }, [edit, replace]);
      const panels = useCaseWorkPanels({
        caseId: current.subject.caseId,
        current,
        disclosureAvailable: available,
        authoringAvailable: false,
        noteAuthoringAvailable: available,
        onChanged: changed,
        onLockChange: vi.fn(),
      });
      return (
        <>
          {panels.notes}
          {panels.operation}
        </>
      );
    };
    const user = userEvent.setup();
    const view = render(<CaseWork />);
    await user.type(screen.getByRole("textbox", { name: "Note" }), "Previously recorded content");
    await user.click(screen.getByRole("button", { name: "Add note" }));
    await waitFor(() => {
      expect(submitted).toHaveLength(1);
    });
    view.rerender(<CaseWork available={!lateDisclosure} replace={replacement} />);
    withheld.resolve();
    await screen.findByText(/look up the operation using its original operation ID/iu);
    const dialog = screen.getByRole("dialog");
    expect(within(dialog).getByText(submitted[0]!.operationId)).toBeVisible();
    expect(
      within(dialog).queryByRole("button", { name: /retry|resend/iu }),
    ).not.toBeInTheDocument();
    await waitFor(() => {
      expect(changed).toHaveBeenCalledTimes(1);
    });
    await user.click(within(dialog).getAllByRole("button", { name: "Close" }).at(-1)!);
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).toBeNull();
    });
    view.rerender(<CaseWork />);
    const note = screen.getByRole("textbox", { name: "Note" });
    const add = screen.getByRole("button", { name: "Add note" });
    expect(note).toHaveValue(replacement ? "A separate note draft" : "");
    if (!replacement) {
      expect(add).toBeDisabled();
      await user.click(add);
    }
    expect(submitted).toHaveLength(1);
  },
);

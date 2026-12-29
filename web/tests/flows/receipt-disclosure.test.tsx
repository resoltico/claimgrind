import { actorRefInput } from "../support/inputs";
import { onPage } from "../support/page-content";
import { expect, it, vi } from "vitest";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { OperationLookup } from "../../src/features/recovery/OperationLookup";
import { peopleReceipt } from "../support/reply.fixtures";
import { leaseClock } from "../support/lease-clock";
import { definition } from "../support/service-ui.fixtures";
import { endpointResponse } from "../support/transport-response.fixtures";

it("renders the supplied receipt view without assuming a case snapshot", async () => {
  const clock = leaseClock();
  const receipt = peopleReceipt();
  vi.stubGlobal(
    "fetch",
    vi.fn().mockImplementation(() =>
      endpointResponse("operation.get", {
        representation: "HUMAN",
        outcome: {
          kind: "ACCEPTED",
          byRequester: true,
          document: {
            ...receipt,
            screen: {
              regions: (
                [
                  {
                    titleId: "label.technicalDetails",
                    entries: [
                      {
                        key: "future-actor",
                        labelId: "label.recordedBy",
                        prominence: "PRIMARY",
                        value: {
                          kind: "ACTOR",
                          value: actorRefInput({
                            displayName: { kind: "NAMED", value: "Synthetic recorder" },
                          }),
                        },
                      },
                    ],
                  },
                ] as const
              ).map((section) => ({
                role: "FACTS" as const,
                titleId: section.titleId,
                content: { kind: "ENTRIES" as const, entries: section.entries },
              })),
            },
          },
        },
      }),
    ),
  );
  render(
    <OperationLookup
      definition={definition}
      initialOperationId="10000000-0000-7000-8000-000000000001"
    />,
  );
  expect(await screen.findByText("Synthetic recorder")).toBeVisible();
  clock.pass(14_000);
  expect(screen.getByText("Synthetic recorder")).toBeVisible();
  expect(document.querySelector('.record-view [data-entry="policyNumber"]')).toBeNull();
  // No answer renews it in time, so it leaves the page with the lease.
  vi.mocked(fetch).mockImplementation(() => Promise.withResolvers<Response>().promise);
  clock.pass(1_500);
  await waitFor(() => {
    expect(onPage()).not.toContain("Synthetic recorder");
  });
});

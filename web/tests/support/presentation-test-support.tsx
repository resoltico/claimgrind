import { OperationFeedback } from "../../src/features/operation/ReceiptFeedback";
import { useAcceptedOperation } from "../../src/hooks/useAcceptedOperation";
import { vi } from "vitest";
import { InlineNoteDraftProvider } from "../../src/features/case/InlineNoteDraft";
import { WorkspaceViewsContext } from "../../src/features/work/WorkspaceViews";
import { testWorkspaceViews } from "./view-counts.fixtures";
import { JournalContext } from "../../src/recovery/JournalContext";
import { testJournal } from "./recovery.fixtures";
import { RequesterContext } from "../../src/hooks/useRequesterContext";
import { activeRequester as requester } from "./human-requester.fixtures";
import { SessionContext } from "../../src/session/SessionContext";
import { EndpointProvider } from "../../src/hooks/EndpointProvider";
import { screen, render as testingRender, type RenderOptions } from "@testing-library/react";
import { DetailsProvider } from "../../src/ui/Details";
import type { ReactElement, ReactNode } from "react";
import { PresentationProvider } from "../../src/presentation/PresentationProvider";
export { fireEvent, screen, waitFor } from "@testing-library/react";

/** Match the exact complete amount, including the text in its digit-group elements. */
export const moneyText = (expected: string) => (_content: string, element: Element | null) =>
  element?.matches(".money-value") === true && element.textContent === expected;

const noLogout = () => Promise.resolve();
export const TestSession = ({
  children,
  credential = "csrf",
  epoch = 0,
  logout = noLogout,
}: {
  children: ReactNode;
  credential?: string;
  /** Tells one session from the next. A credential alone may change within a session. */
  epoch?: number;
  logout?: () => Promise<void>;
}) => (
  <JournalContext value={testJournal}>
    <SessionContext
      value={{
        state: { kind: "authenticated", token: credential, epoch },
        logout,
        refreshAfterTermination: vi.fn(),
        refresh: () => Promise.resolve(),
      }}
    >
      {children}
    </SessionContext>
  </JournalContext>
);
const testSession = { kind: "authenticated", token: "token", epoch: 0 } as const;
export const testWorkspaceIdentity = {
  serviceOrigin: location.origin,
  actorId: requester.subject.actorId,
  installationId: requester.subject.installationId,
  sessionEpoch: testSession.epoch,
};
const TestFeedback = ({ children }: { children: ReactNode }) => {
  const feedback = useAcceptedOperation();
  return <OperationFeedback feedback={feedback}>{children}</OperationFeedback>;
};
export const TestProviders = ({ children }: { children: ReactNode }) => (
  <JournalContext value={testJournal}>
    <PresentationProvider>
      <SessionContext
        value={{
          state: testSession,
          logout: () => Promise.resolve(),
          refreshAfterTermination: vi.fn(),
          refresh: () => Promise.resolve(),
        }}
      >
        <EndpointProvider>
          <InlineNoteDraftProvider owner={testWorkspaceIdentity}>
            <RequesterContext value={requester}>
              <WorkspaceViewsContext value={testWorkspaceViews}>
                <DetailsProvider>
                  <TestFeedback>{children}</TestFeedback>
                </DetailsProvider>
              </WorkspaceViewsContext>
            </RequesterContext>
          </InlineNoteDraftProvider>
        </EndpointProvider>
      </SessionContext>
    </PresentationProvider>
  </JournalContext>
);
export const render = (ui: ReactElement, options?: RenderOptions) =>
  testingRender(ui, { wrapper: TestProviders, ...options });

/** Accessible button queries shared by the interaction scenarios. */
export const getButton = (name: string | RegExp) => screen.getByRole("button", { name });
export const findButton = (name: string | RegExp) => screen.findByRole("button", { name });

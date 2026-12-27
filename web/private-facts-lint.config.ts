import type { OxlintConfig } from "oxlint";
import {
  coordinatorFiles,
  siblingTransportImport,
  transportAdapters,
  transportImport,
} from "./browser-transport-lint.config.ts";

type Override = NonNullable<OxlintConfig["overrides"]>[number];

/** Each may keep replies because it registers them with the display lease, or shows none. */
const privateFactOwners = [
  // The lease and its answers.
  "src/hooks/useEndpoint.ts",
  "src/hooks/useEndpointPage.ts",
  "src/hooks/usePrivateAnswer.ts",
  // One reducer holds an operation's review, conflict and receipt; useOperation registers them.
  "src/operation/operationEffects.ts",
  "src/operation/readConflict.ts",
  "src/operation/useOperation.ts",
  // Starting an approval discloses only an address at the identity provider.
  "src/operation/approval.ts",
  // Recovery registers the answers it shows.
  "src/recovery/RecoveryContext.tsx",
  "src/recovery/recoveryLookup.ts",
  // The session read and sign-out disclose no case, person or requester.
  "src/session/useSession.ts",
];
const presentationImport = {
  group: ["**/features/**", "**/shell/**", "**/components/**", "**/presentation/**"],
  message: "Lower layers must not import presentation layers.",
};
const privateRequest = {
  group: ["**/api/service", "**/api/service.ts"],
  importNames: ["requestEndpoint", "service"],
  message: "Ask with useAskPrivately, so that private facts leave the page at their deadline.",
};
/** It judges a message by its key alone, so it would let a refused command's message through. */
const noticeAdmission = {
  group: ["**/api/outcomes", "**/api/outcomes.ts"],
  importNames: ["openNotice"],
  message: "Use readerNotice or accessNotice, which also judge what was asked.",
};
/** A page may keep an opening through a mask because it can't show what is in it. */
const openingAccess = {
  group: ["**/operation/opening", "**/operation/opening.ts"],
  importNames: ["openedWith"],
  message: "Render OpenedEditor or OpenedWorkOperation, which show an opening under the lease.",
};
/** The type check guards useState, useRef and useReducer only. These keep values as well. */
const otherStateHolders = {
  name: "react",
  importNames: [
    "default",
    "Component",
    "PureComponent",
    "createRef",
    "useActionState",
    "useDeferredValue",
    "useOptimistic",
  ],
  message: "Keep state with useState, useRef or useReducer, which refuse private facts.",
};
const restricted = (...patterns: object[]): NonNullable<Override["rules"]> => ({
  "no-restricted-imports": ["error", { paths: [otherStateHolders], patterns }],
});

/** A later override replaces an earlier one, so each names every import its files must not use. */
export const importPolicy: Override[] = [
  {
    files: ["src/**/*.ts", "src/**/*.tsx"],
    rules: restricted(transportImport, privateRequest, noticeAdmission, openingAccess),
  },
  {
    files: ["src/features/operation/useOpened.ts"],
    rules: restricted(transportImport, privateRequest, noticeAdmission),
  },
  {
    files: coordinatorFiles,
    excludeFiles: transportAdapters,
    rules: restricted(
      transportImport,
      presentationImport,
      privateRequest,
      noticeAdmission,
      openingAccess,
    ),
  },
  {
    files: ["src/api/**"],
    excludeFiles: transportAdapters,
    rules: restricted(transportImport, siblingTransportImport, presentationImport),
  },
  { files: transportAdapters, rules: restricted(presentationImport) },
  {
    files: privateFactOwners,
    rules: restricted(transportImport, presentationImport, noticeAdmission, openingAccess),
  },
];

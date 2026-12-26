const listPages = "useEndpointPage registers its pages with the display lease and renews them.";
const operation = "useOperation registers the answers it shows with the display lease.";
const opening =
  "Names what an editor was opened with. The endpoint cache holds the facts and releases them.";
const recovery = "RecoveryContext registers the answers it shows with the display lease.";

/**
 * State and references that may hold private facts, by file and variable, each with its reason.
 * @type {Record<string, Record<string, string>>}
 */
export const privateFactHolders = {
  "src/features/case/CaseAttachments.tsx": {
    retainedPreview: "A file on show. useUnrenewedFacts closes it at its deadline.",
  },
  "src/features/case/useCaseWorkPanels.tsx": { editor: opening },
  "src/features/work/CaseList.tsx": { selection: opening },
  "src/features/work/ReminderQueueWork.tsx": { opening, selection: opening },
  "src/features/work/worklist/CaseReassignment.tsx": { opening },
  "src/features/work/WorkOperation.tsx": { renewed: opening },
  "src/hooks/useEndpoint.ts": {
    refreshRequest: "How to ask again. It returns the answer to the cache, which holds it.",
  },
  "src/hooks/useEndpointPage.ts": { previousPage: listPages, pages: listPages },
  "src/operation/useOperation.ts": {
    latest: operation,
    observed: "The requester's context, only compared, to tell a new answer from an old one.",
    state: operation,
    requestedReview: operation,
  },
  "src/recovery/RecoveryContext.tsx": { view: recovery, viewRef: recovery },
  "src/shell/RoutedContent.tsx": { opened: opening },
  "src/shell/ViewModule.tsx": {
    state: "The code of a view that is loaded on demand. It is generic in the view's properties.",
  },
};

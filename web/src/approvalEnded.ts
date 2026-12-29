import { announceApprovalEnd } from "./operation/approvalWindow";
import { languageDirection, loadPreferenceState } from "./presentation/preferences";
import { loadLanguage } from "./presentation/languageCatalog";
import { translate } from "./presentation/messages";

import catalogAssets from "virtual:claimgrind-catalogs";
import { installCatalogAssets } from "./api/catalog";

installCatalogAssets(catalogAssets);

const operationId = location.hash.slice(1);
if (operationId !== "") {
  announceApprovalEnd(operationId);
  // A browser may keep the window open; the page then says that it is no longer needed.
  window.close();
}

const { preferences } = loadPreferenceState();
void loadLanguage(preferences.language)
  .then(() => {
    const heading = document.getElementById("approval-ended");
    if (heading === null) {
      return;
    }
    document.documentElement.lang = preferences.language;
    document.documentElement.dir = languageDirection(preferences.language);
    heading.textContent = translate(
      preferences,
      operationId === "" ? "ui.approval.unmatched" : "ui.approval.ended",
    );
  })
  .catch(() => {
    // The static text remains.
  });

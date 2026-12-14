import "./ui/aria-layout.css";
import "virtual:claimgrind-theme.css";
import "./theme/boot";
import { PresentationProvider } from "./presentation/PresentationProvider";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { IconSprite } from "./ui/icons";
import { App } from "./shell/App";
import "./shell/login.css";
import "./ui/layout.css";

import catalogAssets from "virtual:claimgrind-catalogs";
import { installCatalogAssets } from "./api/catalog";

installCatalogAssets(catalogAssets);

const root = document.getElementById("root");
if (root === null) {
  throw new Error("Missing ClaimGrind root element.");
}

createRoot(root).render(
  <StrictMode>
    <PresentationProvider>
      <IconSprite />
      <App />
    </PresentationProvider>
  </StrictMode>,
);

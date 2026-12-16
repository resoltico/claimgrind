import { presentationPseudolanguage } from "@contracts/client";
import routes from "../../../deployment/host-auth-routes.json" with { type: "json" };
import type { Language } from "../presentation/preferences";

export const loginPath = (language: Language): string =>
  language === presentationPseudolanguage ? routes.login : `${routes.login}?language=${language}`;

import { createContext, useContext } from "react";
import type { useSession } from "./useSession";
export const SessionContext = createContext<Omit<ReturnType<typeof useSession>, "end"> | null>(
  null,
);
export const SessionEndContext = createContext<ReturnType<typeof useSession>["end"] | null>(null);
export const useSessionEndContext = () => {
  const end = useContext(SessionEndContext);
  if (end === null) {
    throw new Error("A session provider is required.");
  }
  return end;
};
export const useSessionContext = () => {
  const session = useContext(SessionContext);
  if (session === null) {
    throw new Error("A session provider is required.");
  }
  return session;
};
export const useCredential = (): string => {
  const { state } = useSessionContext();
  if (state.kind !== "authenticated") {
    return "";
  }
  return state.token;
};

import { createContext, useContext } from "react";

// The host owns permissions. A known refusal suppresses write affordances. Older hosts
// without named permissions still enforce every read and write at their endpoints.
export const StrategyReadOnly = createContext(false);
export const useReadOnly = () => useContext(StrategyReadOnly);
export const readOnlyReason = "This operator can inspect research. Managing strategies requires the Manage strategies permission.";

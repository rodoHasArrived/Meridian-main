import type { ReactNode } from "react";
import type { StrategyBuilderBacktestResponse, StrategyBuilderSavedDefinition } from "@/types";
import type { Section } from "./navigation";

export interface WindowFields { from: string; to: string; benchmarkSymbol: string; workingSetId: string }
export interface BuilderWorkspace {
  saved: StrategyBuilderSavedDefinition;
  section: Section;
  window: WindowFields;
  selectedDay: string | null;
  selectDay: (date: string) => void;
  onResearchChange: () => void;
  onWindowChange: (value: WindowFields) => void;
  report: (dirty: boolean, identity: { definitionId: string; revision: string } | null, run: StrategyBuilderBacktestResponse | null) => void;
}

export type BuilderSlot = (props: BuilderWorkspace) => ReactNode;

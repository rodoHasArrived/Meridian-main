/** Service objectives and monitoring alerts. Mirrors `ServiceObjectiveDtos` in `Meridian.Contracts.Workstation`. */

export type ServiceObjectiveState = "healthy" | "warning" | "violation" | "not-measured";

export interface ServiceObjective {
  id: string;
  name: string;
  description: string;
  state: ServiceObjectiveState;
  value: number | null;
  targetValue: number;
  criticalThreshold: number;
  unit: string;
  /** Why there is no reading; null when there is one. */
  reason: string | null;
  violatedSince: string | null;
  alertRaised: boolean;
  alertAfterSeconds: number;
  runbookSection: string;
  immediateActions: string[];
}

export interface ServiceObjectiveBoard {
  evaluatedAt: string | null;
  objectives: ServiceObjective[];
}

export interface MonitoringAlertEvent {
  id: string;
  eventType: string;
  severity: "Info" | "Warning" | "Error" | "Critical";
  source: string;
  title: string;
  message: string;
  timestamp: string;
  details: Record<string, string> | null;
}

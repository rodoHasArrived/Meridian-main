import type { DataProvenanceKind } from "@/app-shell.data-provenance-badge";
import type { SessionInfo } from "@/types";

/**
 * The shell's one system-status presentation model. Every shell status surface (the masthead
 * environment badge and trust details, the compact provenance chip, the footer status bar) reads
 * the facts it shows from here, so the same session can never be described two ways.
 *
 * The model keeps separate facts separate:
 * - execution environment: where orders would go (Live, Paper, Research, or Unknown);
 * - data provenance: what the loaded data is (Real, Simulated, Seeded, Sample, or Unknown).
 * Connectivity (provider health), refresh and freshness stay in their own builders
 * (`buildTrustStripState`, `buildWorkstationStatusItems`); they never change either fact above.
 *
 * A session environment never establishes provenance, and unknown provenance is never presented
 * as verified real data.
 */

export type ShellExecutionEnvironmentKind = "live" | "paper" | "research" | "unknown";

export interface ShellExecutionEnvironmentStatus {
  kind: ShellExecutionEnvironmentKind;
  /** Title-case label for detail rows: `Live`, `Paper`, `Research`, `Unknown`, or `Loading`. */
  label: string;
  /** Uppercase label for the persistent masthead badge. */
  badgeLabel: string;
  /** Badge style; LIVE uses the alarm-red token. */
  variant: "live" | "paper" | "research" | "default";
  /** False while the session is still resolving. */
  resolved: boolean;
}

export interface ShellDataProvenanceStatus {
  kind: DataProvenanceKind;
  /** Title-case label: `Real`, `Simulated`, `Seeded`, `Sample`, or `Unknown`. */
  label: string;
  /** Uppercase qualifier shown beside the environment badge; null only for verified real data. */
  qualifier: string | null;
  /** True only when the server asserted real data. Unknown is never verified. */
  verifiedReal: boolean;
}

export interface ShellSystemStatus {
  environment: ShellExecutionEnvironmentStatus;
  provenance: ShellDataProvenanceStatus;
  /**
   * A LIVE session showing anything other than verified real data. Hosts must render this as a
   * persistent, visible warning, never only inside a collapsed disclosure.
   */
  liveWithUnverifiedData: boolean;
}

const ENVIRONMENT_LABELS: Record<ShellExecutionEnvironmentKind, Omit<ShellExecutionEnvironmentStatus, "resolved">> = {
  live: { kind: "live", label: "Live", badgeLabel: "LIVE", variant: "live" },
  paper: { kind: "paper", label: "Paper", badgeLabel: "PAPER", variant: "paper" },
  research: { kind: "research", label: "Research", badgeLabel: "RESEARCH", variant: "research" },
  unknown: { kind: "unknown", label: "Unknown", badgeLabel: "UNKNOWN", variant: "default" }
};

const PROVENANCE_LABELS: Record<DataProvenanceKind, string> = {
  real: "Real",
  simulated: "Simulated",
  seeded: "Seeded",
  sample: "Sample",
  unknown: "Unknown"
};

/**
 * The execution environment from the session alone. A resolved session's environment shows even
 * while workspace data is still loading; with no session it is Loading or Unknown, never a guess.
 */
export function resolveExecutionEnvironment(
  session: Pick<SessionInfo, "environment"> | null | undefined,
  loading: boolean
): ShellExecutionEnvironmentStatus {
  switch (session?.environment) {
    case "live":
    case "paper":
    case "research":
      return { ...ENVIRONMENT_LABELS[session.environment], resolved: true };
    default:
      return loading
        ? { kind: "unknown", label: "Loading", badgeLabel: "LOADING", variant: "default", resolved: false }
        : { ...ENVIRONMENT_LABELS.unknown, resolved: true };
  }
}

/** Development fixtures always outrank a provenance claim; a missing claim is Unknown. */
export function resolveDataProvenanceStatus({
  dataProvenance,
  usingDevelopmentFixtures = false
}: {
  dataProvenance?: DataProvenanceKind | null;
  usingDevelopmentFixtures?: boolean;
}): ShellDataProvenanceStatus {
  const kind: DataProvenanceKind = usingDevelopmentFixtures ? "seeded" : dataProvenance ?? "unknown";
  return {
    kind,
    label: PROVENANCE_LABELS[kind],
    qualifier: kind === "real" ? null : kind.toUpperCase(),
    verifiedReal: kind === "real"
  };
}

export function buildShellSystemStatus({
  session,
  sessionLoading,
  dataProvenance,
  usingDevelopmentFixtures = false
}: {
  session: Pick<SessionInfo, "environment"> | null | undefined;
  sessionLoading: boolean;
  dataProvenance?: DataProvenanceKind | null;
  usingDevelopmentFixtures?: boolean;
}): ShellSystemStatus {
  const environment = resolveExecutionEnvironment(session, sessionLoading);
  const provenance = resolveDataProvenanceStatus({ dataProvenance, usingDevelopmentFixtures });
  return {
    environment,
    provenance,
    liveWithUnverifiedData: environment.kind === "live" && !provenance.verifiedReal
  };
}

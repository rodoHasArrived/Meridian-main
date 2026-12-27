// @vitest-environment node
import { describe, expect, it } from "vitest";
import {
  buildShellSystemStatus,
  resolveDataProvenanceStatus,
  resolveExecutionEnvironment
} from "@/app-shell.system-status";

describe("resolveExecutionEnvironment", () => {
  it.each([
    ["live", "Live", "LIVE", "live"],
    ["paper", "Paper", "PAPER", "paper"],
    ["research", "Research", "RESEARCH", "research"]
  ] as const)("labels a %s session %s", (environment, label, badgeLabel, variant) => {
    expect(resolveExecutionEnvironment({ environment }, false))
      .toEqual({ kind: environment, label, badgeLabel, variant, resolved: true });
  });

  it("never labels research Demo", () => {
    const status = resolveExecutionEnvironment({ environment: "research" }, false);
    expect(`${status.label} ${status.badgeLabel}`).not.toMatch(/demo/i);
  });

  it("is Loading while the session resolves and Unknown once nothing resolved", () => {
    expect(resolveExecutionEnvironment(null, true)).toMatchObject({ kind: "unknown", badgeLabel: "LOADING", resolved: false });
    expect(resolveExecutionEnvironment(null, false)).toMatchObject({ kind: "unknown", label: "Unknown", badgeLabel: "ENV UNKNOWN", resolved: true });
  });

  it("shows a resolved session's environment while workspace data is still loading", () => {
    expect(resolveExecutionEnvironment({ environment: "live" }, true)).toMatchObject({ kind: "live", badgeLabel: "LIVE" });
  });
});

describe("resolveDataProvenanceStatus", () => {
  it("treats a missing provenance claim as Unknown, never as verified real", () => {
    expect(resolveDataProvenanceStatus({})).toEqual({ kind: "unknown", label: "Unknown", qualifier: "UNKNOWN", verifiedReal: false });
  });

  it("lets development fixtures outrank a real claim", () => {
    expect(resolveDataProvenanceStatus({ dataProvenance: "real", usingDevelopmentFixtures: true }))
      .toMatchObject({ kind: "seeded", qualifier: "SEEDED", verifiedReal: false });
  });

  it("verifies only an asserted real provenance", () => {
    expect(resolveDataProvenanceStatus({ dataProvenance: "real" })).toEqual({ kind: "real", label: "Real", qualifier: null, verifiedReal: true });
    for (const kind of ["simulated", "seeded", "sample", "unknown"] as const) {
      expect(resolveDataProvenanceStatus({ dataProvenance: kind }).verifiedReal).toBe(false);
    }
  });
});

describe("buildShellSystemStatus", () => {
  it("keeps the execution environment independent of data provenance", () => {
    const status = buildShellSystemStatus({ session: { environment: "live" }, sessionLoading: false, dataProvenance: "seeded" });
    expect(status.environment.kind).toBe("live");
    expect(status.provenance.kind).toBe("seeded");
    expect(status.liveWithUnverifiedData).toBe(true);
  });

  it("flags a live session with unknown provenance, and not one with real data", () => {
    expect(buildShellSystemStatus({ session: { environment: "live" }, sessionLoading: false }).liveWithUnverifiedData).toBe(true);
    expect(buildShellSystemStatus({ session: { environment: "live" }, sessionLoading: false, dataProvenance: "real" }).liveWithUnverifiedData).toBe(false);
    expect(buildShellSystemStatus({ session: { environment: "paper" }, sessionLoading: false, dataProvenance: "seeded" }).liveWithUnverifiedData).toBe(false);
  });
});

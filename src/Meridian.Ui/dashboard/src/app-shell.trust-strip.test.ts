// @vitest-environment node
import { describe, expect, it } from "vitest";
import { buildTrustStripState, resolveDataSourceTone, resolveShellFreshness } from "@/app-shell.trust-strip";
import type { DataWorkspaceResponse, SessionInfo } from "@/types";

function session(environment: SessionInfo["environment"]): SessionInfo {
  return { displayName: "Ops Desk", role: "Operator", environment, activeWorkspace: "trading", commandCount: 0 };
}

function build(overrides: Partial<Parameters<typeof buildTrustStripState>[0]> = {}) {
  return buildTrustStripState({
    loading: false,
    bootstrapFailed: false,
    usingDevelopmentFixtures: true,
    workspaceErrors: {},
    session: session("paper"),
    data: null,
    ...overrides
  });
}

describe("buildTrustStripState environment", () => {
  // The environment is the masthead pill's leading badge once the session card stops
  // carrying it, so every session state must map to a label and a badge variant.
  it.each([
    ["live", "LIVE", "live"],
    ["paper", "PAPER", "paper"],
    ["research", "RESEARCH", "research"]
  ] as const)("maps a %s session to the %s badge", (environment, label, variant) => {
    expect(build({ session: session(environment) }).environment).toEqual({ label, variant, dataLabel: "SEEDED" });
  });

  it("never claims an environment before the session resolves", () => {
    expect(build({ loading: true, session: null }).environment).toMatchObject({ label: "LOADING", variant: "default" });
  });

  it("shows a resolved session's environment while workspace data is still loading", () => {
    // The session card this badge replaced showed PAPER/LIVE as soon as the session existed.
    expect(build({ loading: true, session: session("live") }).environment).toMatchObject({ label: "LIVE", variant: "live" });
  });

  it("labels an unloaded session Unknown rather than guessing an environment", () => {
    expect(build({ session: null }).environment).toMatchObject({ label: "ENV UNKNOWN", variant: "default" });
    expect(build({ session: null }).items.find((item) => item.id === "mode")).toMatchObject({ value: "Unknown", tone: "review" });
  });

  it("labels a research session Research, never Demo, whatever the data", () => {
    for (const dataProvenance of ["real", "seeded", "unknown"] as const) {
      const state = build({ session: session("research"), usingDevelopmentFixtures: false, dataProvenance });
      expect(state.environment.label).toBe("RESEARCH");
      const mode = state.items.find((item) => item.id === "mode")!;
      expect(mode.value).toBe("Research");
      expect(mode.detail).not.toMatch(/demo/i);
    }
  });

  // The badge is the one place that says what the operator is looking at, so the data
  // qualifier rides beside the environment instead of in a separate sample-data chip.
  it.each([
    ["seeded", "SEEDED"],
    ["simulated", "SIMULATED"],
    ["sample", "SAMPLE"],
    ["unknown", "UNKNOWN"]
  ] as const)("qualifies the environment with %s data", (dataProvenance, dataLabel) => {
    expect(build({ usingDevelopmentFixtures: false, dataProvenance }).environment.dataLabel).toBe(dataLabel);
  });

  it("shows the environment alone for real data", () => {
    expect(build({ usingDevelopmentFixtures: false, dataProvenance: "real" }).environment)
      .toEqual({ label: "PAPER", variant: "paper", dataLabel: null });
  });
});

describe("resolveDataSourceTone", () => {
  it("does not raise declared demo data on Paper or Demo as a warning", () => {
    for (const provenance of ["seeded", "simulated", "sample"] as const) {
      expect(resolveDataSourceTone(provenance, "paper")).toBe("ready");
      expect(resolveDataSourceTone(provenance, "research")).toBe("ready");
      expect(resolveDataSourceTone(provenance, null)).toBe("ready");
    }
  });

  it("blocks non-real data inside a LIVE session", () => {
    for (const provenance of ["seeded", "simulated", "sample"] as const) {
      expect(resolveDataSourceTone(provenance, "live")).toBe("blocked");
    }
  });

  it("asks for review when provenance was never confirmed, whatever the environment", () => {
    expect(resolveDataSourceTone("unknown", "paper")).toBe("review");
    expect(resolveDataSourceTone("unknown", "live")).toBe("review");
  });

  it("is ready for real data", () => {
    expect(resolveDataSourceTone("real", "live")).toBe("ready");
    expect(resolveDataSourceTone("real", "paper")).toBe("ready");
  });
});

const liveSession: SessionInfo = {
  displayName: "Ops", role: "Operator", environment: "live", activeWorkspace: "trading", commandCount: 1
};
const options = {
  loading: false, bootstrapFailed: false, usingDevelopmentFixtures: false, workspaceErrors: {}, session: liveSession, data: null
};

describe("shell trust evidence", () => {
  it.each(["seeded", "simulated", "sample", "unknown"] as const)("keeps the Live environment separate from %s provenance", (dataProvenance) => {
    const state = buildTrustStripState({ ...options, dataProvenance });
    const mode = state.items.find((item) => item.id === "mode")!;
    // The environment row names the execution environment; provenance stays on its own row.
    expect(mode.value).toBe("Live");
    expect(mode.detail).toMatch(dataProvenance === "unknown" ? /provenance is unverified/ : /Non-real data is loaded/);
    // No readiness navigation until the live session agrees with verified real data.
    expect(mode.href).toBeNull();
    expect(mode.tone).toBe("review");
    expect(state.environment).toMatchObject({ label: "LIVE", variant: "live", dataLabel: dataProvenance.toUpperCase() });
    expect(state.items.find((item) => item.id === "source")?.value).toBe(dataProvenance.toUpperCase());
  });
  it("fixture usage outranks even a real provenance claim", () => {
    const state = buildTrustStripState({ ...options, usingDevelopmentFixtures: true, dataProvenance: "real" });
    expect(state.items.find((item) => item.id === "mode")?.value).toBe("Live");
    expect(state.environment.dataLabel).toBe("SEEDED");
    expect(state.items.find((item) => item.id === "source")?.value).toBe("SEEDED");
  });
  it("preserves live readiness navigation for real evidence", () => {
    expect(buildTrustStripState({ ...options, dataProvenance: "real" }).items.find((item) => item.id === "mode"))
      .toMatchObject({ value: "Live", tone: "ready", href: "/trading/readiness" });
  });
  it("does not report an unknown provider state as healthy", () => {
    const data = { providers: [{ status: "Unrecognized" }] } as unknown as DataWorkspaceResponse;
    const item = buildTrustStripState({ ...options, data, dataProvenance: "real" }).items.find((row) => row.id === "providers");
    expect(item).toMatchObject({ value: "1 unverified", tone: "review", href: "/data/providers" });
  });
});

describe("resolveShellFreshness", () => {
  const item = (id: string, tone: "ready" | "review" | "blocked" | "pending", value = "x") =>
    ({ id, label: id === "providers" ? "Providers" : "Provenance", value, detail: "", tone, ariaLabel: "", href: null, actionLabel: null });

  it("takes the worst of provenance and provider health, as the masthead pill judges them", () => {
    expect(resolveShellFreshness({ items: [item("build", "blocked"), item("source", "ready"), item("providers", "review", "1 of 4 healthy")] }))
      .toEqual({ tone: "review", value: "Providers 1 of 4 healthy" });
    expect(resolveShellFreshness({ items: [item("source", "blocked", "SEEDED"), item("providers", "review")] }))
      .toEqual({ tone: "blocked", value: "Provenance SEEDED" });
    expect(resolveShellFreshness({ items: [item("source", "ready"), item("providers", "ready")] })).toEqual({ tone: "unknown", value: null });
  });

  it("does not let healthy cached providers clear a failed workspace read", () => {
    const data = { providers: [{ status: "Healthy" }] } as unknown as DataWorkspaceResponse;
    const state = build({ data, workspaceErrors: { data: "Service unavailable" } });
    expect(state.items.find(item => item.id === "providers")).toMatchObject({ tone: "blocked", value: "Unavailable" });
    expect(resolveShellFreshness(state)).toEqual({ tone: "blocked", value: "Providers Unavailable" });
  });

  it("is unknown while loading or when the pill has no source items", () => {
    expect(resolveShellFreshness({ items: [item("source", "pending"), item("providers", "pending")] }).tone).toBe("unknown");
    expect(resolveShellFreshness({ items: [] }).tone).toBe("unknown");
  });

  it("names the signed-in operator, not the session desk label, in the environment line", () => {
    const desk = { ...session("paper"), displayName: "Ops Desk" };
    const named = build({ session: desk, usingDevelopmentFixtures: false, dataProvenance: "real", signedInUsername: " ops.lead " });
    expect(named.items.find((item) => item.id === "mode")?.detail).toBe("ops.lead on the Ops Desk session is operating in paper mode.");

    const unnamed = build({ session: desk, usingDevelopmentFixtures: false, dataProvenance: "real" });
    expect(unnamed.items.find((item) => item.id === "mode")?.detail).toBe("The Ops Desk session is operating in paper mode.");
  });
});


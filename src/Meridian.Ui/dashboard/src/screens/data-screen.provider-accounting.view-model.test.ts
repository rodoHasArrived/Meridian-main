import { describe, expect, it } from "vitest";
import {
  buildProviderAccountingPanelState,
  formatResetCountdown
} from "@/screens/data-screen.provider-accounting.view-model";
import {
  buildProviderAccountingCatalogFixture,
  buildProviderConnectionHealthFixture,
  buildProviderRateLimitsFixture
} from "@/screens/data-screen.provider-accounting.test-fixtures";

const now = Date.parse("2026-07-13T12:00:00Z");

describe("provider accounting view model", () => {
  it("keeps weighted credits and the declared daily reset distinct from request counts", () => {
    const rates = buildProviderRateLimitsFixture();
    rates.providers[0] = {
      ...rates.providers[0], quotaUnit: "credits", requestsInWindow: 40,
      maxRequestsPerWindow: 55, remainingRequests: 15,
      dailyUnitsUsed: 400, dailyMaximum: 800, dailyResetPolicy: "utc-midnight"
    };
    const panel = buildProviderAccountingPanelState(buildProviderAccountingCatalogFixture(), rates, now);
    expect(panel.rateLimits[0].requestUsage).toBe("40 / 55 credits");
    expect(panel.rateLimits[0].remaining).toBe("15 credits");
    expect(panel.rateLimits[0].dailyUsage).toBe("400 / 800 credits · midnight UTC");
  });

  it("does not infer a daily quota or reset policy when the runtime did not supply one", () => {
    const rates = buildProviderRateLimitsFixture();
    const legacy = buildProviderAccountingPanelState(buildProviderAccountingCatalogFixture(), rates, now);
    expect(legacy.rateLimits[0].dailyUsage).toBe("Not available");
    rates.providers[0] = { ...rates.providers[0], dailyUnitsUsed: 1, dailyMaximum: 25 };
    const unknownReset = buildProviderAccountingPanelState(buildProviderAccountingCatalogFixture(), rates, now);
    expect(unknownReset.rateLimits[0].dailyUsage).toContain("reset policy unavailable");
    rates.providers[0].dailyMaximum = null;
    const uncapped = buildProviderAccountingPanelState(buildProviderAccountingCatalogFixture(), rates, now);
    expect(uncapped.rateLimits[0].dailyUsage).toBe("No daily cap modeled");
  });

  it("projects truthful registration failures and current retry posture", () => {
    const panel = buildProviderAccountingPanelState(
      buildProviderAccountingCatalogFixture(),
      buildProviderRateLimitsFixture(),
      now,
      buildProviderConnectionHealthFixture(null)
    );

    expect(panel.registrationTitle).toBe("1 provider registration failure");
    expect(panel.registrationFailures).toEqual([
      expect.objectContaining({
        stage: "Activate",
        module: "nyse-module",
        error: "InvalidOperationException: Provider construction failed."
      })
    ]);
    expect(panel.rateLimits).toEqual([
      expect.objectContaining({
        provider: "NYSE",
        surface: "Historical",
        status: "Rate limited",
        requestUsage: "8 / 10 requests",
        remaining: "2 requests",
        resetCountdown: "1m 5s",
        failureReason: "Current rate-limit reason: provider response.",
        retryPosture: "Retry after 1m 5s.",
        connectionPosture: "Unknown — reachability unavailable; no runtime diagnostics."
      })
    ]);
    expect(panel.historyPosture).toContain("seven UTC days");
  });

  it("distinguishes explicit disconnection from unavailable reachability", () => {
    const panel = buildProviderAccountingPanelState(
      buildProviderAccountingCatalogFixture(),
      buildProviderRateLimitsFixture(),
      now,
      buildProviderConnectionHealthFixture(false)
    );

    expect(panel.rateLimits[0].connectionPosture)
      .toBe("Disconnected — runtime probe reports unreachable (socket closed).");
  });

  it("distinguishes disabled, reconnecting, degraded, connected, and disconnected states", () => {
    const cases = [
      ["disabled", false, true, 0, "Disabled — provider runtime is not enabled."],
      ["reconnecting", true, false, 3, "Reconnecting — attempt 3; runtime is recovering."],
      ["degraded", true, false, 0, "Degraded — runtime lost healthy reachability."],
      ["connected", true, true, 0, "Connected — runtime probe reports reachable."],
      ["disconnected", true, false, 0, "Disconnected — runtime probe reports unreachable."]
    ] as const;

    for (const [connectionState, isEnabled, isConnected, reconnectAttempts, expected] of cases) {
      const health = buildProviderConnectionHealthFixture(isConnected);
      health.providers[0] = {
        ...health.providers[0],
        isEnabled,
        connectionState,
        reconnectAttempts,
        lastFailureKind: null
      };
      const panel = buildProviderAccountingPanelState(
        buildProviderAccountingCatalogFixture(),
        buildProviderRateLimitsFixture(),
        now,
        health
      );

      expect(panel.rateLimits[0].connectionPosture).toBe(expected);
    }
  });

  it("says that a failed feed is still being retried, and when it is not", () => {
    const posture = (isReconnecting: boolean) => {
      const health = buildProviderConnectionHealthFixture(false);
      health.providers[0] = {
        ...health.providers[0],
        isEnabled: true,
        connectionState: "failed",
        reconnectAttempts: 24,
        isReconnecting,
        lastFailureKind: null
      };
      return buildProviderAccountingPanelState(
        buildProviderAccountingCatalogFixture(),
        buildProviderRateLimitsFixture(),
        now,
        health
      ).rateLimits[0].connectionPosture;
    };

    expect(posture(true)).toBe("Failed — feed is down after 24 attempts; still retrying.");
    expect(posture(false)).toBe("Failed — runtime connection could not recover.");
  });

  it("counts discovery failures when no module registration attempt failed", () => {
    const catalog = buildProviderAccountingCatalogFixture();
    const panel = buildProviderAccountingPanelState(
      {
        ...catalog,
        registrationReport: {
          ...catalog.registrationReport!,
          failedModuleCount: 0,
          failures: [{
            stage: "type-load",
            subject: "Meridian.Providers.BrokenAssembly",
            moduleId: null,
            errorType: "TypeLoadException",
            errorMessage: "Provider type could not load."
          }]
        }
      },
      buildProviderRateLimitsFixture(),
      now,
      buildProviderConnectionHealthFixture(null)
    );

    expect(panel.registrationTitle).toBe("1 provider registration failure");
    expect(panel.registrationFailures).toHaveLength(1);
  });

  it("fails closed when registration and runtime state are unavailable", () => {
    const panel = buildProviderAccountingPanelState(null, null, now);

    expect(panel.registrationTitle).toBe("Registration report unavailable");
    expect(panel.registrationSummary).toContain("cannot be inferred");
    expect(panel.rateLimitSummary).toBe("Current provider rate-limit state is unavailable.");
    expect(panel.rateLimits).toEqual([]);
  });

  it("formats reset countdowns without inventing expired capacity", () => {
    expect(formatResetCountdown("2026-07-13T12:00:01Z", now)).toBe("1s");
    expect(formatResetCountdown("2026-07-13T11:59:59Z", now)).toBe("Reset due");
    expect(formatResetCountdown(null, now)).toBe("No reset pending");
    expect(formatResetCountdown("not-a-date", now)).toBe("Reset time unavailable");
  });
});

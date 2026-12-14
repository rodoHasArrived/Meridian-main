import { afterEach, describe, expect, it, vi } from "vitest";
import { formatFinancialValue } from "@/lib/financial-value-format";
import { cancelAllOrders, getPortfolioWorkspace, getTradingWorkspace, remediateQualityGap } from "@/lib/api";
import {
  EXECUTION_API_ENDPOINTS, QUALITY_API_ENDPOINTS, WORKSTATION_API_ENDPOINTS, workstationTradingEndpoint
} from "@/lib/workstation-endpoints";
import { getScenario, resolveScenarioResponse } from "@/scenarios";
import {
  accountA, accountB, integrityTrading, optionPosition, partialCancellation, pendingRemediation
} from "@/test/financial-integrity-fixtures";
import { installScenario } from "@/test/scenarios";

afterEach(() => vi.useRealTimers());

describe("financial integrity scenarios through the workstation client", () => {
  it.each([
    ["integrity.large", "Complete", 2],
    ["integrity.partial", "Partial", 3]
  ] as const)("preserves the exact amount and independent coverage in %s", async (id, availability, totalCount) => {
    installScenario(id);
    const payload = await getPortfolioWorkspace();
    expect(payload.positions).toHaveLength(totalCount);
    expect(payload.positions.filter(row => row.markFreshness?.status === "Current")).toHaveLength(2);
    expect(payload.metrics[0].id).toBe("portfolio-total-exposure");
    expect(payload.metrics[0].financialValue).toEqual({
      exactValue: "1275000.00", currency: "USD", basis: "GrossExposure", observedAtUtc: "2026-11-30T21:00:00Z",
      availability, coveredCount: 2, totalCount
    });
    expect(formatFinancialValue(payload.metrics[1].financialValue, "money"))
      .toBe(availability === "Partial" ? "-$12,500.75" : "$0.00");
    expect(formatFinancialValue(payload.metrics[2].financialValue, "money")).toBe("$0.00");
    if (availability === "Partial") {
      expect(payload.positions[2]).toMatchObject({
        markPrice: "—", exposure: "—", quantityValue: { exactValue: "10.125" }, unrealizedPnl: "-$12.5K"
      });
    }
  });

  it.each([["integrity.failed", 503], ["integrity.denied", 403]] as const)(
    "retains the %s failure without substituting successful holdings", async (id, status) => {
      installScenario(id);
      await expect(getPortfolioWorkspace()).rejects.toMatchObject({ status });
    }
  );

  it("rejects undeclared successful fixtures and unexpected account filters even when callers catch errors", async () => {
    const scenario = installScenario("integrity.orders");
    await expect(getPortfolioWorkspace()).rejects.toThrow(WORKSTATION_API_ENDPOINTS.portfolio);
    await expect(getTradingWorkspace({ fundAccountId: accountA })).rejects.toThrow(accountA);
    expect(scenario.unexpectedRequests).toHaveLength(2);
    expect(() => scenario.restore()).toThrow(accountA);
    expect(resolveScenarioResponse(getScenario("integrity.orders"), workstationTradingEndpoint(accountA))).toBeUndefined();
  });

  it("detects an omitted verification read even when all issued requests succeeded", async () => {
    const route = `GET ${WORKSTATION_API_ENDPOINTS.portfolio}`;
    const scenario = installScenario("integrity.large", { expectedRequests: [route, route] });
    await getPortfolioWorkspace();
    expect(() => scenario.restore()).toThrow("expected");
  });

  it("routes overlapping exact account queries and delivers A after B", async () => {
    vi.useFakeTimers();
    const pathA = workstationTradingEndpoint(accountA);
    const pathB = workstationTradingEndpoint(accountB);
    installScenario({
      ...getScenario("integrity.orders"),
      responses: [
        { method: "GET", path: pathA, response: { status: 200, body: { ...integrityTrading, fundAccountId: accountA }, delayMs: 100 } },
        { method: "GET", path: pathB, response: { status: 200, body: { ...integrityTrading, fundAccountId: accountB, positions: [optionPosition] } } }
      ]
    }, { expectedRequests: [`GET ${pathA}`, `GET ${pathB}`] });
    const arrival: string[] = [];
    const first = getTradingWorkspace({ fundAccountId: accountA }).then(() => arrival.push("A"));
    const second = await getTradingWorkspace({ fundAccountId: accountB });
    arrival.push("B");
    expect(second.positions[0]).toMatchObject({
      quantityValue: { exactValue: "2" }, contractMultiplierValue: { exactValue: "100" }, markPrice: "4.25", exposure: "+$850"
    });
    expect(arrival).toEqual(["B"]);
    await vi.advanceTimersByTimeAsync(100);
    await first;
    expect(arrival).toEqual(["B", "A"]);
  });

  it("distinguishes acceptance from completion and retains every order requiring recovery", async () => {
    const gap = `${QUALITY_API_ENDPOINTS.gaps}/AAPL`;
    const sweep = EXECUTION_API_ENDPOINTS.ordersCancelAll;
    installScenario({
      id: "synthetic-actions", previewPath: "/data/assurance", waitForTexts: [],
      responses: [
        { method: "POST", path: gap, response: { status: 202, body: pendingRemediation } },
        { method: "POST", path: sweep, response: { status: 200, body: partialCancellation } }
      ]
    }, { expectedRequests: [`POST ${gap}`, `POST ${sweep}`] });
    await expect(remediateQualityGap("AAPL", { gapId: "gap-AAPL", dashboardVersion: "rev-1" }))
      .resolves.toMatchObject({ status: "None", gapId: "gap-AAPL" });
    const result = await cancelAllOrders();
    expect(result).toMatchObject({ status: "Partial", brokerViewUnavailable: true });
    expect(result.stillWorking).toHaveLength(12);
    expect(result.stillWorking?.at(-1)?.orderId).toBe("paper-12");
  });
});

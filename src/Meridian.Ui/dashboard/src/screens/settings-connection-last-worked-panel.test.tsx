import { fireEvent, render, screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import type { ProviderRoutingConnection, ProviderRoutingTrustSnapshot } from "@/types";
import type { ProviderConnectionEntitlementReport } from "@/types/provider-ownership.types";
import { buildConnectionLastWorkedRows, ConnectionLastWorkedPanel } from "./settings-connection-last-worked-panel";

const connection = (connectionId: string) =>
  ({ connectionId, displayName: connectionId, providerFamilyId: "alpaca", enabled: true }) as ProviderRoutingConnection;
const snapshot = (connectionId: string, isHealthy: boolean, healthCheckedAt: string | null) =>
  ({ connectionId, isHealthy, healthStatus: isHealthy ? "Healthy" : "Failed", healthCheckedAt }) as ProviderRoutingTrustSnapshot;
const report = (connectionId: string, reportedAt: string | null) =>
  ({ connectionId, accounts: [{ externalAccountId: "PA-1", syncedAt: "2026-12-24T09:00:00Z", reportedAt }] }) as unknown as ProviderConnectionEntitlementReport;

const connections = [connection("recent"), connection("old"), connection("failing"), connection("never")];
const snapshots = [
  snapshot("recent", true, "2026-12-24T08:00:00Z"), snapshot("old", true, "2026-12-01T08:00:00Z"),
  snapshot("failing", false, "2026-12-24T09:00:00Z")
];

describe("ConnectionLastWorkedPanel", () => {
  it("puts the longest silent first and never counts a failed check or a sync attempt as working", () => {
    const rows = buildConnectionLastWorkedRows(connections, snapshots, [report("failing", "2026-12-10T08:00:00Z"), report("never", null)]);
    expect(rows.map(row => [row.connectionId, row.lastWorkedAt])).toEqual([
      ["never", null], ["old", "2026-12-01T08:00:00Z"], ["failing", "2026-12-10T08:00:00Z"], ["recent", "2026-12-24T08:00:00Z"]
    ]);
    expect(rows[2].lastCheck).toMatch(/^Failed at /);
  });

  it("loads only when opened and still answers when account reports are refused", async () => {
    const api = {
      connections: vi.fn().mockResolvedValue(connections), snapshots: vi.fn().mockResolvedValue(snapshots),
      entitlements: vi.fn().mockRejectedValue(new Error("forbidden"))
    };
    render(<ConnectionLastWorkedPanel api={api} />);
    expect(api.connections).not.toHaveBeenCalled();
    const details = screen.getByText("When each connection last worked").closest("details")!;
    details.open = true;
    fireEvent(details, new Event("toggle"));
    const table = await screen.findByRole("table", { name: "When each connection last worked" });
    expect(within(table).getAllByText("No success recorded")).toHaveLength(2);
    expect(table).toHaveTextContent("Account reports not available");
  });
});

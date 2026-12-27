import { render, screen } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getRecoveryStatus } from "@/lib/api/operations-visibility.api";
import { RecoveryStatusPanel } from "@/screens/settings-recovery-status";
import type { RecoveryStatus } from "@/types/operations-visibility";

vi.mock("@/lib/api/operations-visibility.api", () => ({ getRecoveryStatus: vi.fn() }));

const unproven = { state: "Unproven" as const, measuredSeconds: null, limitSeconds: null };
const status = (overrides: Partial<RecoveryStatus>): RecoveryStatus => ({
  available: true, unreadableReceipts: 0, lastBackup: null, lastBackupFailedAtUtc: null, lastDrill: null,
  recoveryPoint: unproven, recoveryTime: unproven, ...overrides
});

describe("RecoveryStatusPanel", () => {
  beforeEach(() => { vi.mocked(getRecoveryStatus).mockReset(); });

  it("says never recorded and unproven when there are no receipts", async () => {
    vi.mocked(getRecoveryStatus).mockResolvedValue(status({}));
    const { container } = render(<RecoveryStatusPanel />);
    expect(await screen.findAllByText("Never recorded")).toHaveLength(2);
    expect(screen.getAllByText("Unproven")).toHaveLength(2);
    expect((await axe(container)).violations).toEqual([]);
  });

  it("shows evaluated objectives with their limits and a newer failed backup", async () => {
    vi.mocked(getRecoveryStatus).mockResolvedValue(status({
      lastBackup: { startedAtUtc: "2026-12-20T01:00:00Z", completedAtUtc: "2026-12-20T01:05:00Z", passed: true },
      lastBackupFailedAtUtc: "2026-12-21T01:00:00Z",
      lastDrill: { startedAtUtc: "2026-12-20T01:00:00Z", completedAtUtc: "2026-12-20T02:00:00Z", passed: true },
      recoveryPoint: { state: "Proven", measuredSeconds: 120, limitSeconds: 3600 },
      recoveryTime: { state: "Breached", measuredSeconds: 9000, limitSeconds: 7200 }
    }));
    render(<RecoveryStatusPanel />);
    expect(await screen.findByText("Met: 2 min, limit 60 min")).toBeInTheDocument();
    expect(screen.getByText("Not met: 150 min, limit 120 min")).toBeInTheDocument();
    expect(screen.getByText("The latest backup attempt failed")).toBeInTheDocument();
  });

  it("shows the nightly restore check, and never reads an unknown result as a pass", async () => {
    const check = { readable: true, passed: false, completedAtUtc: "2026-12-21T03:00:00Z", lastPassedAtUtc: null, overdue: true };
    vi.mocked(getRecoveryStatus).mockResolvedValue(status({ restoreCheck: check }));
    const { unmount } = render(<RecoveryStatusPanel />);
    expect((await screen.findByText("Nightly restore check")).nextElementSibling).toHaveTextContent(/^Failed, .*It has never passed\. A newer result is overdue$/);
    unmount();
    vi.mocked(getRecoveryStatus).mockResolvedValue(status({ restoreCheck: { ...check, readable: false } }));
    render(<RecoveryStatusPanel />);
    expect((await screen.findByText("Nightly restore check")).nextElementSibling).toHaveTextContent("Could not be read");
  });

  it("does not say never recorded when the records cannot be read", async () => {
    vi.mocked(getRecoveryStatus).mockResolvedValue(status({ available: false }));
    render(<RecoveryStatusPanel />);
    expect(await screen.findByText("Backup records could not be read")).toBeInTheDocument();
    expect(screen.queryByText("Never recorded")).not.toBeInTheDocument();
  });
});

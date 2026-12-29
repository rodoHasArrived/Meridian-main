import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import { render } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import type { SetupPageCapabilityDto, SetupPageReadinessDto } from "@/types";
import { PageReadinessNotice } from "./page-readiness-notice";

const ledgerDetail = "No ledger database connection is configured. This host has no ledger store, so ledger books and journal posting are unavailable.";

function capability(overrides: Partial<SetupPageCapabilityDto> = {}): SetupPageCapabilityDto {
  return {
    id: "investment-accounting",
    label: "Investment accounting",
    status: "NotConfigured",
    headline: "Investment accounting: not configured on this host",
    statusDetail: "Needs: Ledger database connection (not configured)",
    needsAttention: true,
    steps: [{
      order: 1,
      prerequisiteId: "persistence-ledger",
      label: "Ledger database connection",
      status: "NotConfigured",
      detail: ledgerDetail,
      remediation: {
        summary: "Set MERIDIAN_DATABASE_URL in the host environment and restart Meridian.",
        actionLabel: null,
        route: null,
        configurationKeys: ["MERIDIAN_DATABASE_URL"],
        requiresHostRestart: true,
        documentationPath: null
      },
      unblocksCapabilityIds: ["investment-accounting"],
      isDeferred: false
    }],
    ...overrides
  };
}

function answer(page: string, capabilities: SetupPageCapabilityDto[]): SetupPageReadinessDto {
  return { evaluatedAtUtc: "2026-12-22T15:00:00Z", evaluatedBy: "host", page, capabilities };
}

function notice(page: string, load: (page: string) => Promise<SetupPageReadinessDto>, enabled = true) {
  return <MemoryRouter><PageReadinessNotice page={page} load={load} enabled={enabled} /></MemoryRouter>;
}

describe("PageReadinessNotice", () => {
  it("says why the page is limited and what to configure", async () => {
    render(notice("/accounting", async (page) => answer(page, [capability()])));

    const region = await screen.findByRole("region", { name: "Investment accounting: not configured on this host" });
    expect(within(region).getByRole("status")).toHaveTextContent(ledgerDetail);
    expect(within(region).getByText(/Set MERIDIAN_DATABASE_URL/)).toBeInTheDocument();
    expect(within(region).getByRole("link", { name: "Open Setup Assistant" })).toHaveAttribute("href", "/settings");
  });

  it("stays silent for unverified capabilities, unassessed pages and failed reads", async () => {
    for (const load of [
      vi.fn(async (page: string) => answer(page, [capability({ status: "Unverified", needsAttention: false })])),
      vi.fn(async (page: string) => answer(page, [])),
      vi.fn(async () => { throw new Error("offline"); })
    ]) {
      const { unmount } = render(notice("/accounting", load));
      await waitFor(() => expect(load).toHaveBeenCalledOnce());
      await Promise.resolve();
      expect(screen.queryByRole("status")).not.toBeInTheDocument();
      unmount();
    }
  });

  it("never shows one page's answer above another, and reuses a recent answer on return", async () => {
    let finishTrading: (value: SetupPageReadinessDto) => void = () => undefined;
    const load = vi.fn((page: string) => page === "/accounting"
      ? Promise.resolve(answer(page, [capability()]))
      : new Promise<SetupPageReadinessDto>((resolve) => { finishTrading = resolve; }));
    const { rerender } = render(notice("/accounting", load));
    await screen.findByRole("status");

    rerender(notice("/trading", load));
    expect(screen.queryByRole("status")).not.toBeInTheDocument();

    rerender(notice("/accounting", load));
    finishTrading(answer("/trading", [capability({ headline: "Paper trading: degraded" })]));
    expect(await screen.findByRole("status")).toHaveTextContent("Investment accounting");
    expect(load).toHaveBeenCalledTimes(2);
  });

  it("hides a notice for this visit but shows the capability again when its state changes", async () => {
    const load = vi.fn(async (page: string) => answer(page, [page === "/accounting"
      ? capability()
      : capability({ status: "ConfigurationInvalid", headline: "Investment accounting: configuration was rejected" })]));
    const { rerender } = render(notice("/accounting", load));

    await userEvent.click(await screen.findByRole("button", { name: /^Hide notice/ }));
    expect(screen.queryByRole("status")).not.toBeInTheDocument();

    rerender(notice("/accounting/close", load));
    expect(await screen.findByRole("status")).toHaveTextContent("configuration was rejected");
  });

  it("does not ask the host while disabled", () => {
    const load = vi.fn(async (page: string) => answer(page, [capability()]));
    render(notice("/accounting", load, false));
    expect(load).not.toHaveBeenCalled();
  });
});

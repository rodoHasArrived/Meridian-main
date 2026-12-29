import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getJson, putJson } from "@/lib/api/http-client";
import type { BrokerageReview } from "@/lib/api/brokerage-refresh.api";
import { BrokerageRefresh } from "./brokerage-refresh";

vi.mock("@/lib/api/http-client", async importOriginal => ({
  ...await importOriginal<typeof import("@/lib/api/http-client")>(), getJson: vi.fn(), putJson: vi.fn()
}));
const link: BrokerageReview = {
  accountId: "acct", name: "Treasury", linkId: "exact", providerId: "sample",
  externalAccountSuffix: "…0123", canSchedule: true, canDisable: true,
  dependencies: ["Portfolio and activity refresh"], schedule: { matchesLink: true, revision: "one" },
  order: { intent: "equity", state: "Evidence missing", reasons: ["A block flag was not reported."] }
};

describe("broker link review", () => {
  beforeEach(() => { vi.resetAllMocks(); });

  it("loads on request and asks for terms without dispatching anything", async () => {
    vi.mocked(getJson).mockResolvedValueOnce([{ ...link, canSchedule: false }]).mockResolvedValueOnce([{
      ...link, order: { intent: "spread", state: "Blocked", reasons: ["Requires options level 3."] }
    }]);
    const { container } = render(<BrokerageRefresh />);
    expect(getJson).not.toHaveBeenCalled();
    fireEvent.click(screen.getByText("Review broker links"));
    expect(await screen.findByText("A block flag was not reported.")).toBeVisible();
    expect(screen.getByText("Portfolio and activity refresh")).toBeVisible();
    expect(screen.queryByText("Set daily time")).toBeNull();
    expect((await axe(container)).violations).toEqual([]);
    fireEvent.change(screen.getByRole("combobox"), { target: { value: "spread" } });
    expect(await screen.findByText("Requires options level 3.")).toBeVisible();
    expect(getJson).toHaveBeenLastCalledWith("/api/fund-accounts/brokerage-sync/review?intent=spread",
      expect.objectContaining({ allowDevelopmentFallback: false }));
    expect(putJson).not.toHaveBeenCalled();
  });

  it("uses the reviewed identity and revision to save and stop daily reads", async () => {
    vi.mocked(getJson).mockResolvedValueOnce([link]).mockResolvedValueOnce([{
      ...link, schedule: { utcTime: "10:30", revision: "two", matchesLink: true, owner: "operator" }
    }]).mockResolvedValueOnce([link]);
    vi.mocked(putJson).mockResolvedValue({});
    render(<BrokerageRefresh />);
    fireEvent.click(screen.getByText("Review broker links"));
    fireEvent.click(await screen.findByText("Set daily time"));
    fireEvent.change(screen.getByLabelText("Daily UTC time for Treasury"), { target: { value: "10:30" } });
    fireEvent.click(screen.getByText("Save time"));
    const path = "/api/fund-accounts/acct/brokerage-sync/refresh-schedule";
    expect(putJson).toHaveBeenCalledWith(path, { linkId: "exact", expectedRevision: "one", utcTime: "10:30" });
    fireEvent.click(await screen.findByLabelText("Stop daily refresh for Treasury"));
    await waitFor(() => expect(putJson).toHaveBeenLastCalledWith(path, { linkId: "exact", expectedRevision: "two", utcTime: null }));
    expect(await screen.findByText("Off")).toBeVisible();
  });

  it("removes stale edit controls on an unconfirmed write and offers a new read", async () => {
    vi.mocked(getJson).mockResolvedValueOnce([{ ...link, schedule: { matchesLink: true, utcTime: "09:00" } }])
      .mockResolvedValueOnce([]);
    vi.mocked(putJson).mockRejectedValueOnce(new Error("stale revision"));
    render(<BrokerageRefresh />);
    fireEvent.click(screen.getByText("Review broker links"));
    fireEvent.click(await screen.findByLabelText("Stop daily refresh for Treasury"));
    expect(await screen.findByRole("alert")).toHaveTextContent("unconfirmed");
    expect(screen.queryByText("Stop daily refresh")).toBeNull();
    fireEvent.click(screen.getByText("Refresh broker links"));
    expect(await screen.findByText(/No active broker links/)).toBeVisible();
    expect(putJson).toHaveBeenCalledTimes(1);
  });
});

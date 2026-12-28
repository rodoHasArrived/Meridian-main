import { act, fireEvent, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import { getJson, postJson } from "@/lib/api/http-client";
import { UI_API_ROUTES as routes } from "@/lib/ui-api-routes.generated";
import { MarginRateComparison } from "./margin-rate-comparison";

vi.mock("@/lib/api/http-client", () => ({ getJson: vi.fn(), postJson: vi.fn() }));

const query = { fundAccountId: "fund-1", linkId: "link-1", chargedOn: "2026-12-15" };
const charge = { version: "retained", eventId: "fee-17", signedAmount: "-2.000000000000000001",
  chargedAtUtc: "2026-12-15T16:00:00Z", retainedAtUtc: "2026-12-15T17:00:00Z", evidencePath: "reconciliation/statement-17" };
const selection = { ...query, charges: [charge] };
const period = { firstDay: "2026-12-14", lastDay: "2026-12-14" };
const result = {
  ...query, ...period, charge, loanDaysUsd: "12000", annualizedChargePercent: "6.000000",
  compoundedSofrPercent: "3.600000", differenceBasisPoints: "240.0000",
  opening: { date: period.firstDay, level: "1.2", readAt: "2026-12-16T16:00:00Z", sourceNote: "As reported" },
  closing: { date: query.chargedOn, level: "1.20012", readAt: "2026-12-16T16:00:00Z", sourceNote: "As reported" },
  notes: ["Observation only."],
  dailyReports: [{ date: period.firstDay, loan: "12000", reportedAt: "2026-12-14T16:00:00Z" }]
};
const date = (label: RegExp, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });
const show = () => render(<MarginRateComparison fundAccountId="fund-1" linkId="link-1" name="Broker A" today="2026-12-16" />);
const button = () => screen.getByRole("button", { name: "Compare with SOFR" });
const find = async (user: ReturnType<typeof userEvent.setup>) => {
  date(/Charge date/, query.chargedOn);
  await user.click(screen.getByRole("button", { name: "Find statement charges" }));
};

async function select(user: ReturnType<typeof userEvent.setup>) {
  await find(user);
  await user.click(await screen.findByRole("radio", { name: /-2.000000000000000001 USD/ }));
  date(/First day/, period.firstDay);
  date(/Last day/, period.lastDay);
  expect(button()).toBeDisabled();
  await user.click(screen.getByRole("checkbox", { name: /live account/ }));
  expect(button()).toBeDisabled();
  await user.click(screen.getByRole("checkbox", { name: /ACT/ }));
  expect(button()).toBeEnabled();
}

describe("Statement charge comparison", () => {
  beforeEach(() => {
    vi.mocked(getJson).mockReset().mockResolvedValue(selection);
    vi.mocked(postJson).mockReset().mockResolvedValue(result);
  });

  it("waits for the operator and sends only the selected version and confirmed dates to Meridian", async () => {
    const user = userEvent.setup();
    const view = show();
    expect(getJson).not.toHaveBeenCalled();
    await select(user);
    expect(getJson).toHaveBeenCalledWith(routes.PortfolioMarginInterestEvents + "?" + new URLSearchParams(query),
      expect.objectContaining({ allowDevelopmentFallback: false, requireCompleteResponse: true }));
    expect(postJson).not.toHaveBeenCalled();
    await user.click(button());
    expect(postJson).toHaveBeenCalledWith(routes.PortfolioMarginRateComparison, {
      ...query, ...period, chargeVersion: "retained", confirmPeriodAndAct360: true, confirmLiveStatementAccount: true
    }, expect.objectContaining({ allowDevelopmentFallback: false, requireCompleteResponse: true }));
    expect(await screen.findByText("+240.0000 bp")).toBeInTheDocument();
    await user.click(screen.getByText("Calculation and sources"));
    expect(screen.getByText(/1.20012/)).toBeVisible();
    expect(screen.getByText(/statement-17/)).toBeVisible();
    expect((await axe(view.container)).violations).toEqual([]);
    date(/First day/, "2026-12-13");
    expect(screen.queryByText("+240.0000 bp")).not.toBeInTheDocument();
    expect(button()).toBeDisabled();
  });

  it("clears a selection after revoked access and never revives stale results", async () => {
    const user = userEvent.setup();
    let finish!: (value: unknown) => void;
    vi.mocked(postJson).mockReturnValueOnce(new Promise(resolve => { finish = resolve; }))
      .mockRejectedValueOnce(new ApiError({ path: "/synthetic", status: 403 }));
    show();
    await select(user);
    await user.click(button());
    date(/Charge date/, "2026-12-16");
    await act(async () => { finish(result); });
    expect(screen.queryByText("+240.0000 bp")).not.toBeInTheDocument();
    await select(user);
    await user.click(button());
    expect(await screen.findByRole("alert")).toBeVisible();
    expect(screen.queryByRole("radio")).not.toBeInTheDocument();
    expect(screen.queryByText(/statement-17/)).not.toBeInTheDocument();
  });

  it("distinguishes no evidence from a mismatched account", async () => {
    const user = userEvent.setup();
    vi.mocked(getJson).mockResolvedValueOnce({ ...selection, charges: [] })
      .mockResolvedValueOnce({ ...selection, linkId: "former-link" });
    show();
    await find(user);
    expect(await screen.findByText(/No verified/)).toBeVisible();
    await find(user);
    expect(await screen.findByRole("alert")).toBeVisible();
    expect(screen.queryByRole("radio")).not.toBeInTheDocument();
    expect(postJson).not.toHaveBeenCalled();
  });
});

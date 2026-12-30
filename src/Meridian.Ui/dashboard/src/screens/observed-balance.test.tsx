import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ObservedBalance } from "./observed-balance";
import type { ObservedBalanceReview } from "@/types/observed-balance.types";

const accountId = "11111111-1111-1111-1111-111111111111";
const fetchMock = vi.fn<typeof fetch>();

function review(change: Partial<ObservedBalanceReview> = {}): ObservedBalanceReview {
  return {
    fundAccountId: accountId, accountName: "Synthetic account", providerId: "synthetic", status: "Ready", currency: "USD",
    observedAtUtc: "2026-12-28T15:00:00Z", asOfDate: "2026-12-28", cash: "100.10", securities: "721034985779000.11",
    total: "721034985779100.21", positions: [{ symbol: "ABC", quantity: "10.5", marketValue: "20" }, { symbol: "XYZ", quantity: "1", marketValue: null }],
    refusals: [], cautions: ["1 position(s) have no value in USD."], current: null, change: "721034985779100.21", becomesCurrent: true,
    attestation: "Self-attested: not independently reviewed.", reviewToken: "token-1", canAccept: true, ...change
  };
}

const response = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
const open = async () => {
  render(<ObservedBalance accountId={accountId} />);
  expect(fetchMock).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole("button", { name: "Review this balance" }));
};
const accept = () => screen.queryByRole("button", { name: "Accept this balance" });

beforeEach(() => {
  fetchMock.mockReset();
  vi.stubGlobal("fetch", fetchMock);
});
afterEach(() => vi.unstubAllGlobals());

describe("Accepting a read-only balance", () => {
  it("shows exact figures, keeps an unknown value unknown and accepts the reviewed token", async () => {
    fetchMock.mockResolvedValueOnce(response(review()))
      .mockResolvedValueOnce(response(review({ status: "Accepted", reviewToken: null, acceptedBy: "owner", acceptedAtUtc: "2026-12-28T16:00:00Z" })));
    await open();

    expect(await screen.findAllByText("721,034,985,779,100.21 USD")).toHaveLength(2);
    expect(screen.getByRole("row", { name: /XYZ/ })).toHaveTextContent("Not available");
    expect(screen.getByText(/Self-attested/)).toBeInTheDocument();
    await userEvent.click(accept()!);

    expect(await screen.findByText("Accepted")).toBeInTheDocument();
    const [url, init] = fetchMock.mock.calls[1];
    expect(url).toBe(`/api/fund-accounts/${accountId}/brokerage-sync/observed-balance`);
    expect(JSON.parse(String(init?.body))).toEqual({ reviewToken: "token-1" });
    expect(accept()).not.toBeInTheDocument();
  });

  it("names why an old read is refused and offers no accept", async () => {
    fetchMock.mockResolvedValueOnce(response(review({ status: "Refused", reviewToken: null, refusals: ["This read is more than 2 days old."] })));
    await open();
    expect(await screen.findByText("This read is more than 2 days old.")).toBeInTheDocument();
    expect(accept()).not.toBeInTheDocument();
  });

  it("blocks a second accept after a newer read until the operator reviews again", async () => {
    fetchMock.mockResolvedValueOnce(response(review()))
      .mockResolvedValueOnce(response({ detail: "A newer read arrived after this review." }, 409))
      .mockResolvedValueOnce(response(review({ reviewToken: "token-2" })));
    await open();
    await userEvent.click(await screen.findByRole("button", { name: "Accept this balance" }));
    expect(await screen.findByText(/A newer read arrived/)).toBeInTheDocument();
    expect(accept()).toBeDisabled();
    await userEvent.click(screen.getByRole("button", { name: "Review again" }));
    await vi.waitFor(() => expect(accept()).toBeEnabled());
  });

  it.each([
    ["another account's figures", review({ fundAccountId: "other" })],
    ["a rounded number", { ...review(), total: 12.5 }],
    ["a refusal without a reason", review({ status: "Refused", refusals: [] })]
  ])("does not show %s", async (_, body) => {
    fetchMock.mockResolvedValueOnce(response(body));
    await open();
    expect(await screen.findByRole("alert")).toHaveTextContent("Could not load the read-only balance.");
    expect(accept()).not.toBeInTheDocument();
  });

  it("hides accept from a caller who may only read", async () => {
    fetchMock.mockResolvedValueOnce(response(review({ canAccept: false })));
    await open();
    expect(await screen.findByText(/Self-attested/)).toBeInTheDocument();
    expect(accept()).not.toBeInTheDocument();
  });
});

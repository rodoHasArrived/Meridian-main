import { render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import type { ExecutionOrderTerms } from "@/lib/api/execution-workflows.api";
import { BrokerOrderTermsPanel, draftTermsNotAccepted } from "./trading-screen.broker-order-terms";

const robinhood = (overrides: Partial<ExecutionOrderTerms> = {}): ExecutionOrderTerms => ({
  gatewayId: "robinhood", brokerName: "Robinhood (unofficial)", mode: "Live", basis: "BrokerageAdapterDeclaration",
  termsEnforcedAtAdmission: ["OrderType", "TimeInForce", "ExtendedHours", "FractionalShares"], orderTypes: ["Market", "Limit", "StopMarket", "StopLimit"],
  timeInForce: ["Day", "GoodTilCancelled", "ImmediateOrCancel", "FillOrKill"], supportsOrderModification: false,
  supportsExtendedHours: false, supportsFractionalShares: true, supportsShortSelling: false,
  assetClasses: ["equity"], markets: ["US"], ...overrides
});

describe("broker order terms on the ticket", () => {
  it("states what the adapter declares and that it is not the account's permissions", async () => {
    render(<BrokerOrderTermsPanel orderType="Limit" sessionIntent="RegularOnly" api={{ load: vi.fn().mockResolvedValue(robinhood()) }} />);

    const panel = await screen.findByRole("region", { name: "Order terms the broker connection accepts" });
    await screen.findByText("Order types");
    expect(panel).toHaveTextContent("extended-hours or fractional-share terms is refused before it is sent.");
    expect(panel).toHaveTextContent("Short sales are shown as declared and left to the account's permissions and the broker.");
    expect(panel).toHaveTextContent("This is not the account's permissions.");
    expect(screen.getByText("Order types").nextSibling).toHaveTextContent("Market, Limit, Stop market, Stop limit");
    expect(screen.getByText("Short sales").nextSibling).toHaveTextContent("Not accepted");
    expect(screen.getByText("Fractional shares").nextSibling).toHaveTextContent("Accepted");
    expect(screen.getByText("Amending a working order").nextSibling).toHaveTextContent("Cancel and resubmit");
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });

  it("warns when the draft asks for an extended session the connection does not accept", async () => {
    render(<BrokerOrderTermsPanel orderType="Limit" sessionIntent="ExtendedHours" api={{ load: vi.fn().mockResolvedValue(robinhood()) }} />);

    expect(await screen.findByRole("alert")).toHaveTextContent("Robinhood (unofficial) does not accept extended-hours orders through this connection.");
  });

  it("shows overnight trading apart from extended hours", async () => {
    render(<BrokerOrderTermsPanel orderType="Limit" sessionIntent="RegularOnly"
      api={{ load: vi.fn().mockResolvedValue(robinhood({ supportsExtendedHours: true, supportsOvernightTrading: false })) }} />);

    await screen.findByText("Order types");
    expect(screen.getByText("Extended hours").nextSibling).toHaveTextContent(/^Accepted$/);
    expect(screen.getByText("Overnight (9 PM–4 AM ET)").nextSibling).toHaveTextContent("Not accepted");
  });

  it("shows the early-close late session apart from extended hours", async () => {
    render(<BrokerOrderTermsPanel orderType="Limit" sessionIntent="RegularOnly"
      api={{ load: vi.fn().mockResolvedValue(robinhood({ supportsExtendedHours: true, supportsOvernightTrading: true, supportsEarlyCloseLateSession: false })) }} />);

    await screen.findByText("Order types");
    expect(screen.getByText("Extended hours").nextSibling).toHaveTextContent(/^Accepted$/);
    expect(screen.getByText("Late session on early-close days (1–5 PM ET)").nextSibling).toHaveTextContent("Not accepted");
  });

  it("says not declared for a gateway that declared nothing, never accepted or not accepted", async () => {
    const paper = robinhood({ brokerName: "Paper simulator", mode: "Paper", basis: "GatewayDeclaration", termsEnforcedAtAdmission: [],
      supportsExtendedHours: null, supportsFractionalShares: null, supportsShortSelling: null, supportsOrderModification: true });
    render(<BrokerOrderTermsPanel orderType="Limit" sessionIntent="ExtendedHours" api={{ load: vi.fn().mockResolvedValue(paper) }} />);

    await screen.findByText("Short sales");
    expect(screen.getByText("Short sales").nextSibling).toHaveTextContent("Not declared");
    expect(screen.getByText("Extended hours").nextSibling).toHaveTextContent("Not declared");
    expect(screen.getByText("Overnight (9 PM–4 AM ET)").nextSibling).toHaveTextContent("Not declared");
    expect(screen.getByText("Fractional shares").nextSibling).toHaveTextContent("Not declared");
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });

  it("keeps the ticket usable and says the server checks still apply when the terms cannot be read", async () => {
    render(<BrokerOrderTermsPanel orderType="Limit" sessionIntent="RegularOnly" api={{ load: vi.fn().mockRejectedValue(new Error("offline")) }} />);

    expect(await screen.findByText(/The server checks still apply\./)).toBeInTheDocument();
    expect(screen.queryByText("Order types")).not.toBeInTheDocument();
  });

  it("compares stop market and stop limit independently without treating a generic stop as supported", () => {
    expect(draftTermsNotAccepted(robinhood(), "StopMarket", "RegularOnly")).toEqual([]);
    expect(draftTermsNotAccepted(robinhood(), "StopLimit", "RegularOnly")).toEqual([]);
    expect(draftTermsNotAccepted(robinhood(), "Stop", "RegularOnly")).toHaveLength(1);
    expect(draftTermsNotAccepted(robinhood({ orderTypes: ["StopLimit"] }), "StopMarket", "RegularOnly"))
      .toEqual(["Robinhood (unofficial) does not accept stop market orders."]);
    expect(draftTermsNotAccepted(robinhood({ orderTypes: ["StopMarket"] }), "StopLimit", "RegularOnly"))
      .toEqual(["Robinhood (unofficial) does not accept stop limit orders."]);
  });
});

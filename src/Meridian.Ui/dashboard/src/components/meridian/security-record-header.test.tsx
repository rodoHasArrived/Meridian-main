import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import { describe, expect, it, vi } from "vitest";
import { SecurityRecordHeader, type SecurityRecordHeaderProps } from "./security-record-header";

const props: SecurityRecordHeaderProps = {
  titleId: "title",
  record: {
    kind: "instrument", id: "sec-1", name: "Apple Inc.", identifier: "Ticker AAPL", assetClass: "Equity", status: "Active",
    asOf: "2024-06-15T00:00:00Z", trust: "Identity on file", trustTone: "ready"
  },
  version: 3,
  currency: "USD",
  statusLabel: "Active",
  statusVariant: "success",
  trust: {
    status: "ready",
    posture: { tone: "Blocked", trustScore: 65, summary: "Trust is blocked by 1 open conflict.", openConflictCount: 1 }
  },
  onReviewConflicts: vi.fn()
};

describe("SecurityRecordHeader", () => {
  it("states what the record is, the server's trust verdict and why, and the version", async () => {
    const onReviewConflicts = vi.fn();
    render(<SecurityRecordHeader {...props} onReviewConflicts={onReviewConflicts} />);

    expect(screen.getByRole("heading", { name: "Apple Inc." })).toHaveAttribute("id", "title");
    expect(screen.getByText("Ticker AAPL")).toBeInTheDocument();
    expect(screen.getByText("Trust").parentElement).toHaveTextContent("Blocked65 of 100");
    expect(screen.getByText("Version").parentElement).toHaveTextContent("3from 2024-06-15");
    expect(screen.getByText("Trust is blocked by 1 open conflict.")).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: "Review 1 open conflict" }));
    expect(onReviewConflicts).toHaveBeenCalledOnce();
  });

  it("never shows a score or a verdict it did not receive", () => {
    const { rerender } = render(<SecurityRecordHeader {...props} trust={{ status: "loading" }} />);
    expect(screen.getByText("Trust").parentElement).toHaveTextContent("Loading");

    rerender(<SecurityRecordHeader {...props} trust={{ status: "unavailable" }} />);
    expect(screen.getByText("Trust").parentElement).toHaveTextContent("Not available");
    expect(screen.getByText(/could not be read/)).toBeInTheDocument();

    rerender(<SecurityRecordHeader {...props} trust={{ status: "ready", posture: { tone: "Unknown", trustScore: 0, summary: "Trust posture is unavailable.", openConflictCount: 0 } }} />);
    expect(screen.getByText("Trust").parentElement).toHaveTextContent("Not assessed");
    expect(screen.queryByText("of 100")).not.toBeInTheDocument();
    expect(screen.queryByRole("button")).not.toBeInTheDocument();
  });

  it("flags a record without a primary identifier", () => {
    render(<SecurityRecordHeader {...props} record={{ ...props.record!, identifier: "" }} />);
    expect(screen.getByText("No primary identifier")).toBeInTheDocument();
  });

  it("lists why the record is blocked, what to do, and links a term to its editor field", () => {
    render(
      <MemoryRouter>
        <SecurityRecordHeader
          {...props}
          trust={{
            status: "ready",
            posture: { tone: "Blocked", trustScore: 40, summary: "Trust is blocked by validation.", openConflictCount: 0 },
            validation: {
              evaluatedAtUtc: "2026-12-24T00:00:00Z", hasBlockingIssues: true, criticalIssueCount: 0, errorIssueCount: 1,
              issues: [
                { severity: "Error", code: "SM_BOND_COUPON_MISSING", title: "Coupon rate is missing", message: "A fixed bond needs a coupon rate.",
                  affectedFields: ["assetSpecificTerms.couponRate", "identifiers.isPrimary"], suggestedAction: "Enter the coupon from the offering document." },
                { severity: "Warning", code: "SM_PRICING_SOURCE", title: "Pricing source is missing", message: "No pricing source.", affectedFields: [], suggestedAction: "Name one." }
              ]
            }
          }}
        />
      </MemoryRouter>
    );

    const reasons = within(screen.getByRole("region", { name: "Why this security is blocked" }));
    expect(reasons.getByText("Coupon rate is missing")).toBeInTheDocument();
    expect(reasons.getByText("Enter the coupon from the offering document.")).toBeInTheDocument();
    expect(reasons.getByRole("link", { name: "Edit Coupon rate in the passport" }))
      .toHaveAttribute("href", "/portfolio/asset-detail?securityId=sec-1&tab=passport&field=assetSpecificTerms.couponRate");
    // The editor cannot select an identifier flag, so it is named without a link that would go nowhere.
    expect(reasons.getAllByRole("link")).toHaveLength(1);
    expect(reasons.queryByText("Pricing source is missing")).not.toBeInTheDocument();
    expect(screen.getByText("Not blocking: 1 other note")).toBeInTheDocument();
  });
});

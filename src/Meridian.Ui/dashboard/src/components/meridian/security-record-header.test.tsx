import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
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
});

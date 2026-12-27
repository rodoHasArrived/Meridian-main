import { act, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ActivationStatusGate, describeActivationFailure } from "@/features/first-run/activation-status-gate";
import { ApiError, createApiErrorFromResponseBody } from "@/lib/api-errors";

const failed = (status: number, body = "{}") => createApiErrorFromResponseBody("/api/workstation/first-run", status, body);

describe("ActivationStatusGate", () => {
  afterEach(() => { vi.useRealTimers(); window.history.replaceState(null, "", "/"); });

  it("offers a sign-in link that returns to this page when the host asks for sign-in", () => {
    window.history.replaceState(null, "", "/workstation/trading?tab=orders");
    render(<ActivationStatusGate phase="failed" error={failed(401)} onRetry={vi.fn()} />);

    expect(screen.getByRole("alert")).toHaveTextContent("Sign in to open Meridian");
    expect(screen.getByRole("link", { name: "Sign in" }))
      .toHaveAttribute("href", `/login?returnUrl=${encodeURIComponent("/workstation/trading?tab=orders")}`);
    expect(screen.queryByText(/host is running/i)).not.toBeInTheDocument();
  });

  it("counts down the wait the host asked for, then checks again once", () => {
    vi.useFakeTimers();
    const onRetry = vi.fn();
    render(<ActivationStatusGate phase="failed" error={failed(429, JSON.stringify({ retryAfterSeconds: 3 }))} onRetry={onRetry} />);

    expect(screen.getByRole("alert")).toHaveTextContent("Too many requests");
    expect(screen.getByRole("timer")).toHaveTextContent("checks again in 3 seconds");
    expect(screen.getByRole("button", { name: "Retry activation check" })).toBeDisabled();

    act(() => { vi.advanceTimersByTime(2_000); });
    expect(screen.getByRole("timer")).toHaveTextContent("checks again in 1 second.");
    expect(onRetry).not.toHaveBeenCalled();

    act(() => { vi.advanceTimersByTime(1_000); });
    act(() => { vi.advanceTimersByTime(5_000); });
    expect(onRetry).toHaveBeenCalledTimes(1);
  });

  it("says the host cannot be reached only when nothing answered", () => {
    render(<ActivationStatusGate phase="failed" error={new TypeError("Failed to fetch")} onRetry={vi.fn()} />);
    expect(screen.getByRole("alert")).toHaveTextContent("The Meridian host cannot be reached");
    expect(screen.getByRole("button", { name: "Retry activation check" })).toBeEnabled();
  });

  it("keeps any other failure unknown", () => {
    render(<ActivationStatusGate phase="failed" error={failed(500)} onRetry={vi.fn()} />);
    expect(screen.getByRole("alert")).toHaveTextContent("Activation state is unknown");
    expect(screen.queryByRole("link", { name: "Sign in" })).not.toBeInTheDocument();
  });

  it("waits a full minute when a 429 names no wait, and treats a permission refusal as unknown", () => {
    expect(describeActivationFailure(new ApiError({ path: "/x", status: 429, responseBody: "slow down" })))
      .toEqual({ kind: "too-many-requests", retryAfterSeconds: 60 });
    expect(describeActivationFailure(failed(403))).toEqual({ kind: "unknown" });
  });
});

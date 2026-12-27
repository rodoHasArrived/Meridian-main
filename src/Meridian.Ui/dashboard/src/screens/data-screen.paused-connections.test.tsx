import { screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import { renderWithRouter } from "@/test/render";
import { PausedConnections, parseTimeSpanMs, type PausedConnection, type PausedConnectionsResponse } from "./data-screen.paused-connections";

const connection = (overrides: Partial<PausedConnection>): PausedConnection => ({
  name: "polygon-historical", state: "Open", lastStateChange: "2026-12-23T14:30:00Z",
  tripCount: 1, lastError: "BadGateway", cooldownRemaining: null, ...overrides
});
const response = (breakers: PausedConnection[], overallHealth = "Red"): PausedConnectionsResponse =>
  ({ overallHealth, breakers, timestamp: "2026-12-23T14:30:10Z" });
const row = (name: string) => screen.getByRole("rowheader", { name }).closest("tr")!;

describe("PausedConnections", () => {
  it("separates a pause in force from one that ended and is waiting for a call", async () => {
    renderWithRouter(<PausedConnections load={vi.fn().mockResolvedValue(response([
      connection({ name: "stooq-historical", state: "Closed", tripCount: 3 }),
      connection({ name: "tiingo-historical", lastStateChange: "2026-12-23T09:00:00Z", lastError: null }),
      connection({ cooldownRemaining: "00:00:20.5000000" })
    ]))} />);

    await screen.findByRole("table", { name: "Connections paused since the host started" });
    const active = within(row("polygon-historical"));
    expect(active.getByText("Paused")).toBeInTheDocument();
    expect(active.getByText(/14:30:30/)).toBeInTheDocument();
    expect(active.getByText("BadGateway")).toBeInTheDocument();

    const ended = within(row("tiingo-historical"));
    expect(ended.getByText("Waiting to retry")).toBeInTheDocument();
    expect(ended.queryByText("Paused")).not.toBeInTheDocument();
    expect(ended.getByText("n/a")).toBeInTheDocument();
    expect(ended.getByText("Not reported")).toBeInTheDocument();

    expect(within(row("stooq-historical")).getByText("Resumed")).toBeInTheDocument();
    expect(screen.getAllByRole("rowheader").map((cell) => cell.textContent))
      .toEqual(["polygon-historical", "tiingo-historical", "stooq-historical"]);
  });

  it("does not call an empty list healthy", async () => {
    renderWithRouter(<PausedConnections load={vi.fn().mockResolvedValue(response([], "Green"))} />);
    expect(await screen.findByText("No pauses recorded since the host started.")).toBeInTheDocument();
    expect(screen.getByText(/not a health check/)).toBeInTheDocument();
    expect(screen.queryByText(/green|healthy/i)).not.toBeInTheDocument();
  });

  it("says when the host does not record pauses instead of reporting none", async () => {
    renderWithRouter(<PausedConnections load={vi.fn().mockResolvedValue(response([], "Unknown"))} />);
    expect(await screen.findByText(/This host does not record connection pauses/)).toBeInTheDocument();
    expect(screen.queryByText(/No pauses recorded/)).not.toBeInTheDocument();
  });

  it("explains a refused read", async () => {
    renderWithRouter(<PausedConnections load={vi.fn().mockRejectedValue(
      new ApiError({ path: "/api/resilience/circuit-breakers", status: 403 }))} />);
    expect(await screen.findByRole("alert")).toHaveTextContent(/permission/i);
    expect(screen.queryByText(/No pauses recorded/)).not.toBeInTheDocument();
  });

  it("recovers from a failed read through Retry", async () => {
    const load = vi.fn().mockRejectedValueOnce(new Error("Service unavailable")).mockResolvedValueOnce(response([connection({})]));
    renderWithRouter(<PausedConnections load={load} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("Service unavailable");
    await userEvent.setup().click(screen.getByRole("button", { name: "Retry loading paused connections" }));
    expect(await screen.findByRole("rowheader", { name: "polygon-historical" })).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });

  it("reads .NET durations and refuses anything else", () => {
    expect(parseTimeSpanMs("00:00:29.9812345")).toBe(29981);
    expect(parseTimeSpanMs("1.02:03:04")).toBe(93_784_000);
    expect(parseTimeSpanMs("soon")).toBeNull();
    expect(parseTimeSpanMs(null)).toBeNull();
  });
});

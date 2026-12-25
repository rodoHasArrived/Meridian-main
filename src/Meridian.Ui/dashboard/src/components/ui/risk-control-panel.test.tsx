import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import { StrictMode } from "react";
import { RiskControlPanel } from "@/components/ui/risk-control-panel";
import * as api from "@/lib/api";
import { GlobalRefreshProvider } from "@/lib/global-refresh";
import { createApiErrorFromResponseBody } from "@/lib/api-errors";

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api")>("@/lib/api");
  return {
    ...actual,
    getRiskRules: vi.fn().mockResolvedValue([
      {
        ruleName: "PositionLimit",
        state: "Healthy",
        summary: "No position breaches.",
        isBreached: false,
        threshold: "5000",
        currentValue: "2500",
        asOf: "2026-05-01T00:00:00Z",
        recentViolations: []
      },
      {
        ruleName: "OrderRateThrottle",
        state: "Observe",
        summary: "Approaching throughput limit.",
        isBreached: false,
        threshold: "60 orders/minute",
        currentValue: "50 orders/minute",
        asOf: "2026-05-01T00:00:00Z",
        recentViolations: ["Observed 50 orders in the last minute."]
      }
    ]),
    getRiskRuleConfig: vi.fn().mockImplementation((ruleName: string) => {
      if (ruleName === "FatFinger") {
        return Promise.resolve({
          ruleName: "FatFinger",
          maxOrderQuantity: 1000,
          maxPriceDeviationPercent: 5,
          maxDrawdownPercent: null,
          maxOrdersPerMinute: null
        });
      }
      if (ruleName === "DailyLossLimit") {
        // The host composes the daily loss rule but sets no limit.
        return Promise.resolve({
          ruleName: "DailyLossLimit",
          defaultMaxPositionSize: null,
          symbolPositionLimits: null,
          maxDrawdownPercent: null,
          maxOrdersPerMinute: null,
          maxDailyLoss: null
        });
      }
      if (ruleName === "PriceCollar") {
        return Promise.resolve({
          ruleName: "PriceCollar",
          priceCollarPercent: 3,
          maxDrawdownPercent: null,
          maxOrdersPerMinute: null
        });
      }
      return Promise.resolve({
        ruleName: "DrawdownCircuitBreaker",
        defaultMaxPositionSize: null,
        symbolPositionLimits: null,
        maxDrawdownPercent: 5,
        maxOrdersPerMinute: null
      });
    }),
    updateRiskRuleConfig: vi.fn().mockResolvedValue({
      ruleName: "DrawdownCircuitBreaker",
      defaultMaxPositionSize: null,
      symbolPositionLimits: null,
      maxDrawdownPercent: 6,
      maxOrdersPerMinute: null
    })
  };
});

describe("RiskControlPanel", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it("renders risk rules and saves drawdown threshold updates", async () => {
    const user = userEvent.setup();
    render(<RiskControlPanel />);

    await screen.findByText("Position limit");
    expect(screen.getByRole("region", { name: "Trading risk controls" })).toHaveAttribute("aria-busy", "false");
    expect(screen.getByText("Order rate throttle")).toBeInTheDocument();
    expect(screen.getByText(/Rule violation timeline/i)).toBeInTheDocument();

    expect(screen.getByText("Fat-finger limits")).toBeInTheDocument();
    expect(screen.getByLabelText("Maximum order quantity")).toBeInTheDocument();
    expect(screen.getByLabelText("Maximum price deviation percent")).toBeInTheDocument();
    expect(screen.getByText("Price collar")).toBeInTheDocument();
    expect(screen.getByLabelText("Price collar percent")).toBeInTheDocument();

    const input = screen.getByLabelText("Drawdown threshold percent");
    expect(input).toHaveAttribute("aria-describedby", "risk-drawdown-threshold-help risk-control-status");
    await user.clear(input);
    await user.type(input, "6.0");
    await user.click(screen.getByRole("button", { name: "Save drawdown threshold" }));

    await waitFor(() => {
      expect(api.updateRiskRuleConfig).toHaveBeenCalledWith("DrawdownCircuitBreaker", {
        maxDrawdownPercent: 6,
        reason: "Updated from risk control panel."
      });
    });
    expect(await screen.findByRole("status")).toHaveTextContent("Drawdown threshold saved.");
    expect(input).toHaveValue("6");
    expect(document.getElementById("risk-control-status")).toHaveTextContent("Drawdown threshold saved.");
  });

  it("says the daily loss limit is not set when the host composes it without one", async () => {
    render(<MemoryRouter><RiskControlPanel /></MemoryRouter>);

    await screen.findByText("Position limit");
    expect(await screen.findByTestId("daily-loss-limit-note")).toHaveTextContent(
      "Daily loss limit is not set, so it does not limit trading.");
  });

  it("loads the other risk controls when the host does not serve the daily loss limit", async () => {
    const original = vi.mocked(api.getRiskRuleConfig).getMockImplementation()!;
    vi.mocked(api.getRiskRuleConfig).mockImplementation((ruleName: string) =>
      ruleName === "DailyLossLimit" ? Promise.reject(new Error("Not Found")) : original(ruleName));
    try {
      render(<MemoryRouter><RiskControlPanel /></MemoryRouter>);

      await screen.findByText("Position limit");
      expect(screen.queryByTestId("daily-loss-limit-note")).not.toBeInTheDocument();
      expect(screen.queryByRole("alert")).not.toBeInTheDocument();
      expect(screen.getByLabelText("Drawdown threshold percent")).toHaveValue("5");
    } finally {
      vi.mocked(api.getRiskRuleConfig).mockImplementation(original);
    }
  });

  it("reloads on the header refresh without a refresh button of its own", async () => {
    const { rerender } = render(<GlobalRefreshProvider sequence={0}><RiskControlPanel /></GlobalRefreshProvider>);
    await screen.findByText("Position limit");
    expect(screen.queryByRole("button", { name: /Refresh|Retry/ })).not.toBeInTheDocument();
    expect(api.getRiskRules).toHaveBeenCalledTimes(1);
    rerender(<GlobalRefreshProvider sequence={1}><RiskControlPanel /></GlobalRefreshProvider>);
    await waitFor(() => expect(api.getRiskRules).toHaveBeenCalledTimes(2));
  });

  it("keeps a typed, unsaved threshold when the header refresh fires and reads again once it is saved", async () => {
    const user = userEvent.setup();
    const { rerender } = render(<GlobalRefreshProvider sequence={0}><RiskControlPanel /></GlobalRefreshProvider>);
    await screen.findByText("Position limit");
    const input = screen.getByLabelText("Drawdown threshold percent");
    await user.clear(input);
    await user.type(input, "7.5");
    rerender(<GlobalRefreshProvider sequence={1}><RiskControlPanel /></GlobalRefreshProvider>);
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(input).toHaveValue("7.5");
    expect(api.getRiskRules).toHaveBeenCalledTimes(1);
    // Drawdown, fat-finger and price-collar settings, and the read-only daily loss limit.
    expect(api.getRiskRuleConfig).toHaveBeenCalledTimes(4);

    await user.click(screen.getByRole("button", { name: "Save drawdown threshold" }));
    expect(await screen.findByRole("status")).toHaveTextContent("Drawdown threshold saved.");
    expect(api.getRiskRules).toHaveBeenCalledTimes(2);
    rerender(<GlobalRefreshProvider sequence={2}><RiskControlPanel /></GlobalRefreshProvider>);
    await waitFor(() => expect(api.getRiskRules).toHaveBeenCalledTimes(3));
  });

  it("settles on loaded risk controls under React StrictMode", async () => {
    render(
      <StrictMode>
        <RiskControlPanel />
      </StrictMode>
    );

    expect(await screen.findByText("Position limit")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Trading risk controls" })).toHaveAttribute("aria-busy", "false");
    expect(screen.queryByText("Loading risk rules...")).not.toBeInTheDocument();
    expect(screen.queryByText("Loading rule violations...")).not.toBeInTheDocument();
  });

  it("renders structured API error details when a risk update fails", async () => {
    const user = userEvent.setup();
    vi.mocked(api.updateRiskRuleConfig).mockRejectedValueOnce(
      createApiErrorFromResponseBody(
        "/api/risk/rules/DrawdownCircuitBreaker/config",
        409,
        JSON.stringify({
          title: "Risk configuration rejected",
          detail: "The proposed threshold conflicts with the active governance policy.",
          errors: {
            maxDrawdownPercent: ["Lower the threshold or obtain approval before retrying."]
          }
        })
      )
    );

    render(<RiskControlPanel />);

    await screen.findByText("Position limit");

    const input = screen.getByLabelText("Drawdown threshold percent");
    await user.clear(input);
    await user.type(input, "6");
    await user.click(screen.getByRole("button", { name: "Save drawdown threshold" }));

    const alert = await screen.findByRole("alert");
    expect(within(alert).getByText("The proposed threshold conflicts with the active governance policy.")).toBeInTheDocument();
    expect(within(alert).getByText("Meridian service returned 409. Open diagnostics for technical details.")).toBeInTheDocument();
    expect(within(alert).getByText("Risk configuration rejected")).toBeInTheDocument();
    expect(within(alert).getByText("maxDrawdownPercent: Lower the threshold or obtain approval before retrying.")).toBeInTheDocument();
  });

  it("explains a missing risk service instead of leaking an empty response body", async () => {
    vi.mocked(api.getRiskRules).mockRejectedValueOnce(createApiErrorFromResponseBody("/api/risk/rules", 404, "{}"));

    render(<MemoryRouter><RiskControlPanel /></MemoryRouter>);

    const alert = await screen.findByRole("alert");
    expect(within(alert).getByText("Risk controls aren't available on this host")).toBeInTheDocument();
    expect(within(alert).getByRole("link", { name: "What enables this" })).toHaveAttribute("href", "/settings/diagnostics");
    expect(within(alert).getByRole("button", { name: "Retry" })).toBeInTheDocument();
    expect(alert).not.toHaveTextContent("{}");
    expect(within(alert).queryByRole("listitem")).not.toBeInTheDocument();
  });

  it("keeps save disabled with a reason when the drawdown value is empty", async () => {
    const user = userEvent.setup();
    render(<RiskControlPanel />);

    await screen.findByText("Position limit");

    const input = screen.getByLabelText("Drawdown threshold percent");
    await user.clear(input);

    const save = screen.getByRole("button", {
      name: "Save drawdown threshold unavailable: Enter a drawdown threshold before saving."
    });
    expect(save).toBeDisabled();
    expect(save).toHaveAttribute("title", "Enter a drawdown threshold before saving.");
  });

  it("surfaces load failures with a recovery action", async () => {
    vi.mocked(api.getRiskRules).mockRejectedValueOnce(
      createApiErrorFromResponseBody(
        "/api/risk/rules",
        503,
        JSON.stringify({
          title: "Risk runtime unavailable",
          detail: "The risk service is restarting."
        })
      )
    );

    render(<MemoryRouter><RiskControlPanel /></MemoryRouter>);

    expect(await screen.findByRole("alert")).toHaveTextContent("The risk service is restarting.");
    expect(screen.getByText("Risk runtime unavailable")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Refresh/ })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Retry" })).toBeEnabled();
    expect(screen.getByText("No risk rules are currently available.")).toBeInTheDocument();
  });
});

import { fireEvent, render, screen } from "@testing-library/react";
import { axe } from "jest-axe";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api/account-oversight.api";
import type { AccountCashForecastSnapshot, OversightScope } from "@/types/account-oversight";
import { ArrangementOverlay } from "./accounting-screen.arrangement-overlay";

vi.mock("@/lib/api/account-oversight.api", () => ({ overlayArrangements: vi.fn() }));
const overlay = vi.mocked(api.overlayArrangements);
afterEach(() => vi.resetAllMocks());

const snapshot = { snapshotId: "s1" } as AccountCashForecastSnapshot;
const scope = {} as OversightScope;
const loan = '{"templateId":"fixed-rate-bullet","name":"Loan","currency":"USD","principal":50000.10,"repayment":{"kind":"Bullet"},"paymentMonths":12}';
const choose = (text: string) => fireEvent.change(screen.getByLabelText("Arrangement definitions"), { target: { files: [new File([text], "loan.json")] } });

describe("ArrangementOverlay", () => {
  it("sends the file's exact terms and shows funding before and after", async () => {
    overlay.mockResolvedValue({
      snapshotId: "s1", asOfDate: "2026-10-06", through: "2026-10-15", changesForecast: false, arrangements: [{ index: 0, name: "Loan", included: true, excludedContingencies: [], diagnostics: [] }],
      diagnostics: [{ code: "CurrencyNotForecast", severity: "Warning", field: "arrangements", message: "The account has no EUR forecast." }],
      currencies: [{ currency: "USD", minimumCashThreshold: "20000", hypotheticalReceipts: "0", hypotheticalPayments: "53000", additionalFundingChange: "9000",
        forecast: { minimumCash: "64000", minimumCashDate: "2026-10-12", firstBreachDate: null, additionalFundingRequired: "0" },
        withArrangements: { minimumCash: "11000", minimumCashDate: "2026-10-12", firstBreachDate: "2026-10-12", additionalFundingRequired: "9000" } }]
    });
    render(<ArrangementOverlay snapshot={snapshot} scope={scope} />);
    expect(screen.getByRole("button", { name: "Show effect on funding" })).toBeDisabled();
    choose(loan);
    expect(await screen.findByText("Selected: Loan")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Show effect on funding" }));
    expect(await screen.findByLabelText("Overlay result")).toHaveTextContent("Funding required 0 → 9000 (change 9000)");
    expect(screen.getByLabelText("Overlay result")).toHaveTextContent("no EUR forecast");
    expect(overlay.mock.calls[0][3]).toEqual([]);
    expect(overlay.mock.calls[0][2]).toEqual([{ templateId: "fixed-rate-bullet", name: "Loan", currency: "USD", principal: "50000.10", repayment: { kind: "Bullet" }, paymentMonths: 12 }]);
    expect((await axe(document.body)).violations).toEqual([]);
  });

  it("refuses a file that is not a definition", async () => {
    render(<ArrangementOverlay snapshot={snapshot} scope={scope} />);
    choose("{}");
    expect(await screen.findByRole("alert")).toHaveTextContent("not an arrangement definition");
    expect(screen.getByRole("button", { name: "Show effect on funding" })).toBeDisabled();
  });
});

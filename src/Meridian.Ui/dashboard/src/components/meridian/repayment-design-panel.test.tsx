import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import fixture from "../../../../../../tests/fixtures/repayment-design.json";
import { apiPostJson } from "@/lib/api";
import { RepaymentDesignPanel } from "./repayment-design-panel";

vi.mock("@/lib/api", () => ({ apiPostJson: vi.fn() }));
const post = vi.mocked(apiPostJson);
const { draft, expected } = fixture;
const packet = '{ "opaque": "12345.678900" }\n';
const response = { ...expected, draft, fingerprint: "abc", definitionJson: "{}", packet, errors: [] };
const route = "/api/financial-arrangements/repayment-design";

afterEach(() => {
  vi.restoreAllMocks();
  vi.resetAllMocks();
  vi.unstubAllGlobals();
});

function open() {
  render(<RepaymentDesignPanel />);
  fireEvent.click(screen.getByText("Design repayments from forecast cash"));
}

function upload() {
  fireEvent.change(screen.getByLabelText("Open and verify repayment packet"),
    { target: { files: [{ size: packet.length, text: async () => packet }] } });
}

describe("Borrower repayment design", () => {
  it("submits the shared forecast exactly and preserves displayed server decimals and packet text", async () => {
    post.mockResolvedValue(response);
    open();
    const fields: Record<string, string> = {
      "Loan name": draft.name, "Forecast source": draft.forecastSource, "Forecast revision": draft.forecastRevision,
      "Forecast as of (by loan start)": draft.forecastAsOf, "Loan start": draft.startDate, "Loan maturity": draft.maturityDate,
      "Months per payment": draft.paymentMonths, "Loan currency": draft.currency, "Loan principal": draft.principal,
      "Annual fixed rate (%)": draft.annualRatePercent, "Fee per payment": draft.feePerPayment,
      "Minimum coverage (×, at least 1)": draft.targetCoverage
    };
    for (const [label, value] of Object.entries(fields)) fireEvent.change(screen.getByLabelText(label), { target: { value } });
    fireEvent.click(screen.getByText("Add forecast period"));
    fireEvent.click(screen.getByText("Remove period 3"));
    draft.forecast.forEach((row, index) => {
      const period = within(screen.getByRole("group", { name: "Period " + (index + 1) }));
      fireEvent.change(period.getByLabelText("Payment date"), { target: { value: row.paymentDate } });
      fireEvent.change(period.getByLabelText("Base cash"), { target: { value: row.available } });
      fireEvent.change(period.getByLabelText("Downside cash"), { target: { value: row.downsideAvailable } });
    });
    fireEvent.click(screen.getByText("Calculate repayments"));
    expect(await screen.findByRole("status")).toHaveTextContent("Total payments 111,000 USD");
    expect(screen.getByRole("status")).toHaveTextContent("versus equal principal 1,800 USD");
    expect(post).toHaveBeenCalledWith(route, { draft }, expect.objectContaining({ allowDevelopmentFallback: false }));
    expected.periods.forEach((row, index) => {
      const cells = within(screen.getAllByRole("row")[index + 1]).getAllByRole("cell");
      expect(cells.map((cell) => cell.textContent?.replaceAll(",", ""))).toEqual([row.paymentDate, row.openingBalance, row.interest, row.fee, row.principal,
        row.closingBalance, row.debtService, row.coverage, row.downsideCoverage, row.downsideHeadroom, row.downsideShortfall]);
    });

    const createObjectURL = vi.fn((_blob: Blob) => "blob:test");
    vi.stubGlobal("URL", { createObjectURL, revokeObjectURL: vi.fn() });
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => {});
    fireEvent.click(screen.getByText("Save repayment packet"));
    const blob = createObjectURL.mock.calls[0][0];
    const reader = new FileReader();
    reader.readAsText(blob);
    await waitFor(() => expect(reader.result).toBe(packet));
  });

  it("reopens only verified terms and invalidates results immediately on edit", async () => {
    post.mockResolvedValueOnce(response);
    open();
    upload();
    await screen.findByText("Save repayment packet");
    expect(post).toHaveBeenCalledWith(route, { packet }, expect.anything());
    expect(screen.getByLabelText("Forecast revision")).toHaveValue(draft.forecastRevision);
    fireEvent.change(screen.getByLabelText("Loan principal"), { target: { value: "2" } });
    expect(screen.queryByRole("table")).toBeNull();
    expect(screen.queryByText("Save repayment packet")).toBeNull();
    post.mockResolvedValueOnce({ errors: ["Packet mismatch"] });
    upload();
    expect(await screen.findByRole("alert")).toHaveTextContent("Packet mismatch");
    expect(screen.getByLabelText("Loan principal")).toHaveValue("2");
  });

  it("ignores a late replay after an edit", async () => {
    let finish!: (value: typeof response) => void;
    const pending = new Promise<typeof response>((resolve) => { finish = resolve; });
    post.mockReturnValueOnce(pending);
    open();
    upload();
    await waitFor(() => expect(post).toHaveBeenCalled());
    fireEvent.change(screen.getByLabelText("Loan name"), { target: { value: "Edited" } });
    await act(async () => finish(response));
    expect(screen.getByLabelText("Loan name")).toHaveValue("Edited");
    expect(screen.queryByRole("table")).toBeNull();
  });
});

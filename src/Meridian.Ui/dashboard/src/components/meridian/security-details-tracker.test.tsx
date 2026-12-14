import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  LotsTrackerPanel,
  parseStoredLots,
  parseStoredOverrides,
  SecurityDetailsPanel,
  type OperatorOverridesService
} from "@/components/meridian/security-details-tracker";
import type { SecurityLot } from "@/components/meridian/security-details-tracker.view-model";
import type { OperatorOverridesDto, SecurityIdentityDrillIn, SecurityMasterEntry } from "@/types";

const lotsKey = "meridian.security.lots.AAPL";

const lots: SecurityLot[] = [
  {
    lotId: "lot-aapl-1",
    tradeDate: "2026-04-01",
    quantity: 100,
    price: 184.25,
    fees: 1.25,
    note: "Opening sleeve"
  }
];

const securityEntry: SecurityMasterEntry = {
  securityId: "sec-1",
  displayName: "Apple Inc.",
  status: "Active",
  classification: {
    assetClass: "Equity",
    subType: "CommonStock",
    primaryIdentifierKind: "Ticker",
    primaryIdentifierValue: "AAPL"
  },
  economicDefinition: {
    currency: "USD",
    version: 3,
    effectiveFrom: "2024-01-01T00:00:00Z",
    effectiveTo: null,
    subType: "CommonStock",
    assetFamily: "Equity",
    issuerType: "Corporate"
  }
};

const securityIdentity: SecurityIdentityDrillIn = {
  securityId: "sec-1",
  displayName: "Apple Inc.",
  assetClass: "Equity",
  status: "Active",
  version: 3,
  effectiveFrom: "2024-01-01T00:00:00Z",
  effectiveTo: null,
  identifiers: [
    {
      kind: "Ticker",
      value: "AAPL",
      isPrimary: true,
      validFrom: "2024-01-01T00:00:00Z",
      validTo: null,
      provider: "Nasdaq"
    }
  ],
  aliases: []
};

const operatorOverrides: OperatorOverridesDto = {
  securityId: "sec-1",
  values: {
    issuer: "Apple Inc."
  },
  updatedBy: "ops",
  updatedAt: "2026-05-19T09:00:00Z"
};

describe("LotsTrackerPanel", () => {
  it("validates persisted lots before using them", () => {
    expect(parseStoredLots([
      { lotId: "lot-1", tradeDate: "2026-01-02", quantity: 10, price: 20 },
      { lotId: "bad-fees", tradeDate: "2026-01-02", quantity: 10, price: 20, fees: "wrong" },
      { lotId: "bad-price", tradeDate: "2026-01-02", quantity: 10, price: "20" }
    ])).toEqual([
      { lotId: "lot-1", tradeDate: "2026-01-02", quantity: 10, price: 20, fees: 0, note: "" }
    ]);
  });

  beforeEach(() => {
    window.localStorage.clear();
    window.localStorage.setItem(lotsKey, JSON.stringify(lots));
  });

  it("renders add-lot draft fields with helper and validation semantics from the view model", () => {
    render(<LotsTrackerPanel securityId="AAPL" currency="USD" />);

    const quantity = screen.getByLabelText("Quantity");
    const price = screen.getByLabelText("Price");
    const note = screen.getByLabelText("Note");

    expect(screen.getByRole("group", { name: "Add lot for AAPL" })).toBeInTheDocument();
    expect(quantity).toHaveAttribute(
      "aria-describedby",
      "security-lots-aapl-draft-quantity-help security-lots-aapl-draft-quantity-error"
    );
    expect(quantity).toHaveAttribute("aria-errormessage", "security-lots-aapl-draft-quantity-error");
    expect(screen.getByText("Use positive quantity for long lots and negative quantity for short lots.")).toBeInTheDocument();
    expect(screen.getByText("Quantity is required.")).toBeInTheDocument();
    expect(price).toHaveAttribute(
      "aria-describedby",
      "security-lots-aapl-draft-price-help security-lots-aapl-draft-price-error"
    );
    expect(screen.getByText("Price is required.")).toBeInTheDocument();
    expect(note).toHaveAttribute("aria-describedby", "security-lots-aapl-draft-note-help");
    expect(screen.getByText("Add lot unavailable: Quantity is required.")).toHaveAttribute(
      "id",
      "security-lots-aapl-draft-status"
    );
    expect(screen.getByRole("button", { name: "Add lot unavailable: Quantity is required." })).toHaveAttribute(
      "aria-describedby",
      "security-lots-aapl-draft-status"
    );
  });

  it("identifies browser-only lots and the manual valuation price", () => {
    window.localStorage.setItem("meridian.security.overrides.AAPL", JSON.stringify({ marketPrice: "192" }));
    render(<LotsTrackerPanel securityId="AAPL" currency="USD" />);

    expect(screen.getByRole("heading", { name: "Local lot tracker" })).toBeInTheDocument();
    expect(screen.getByTestId("lots-local-only-badge")).toHaveTextContent("Browser only · not in ledger");
    expect(screen.getByText(/stored in this browser per security, without account or book scope/)).toBeInTheDocument();
    expect(screen.getByText(/Manual valuation price: 192.00 USD per unit/)).toBeInTheDocument();
    expect(screen.getByText("Estimated unrealised P/L")).toBeInTheDocument();
  });

  it("compares offsetting open lots, inspects the short entry and restores the saved worksheet", async () => {
    const user = userEvent.setup();
    window.localStorage.setItem(lotsKey, JSON.stringify([{ ...lots[0], quantity: 10, price: 100, fees: 2 }]));
    window.localStorage.setItem("meridian.security.overrides.AAPL", JSON.stringify({ marketPrice: "110" }));
    const view = render(<LotsTrackerPanel securityId="AAPL" currency="USD" />);
    await user.type(screen.getByLabelText("Quantity"), "-10");
    await user.type(screen.getByLabelText("Price"), "120");
    await user.type(screen.getByLabelText("Fees"), "3");
    await user.click(screen.getByRole("button", { name: "Add lot" }));

    const long = within(screen.getByRole("region", { name: "Long lots" }));
    const short = within(screen.getByRole("region", { name: "Short lots" }));
    expect(long.getByText("1,002.00 USD")).toBeVisible();
    expect(long.getByText("100.20 USD")).toBeVisible();
    expect(long.getByText("98.00 USD")).toBeVisible();
    expect(short.getByText("1,197.00 USD")).toBeVisible();
    expect(short.getByText("119.70 USD")).toBeVisible();
    expect(short.getByText("97.00 USD")).toBeVisible();
    expect(screen.getByText("Net worksheet units")).toHaveTextContent("0");

    const filter = screen.getByRole("combobox", { name: "Show lots" });
    await user.selectOptions(filter, "short");
    expect(screen.queryByRole("row", { name: /Inspect AAPL lot from 2026-04-01/ })).toBeNull();
    expect(screen.getByText("Net proceeds")).toBeVisible();
    await user.selectOptions(filter, "all");
    expect(screen.getByRole("row", { name: "Inspect AAPL lot from 2026-04-01" })).toBeVisible();

    view.rerender(<LotsTrackerPanel securityId="OTHER" currency="EUR" />);
    expect(screen.queryByRole("region", { name: "Short lots" })).toBeNull();
    expect(window.localStorage.getItem("meridian.security.lots.OTHER")).toBeNull();
    view.rerender(<LotsTrackerPanel securityId="AAPL" currency="USD" />);
    expect(within(screen.getByRole("region", { name: "Short lots" })).getByText("97.00 USD")).toBeVisible();
    expect(JSON.parse(window.localStorage.getItem(lotsKey) ?? "[]")).toHaveLength(2);
  });

  it("requires confirmation before removing a cost-basis lot", async () => {
    const user = userEvent.setup();
    render(<LotsTrackerPanel securityId="AAPL" currency="USD" />);

    await user.click(screen.getByRole("button", { name: "Remove AAPL lot from 2026-04-01" }));

    expect(screen.getByRole("button", {
      name: "Confirm remove AAPL lot from 2026-04-01. This deletes the local cost-basis lot."
    })).toBeInTheDocument();
    expect(screen.getByRole("row", { name: /Remove confirmation pending/i })).toBeInTheDocument();
    expect(JSON.parse(window.localStorage.getItem(lotsKey) ?? "[]")).toHaveLength(1);

    await user.click(screen.getByRole("button", {
      name: "Confirm remove AAPL lot from 2026-04-01. This deletes the local cost-basis lot."
    }));

    await waitFor(() => expect(screen.getByText("No lots recorded yet. Add a lot above to start tracking cost basis.")).toBeInTheDocument());
    expect(JSON.parse(window.localStorage.getItem(lotsKey) ?? "[]")).toEqual([]);
  });
});

describe("SecurityDetailsPanel", () => {
  it("validates persisted local overrides before using them", () => {
    expect(parseStoredOverrides({
      marketPrice: "101.25",
      empty: 42,
      note: "operator note"
    })).toEqual({ marketPrice: "101.25", note: "operator note" });

    expect(parseStoredOverrides(["bad"])).toEqual({});
  });

  beforeEach(() => {
    window.localStorage.clear();
  });

  it("renders sync status and disables override commands from the view model while loading", async () => {
    const overridesService: OperatorOverridesService = {
      get: vi.fn<OperatorOverridesService["get"]>(() => new Promise<OperatorOverridesDto>(() => undefined)),
      patch: vi.fn<OperatorOverridesService["patch"]>()
    };

    render(
      <SecurityDetailsPanel
        entry={securityEntry}
        identity={securityIdentity}
        tradingParameters={null}
        overridesService={overridesService}
      />
    );

    expect(await screen.findByLabelText("Security override sync status: Loading from server")).toHaveTextContent("Loading from server");
    const editIdentifier = screen.getByRole("button", { name: "Edit Identifier" });
    expect(editIdentifier).toBeDisabled();
    expect(editIdentifier).toHaveAttribute("title", "Security overrides are still loading from the server.");
  });

  it("renders editor helper semantics from the view model when editing an override", async () => {
    const overridesService: OperatorOverridesService = {
      get: vi.fn<OperatorOverridesService["get"]>().mockResolvedValue(operatorOverrides),
      patch: vi.fn<OperatorOverridesService["patch"]>().mockResolvedValue(operatorOverrides)
    };
    const user = userEvent.setup();

    render(
      <SecurityDetailsPanel
        entry={securityEntry}
        identity={securityIdentity}
        tradingParameters={null}
        overridesService={overridesService}
      />
    );

    await screen.findByText("Synced");
    await user.click(screen.getByRole("button", { name: "Edit Issuer" }));

    const issuerEditor = screen.getByLabelText("Issuer override value");
    expect(issuerEditor).toHaveAttribute("id", "security-detail-sec-1-issuer-editor");
    expect(issuerEditor).toHaveAttribute(
      "aria-describedby",
      "security-detail-sec-1-issuer-editor-help security-detail-sec-1-issuer-editor-disabled-reason"
    );
    expect(screen.getByText("Enter a value to override the server field, or leave it blank to clear the override.")).toHaveAttribute(
      "id",
      "security-detail-sec-1-issuer-editor-help"
    );
    expect(screen.getByRole("button", { name: "Save Issuer" })).toBeEnabled();
  });

  it("compares the source, override and effective value and restores the source when cleared", async () => {
    const overridesService: OperatorOverridesService = {
      get: vi.fn<OperatorOverridesService["get"]>().mockResolvedValue({
        ...operatorOverrides,
        values: { ticker: "APPLE" }
      }),
      patch: vi.fn<OperatorOverridesService["patch"]>().mockResolvedValue({ ...operatorOverrides, values: {} })
    };
    const user = userEvent.setup();
    render(
      <SecurityDetailsPanel entry={securityEntry} identity={securityIdentity} tradingParameters={null} overridesService={overridesService} />
    );
    await screen.findByText("Synced");
    const inspect = screen.getByRole("button", { name: "Inspect source and override for Ticker" });
    inspect.focus();
    await user.keyboard("{Enter}");

    const inspection = screen.getByRole("region", { name: "Ticker value inspection" });
    expect(inspect).toHaveAttribute("aria-expanded", "true");
    expect(inspect).toHaveAttribute("aria-controls", inspection.id);
    expect(within(inspection).getByText("Loaded source value").nextElementSibling).toHaveTextContent("AAPL");
    expect(within(inspection).getByText("Operator override").nextElementSibling).toHaveTextContent("APPLE");
    expect(within(inspection).getByText("Effective value in this panel").nextElementSibling).toHaveTextContent("APPLE");
    expect(within(inspection).getByText(/Latest override-set edit/)).toHaveTextContent("ops @ 2026-05-19T09:00:00Z");
    expect(within(inspection).getByText(/Governed Passport terms use the separate draft and approval workflow/)).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Clear override for Ticker" }));
    await waitFor(() => expect(overridesService.patch).toHaveBeenCalledWith("sec-1", { removeKeys: ["ticker"] }));
    expect(within(inspection).getByText("Operator override").nextElementSibling).toHaveTextContent("No override");
    expect(within(inspection).getByText("Effective value in this panel").nextElementSibling).toHaveTextContent("AAPL");
    await user.click(inspect);
    expect(screen.queryByRole("region", { name: "Ticker value inspection" })).not.toBeInTheDocument();
  });

  it("clears inspection and prior edit attribution when switching to an offline security", async () => {
    const overridesService: OperatorOverridesService = {
      get: vi.fn<OperatorOverridesService["get"]>()
        .mockResolvedValueOnce(operatorOverrides)
        .mockRejectedValueOnce(new Error("Unavailable")),
      patch: vi.fn<OperatorOverridesService["patch"]>()
    };
    const user = userEvent.setup();
    const { rerender } = render(
      <SecurityDetailsPanel entry={securityEntry} identity={securityIdentity} tradingParameters={null} overridesService={overridesService} />
    );
    await screen.findByText("Synced");
    await user.click(screen.getByRole("button", { name: "Inspect source and override for Issuer" }));
    expect(screen.getByRole("region", { name: "Issuer value inspection" })).toBeInTheDocument();

    rerender(
      <SecurityDetailsPanel entry={{ ...securityEntry, securityId: "sec-2" }} identity={null} tradingParameters={null} overridesService={overridesService} />
    );
    await screen.findByText("Offline (local only)");
    expect(screen.queryByRole("region", { name: "Issuer value inspection" })).not.toBeInTheDocument();
    expect(screen.queryByText(/last edit by ops/)).not.toBeInTheDocument();
  });
});

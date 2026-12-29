import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as familyOfficeApi from "@/lib/api/family-office.api";
import { FamilyOfficeScreen } from "@/screens/family-office-screen";
import { FAMILY_OFFICE_DEMO_ENTITY_STRUCTURE } from "@/screens/family-office-screen.view-model";
import { renderWithRouter } from "@/test/render";
import { buildFamilyOfficeOverviewFixture } from "@/screens/family-office-screen.mapper.test-fixture";

vi.mock("@/lib/api/family-office.api", () => ({
  getFamilyOfficeOverview: vi.fn()
}));

const getFamilyOfficeOverview = vi.mocked(familyOfficeApi.getFamilyOfficeOverview);

afterEach(() => {
  vi.resetAllMocks();
});

describe("FamilyOfficeScreen", () => {
  it("retains family scope when applying and clearing the ownership-only historical date", async () => {
    const user = userEvent.setup();
    const current = buildFamilyOfficeOverviewFixture();
    const historical = buildFamilyOfficeOverviewFixture({
      ownershipGraph: { ...current.ownershipGraph, asOfDate: "2026-01-31" }
    });
    getFamilyOfficeOverview.mockResolvedValueOnce(current).mockResolvedValueOnce(historical).mockResolvedValueOnce(current);
    renderWithRouter(<FamilyOfficeScreen />, { initialEntries: [`/portfolio/family-office?familyOfficeId=${current.familyOfficeId}&pcGroup=strategy`] });
    await screen.findByLabelText("Family office summary panels");
    fireEvent.change(screen.getByLabelText("Ownership structure on"), { target: { value: "2026-01-31" } });
    await user.click(screen.getByRole("button", { name: "Apply structure date" }));
    await screen.findByText(/Ownership structure as of 2026-01-31/);
    expect(getFamilyOfficeOverview.mock.calls[1][1]).toBe(current.familyOfficeId);
    expect(getFamilyOfficeOverview.mock.calls[1][2]).toBe("2026-01-31");
    expect(screen.getByLabelText("Family office data confidence")).toHaveTextContent(current.asOfDate);
    expect(screen.queryByText(/Current snapshot only/)).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Current structure" }));
    await waitFor(() => expect(getFamilyOfficeOverview).toHaveBeenCalledTimes(3));
    expect(getFamilyOfficeOverview.mock.calls[2][1]).toBe(current.familyOfficeId);
    expect(getFamilyOfficeOverview.mock.calls[2][2]).toBeUndefined();
  });

  it("renders an honest not-connected state when no structure is supplied", () => {
    renderWithRouter(<FamilyOfficeScreen entityStructure={null} />, { initialEntries: ["/portfolio/family-office"] });

    expect(screen.getByRole("heading", { name: "Family Office Portfolio" })).toBeInTheDocument();
    expect(screen.getByText("Family office data is not connected")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Set up family entities" })).toHaveAttribute("href", "/accounting/entity-setup");
    expect(screen.getByLabelText("Family office data confidence")).toHaveTextContent("Entity setup required");
    expect(screen.getAllByText("Set up family entities and connect portfolio, accounting, and private-asset sources to begin consolidated review.")).toHaveLength(1);
    expect(screen.queryByLabelText("Family office summary panels")).not.toBeInTheDocument();
    expect(getFamilyOfficeOverview).not.toHaveBeenCalled();
  });

  it("loads the consolidated household from the family-office overview endpoint", async () => {
    getFamilyOfficeOverview.mockResolvedValue(buildFamilyOfficeOverviewFixture());

    renderWithRouter(<FamilyOfficeScreen />, { initialEntries: ["/portfolio/family-office"] });

    expect(screen.getByText("Loading family office data")).toBeInTheDocument();

    await waitFor(() => expect(screen.getByLabelText("Family office summary panels")).toBeInTheDocument());
    expect(screen.getByLabelText("Family office data confidence")).toHaveTextContent("Ridgeline Family Office");
    expect(getFamilyOfficeOverview).toHaveBeenCalledTimes(1);
  });

  it("separates a failed read from an unconfigured family office and offers a retry", async () => {
    getFamilyOfficeOverview.mockRejectedValueOnce(new Error("host unreachable"));
    getFamilyOfficeOverview.mockResolvedValueOnce(buildFamilyOfficeOverviewFixture());
    const user = userEvent.setup();

    renderWithRouter(<FamilyOfficeScreen />, { initialEntries: ["/portfolio/family-office"] });

    await waitFor(() => expect(screen.getByText("Family office data could not be loaded")).toBeInTheDocument());
    expect(screen.queryByText("Family office data is not connected")).not.toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Retry loading family office data" }));

    await waitFor(() => expect(screen.getByLabelText("Family office summary panels")).toBeInTheDocument());
    expect(getFamilyOfficeOverview).toHaveBeenCalledTimes(2);
  });

  it("renders family-office panels and accessible ownership graph controls", async () => {
    const user = userEvent.setup();
    renderWithRouter(<FamilyOfficeScreen entityStructure={FAMILY_OFFICE_DEMO_ENTITY_STRUCTURE} />, { initialEntries: ["/portfolio/family-office"] });

    expect(screen.getByRole("heading", { name: "Family Office Portfolio" })).toBeInTheDocument();
    expect(screen.getByLabelText("Family office data confidence")).toHaveTextContent("Meridian Family HoldCo");
    expect(screen.getByLabelText("Family office summary panels")).toBeInTheDocument();
    expect(screen.getAllByText("$128.4M").length).toBeGreaterThan(0);

    const graph = screen.getByRole("group", { name: "Family office ownership graph" });
    expect(within(graph).getByRole("button", { name: "Inspect ownership node Meridian Family HoldCo" })).toHaveAttribute("aria-pressed", "true");

    within(graph).getByRole("button", { name: "Inspect ownership node Meridian Family HoldCo" }).focus();
    await user.keyboard("{ArrowDown}");
    expect(within(graph).getByRole("button", { name: "Inspect ownership node Alpha Family Trust" })).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByRole("region", { name: "Selected ownership detail" })).toHaveTextContent("Alpha Family Trust");
  });

  it("switches to the dense table fallback with selectable rows", async () => {
    const user = userEvent.setup();
    renderWithRouter(<FamilyOfficeScreen entityStructure={FAMILY_OFFICE_DEMO_ENTITY_STRUCTURE} />, { initialEntries: ["/portfolio/family-office"] });

    await user.click(screen.getByRole("button", { name: "Show ownership table fallback" }));

    const table = screen.getByRole("table", { name: "Family office ownership relationship table" });
    expect(table).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Beta Holdings LLC" }));
    expect(screen.getByRole("region", { name: "Selected ownership detail" })).toHaveTextContent("Beta Holdings LLC");
  });

  it("requires an explicit choice between clients and aborts old-scope reads", async () => {
    const user = userEvent.setup();
    const fixture = buildFamilyOfficeOverviewFixture();
    const choices = [{ clientId: fixture.familyOfficeId, displayName: "First family" }, { clientId: "44444444-4444-4444-4444-444444444444", displayName: "Second family" }];
    getFamilyOfficeOverview.mockResolvedValueOnce({ ...fixture, entities: [], availableClients: choices })
      .mockResolvedValueOnce({ ...fixture, availableClients: choices })
      .mockRejectedValueOnce(new Error("selected scope unavailable"));
    renderWithRouter(<FamilyOfficeScreen />, { initialEntries: ["/portfolio/family-office"] });
    expect(await screen.findByText("Choose an authorized client to read its current ownership and balances.")).toBeInTheDocument();
    await user.selectOptions(screen.getByRole("combobox", { name: "Family office" }), fixture.familyOfficeId);
    expect(await screen.findByRole("button", { name: "Inspect ownership node Ridgeline Family Trust" })).toBeInTheDocument();
    const oldSignal = getFamilyOfficeOverview.mock.calls[1][0]?.signal;
    const picker = screen.getByRole("combobox", { name: "Family office" });
    const toggle = screen.getByRole("button", { name: "Show ownership table fallback" });
    act(() => {
      fireEvent.change(picker, { target: { value: choices[1].clientId } });
      fireEvent.click(toggle);
    });
    expect(await screen.findByText("Family office data could not be loaded")).toBeInTheDocument();
    expect(oldSignal?.aborted).toBe(true);
    expect(screen.queryByRole("button", { name: "Inspect ownership node Ridgeline Family Trust" })).not.toBeInTheDocument();
    expect(getFamilyOfficeOverview.mock.calls.at(-1)![1]).toBe(choices[1].clientId);
  });

it("lists every account with its inclusion state and next step", async () => {
  getFamilyOfficeOverview.mockResolvedValue(buildFamilyOfficeOverviewFixture());
  renderWithRouter(<FamilyOfficeScreen />, { initialEntries: ["/portfolio/family-office"] });
  const table = await screen.findByRole("table", { name: "Household account coverage" });
  const section = screen.getByRole("region", { name: "Account coverage" });
  expect(section).toHaveTextContent("2 of 3 accounts included in the total (1 out of date).");
  expect(within(table).getByText("Included, out of date")).toBeInTheDocument();
  const unlinked = within(table).getByText("account-unlinked custody").closest("tr")!;
  expect(unlinked).toHaveTextContent("Not linked to a client");
  expect(unlinked).toHaveTextContent("Unassigned action.");
  expect(unlinked).toHaveTextContent("No owner recorded");
});

it("lists holdings, their account and any value the positions do not explain", async () => {
  const overview = buildFamilyOfficeOverviewFixture();
  const [base] = overview.publicAssets;
  overview.publicAssets = [
    { ...base, assetId: "h1", accountId: "account-trust", displayName: "Example Fund", symbol: "EXMP", quantity: 12.5, marketValue: 1_250, unrealizedGainLoss: null, percentOfNetWorth: 40 },
    { ...base, assetId: "h2", accountId: "account-trust", displayName: "Unpriced Fund", symbol: "NOPX", quantity: 3, marketValue: null, unrealizedGainLoss: null, percentOfNetWorth: null },
    { ...base, assetId: "h3", accountId: "account-trust", displayName: "Unexplained part", assetClass: "UnmatchedValue", symbol: null, quantity: 1, marketValue: -20 }
  ];
  getFamilyOfficeOverview.mockResolvedValue(overview);
  renderWithRouter(<FamilyOfficeScreen />, { initialEntries: ["/portfolio/family-office"] });
  const table = await screen.findByRole("table", { name: "Household holdings" });
  const row = (name: string) => within(table).getByText(name).closest("tr")!;
  expect(row("Example Fund")).toHaveTextContent("12.5");
  expect(row("Example Fund")).toHaveTextContent("1,250.00 USD");
  expect(row("Unpriced Fund")).toHaveTextContent("Not counted");
  expect(row("Unpriced Fund")).not.toHaveTextContent("0.00 USD");
  expect(row("Unexplained part")).toHaveTextContent("Not matched to a position");
  expect(row("Unexplained part")).toHaveTextContent("-20.00 USD");
  expect(screen.getByRole("region", { name: "Holdings" })).toHaveTextContent("the difference has its own line");
});

it("does not report complete source confidence when the host qualifies retained balances", async () => {
  const overview = buildFamilyOfficeOverviewFixture();
  overview.readiness.blockers = ["Private-capital source is unavailable; balances are excluded."];
  getFamilyOfficeOverview.mockResolvedValue(overview);
  renderWithRouter(<FamilyOfficeScreen />, { initialEntries: ["/portfolio/family-office"] });
  await screen.findByLabelText("Family office summary panels");
  expect(screen.getByLabelText("Family office data confidence")).toHaveAttribute("data-status-tone", "review");
  expect(screen.getByText("Private-capital source is unavailable; balances are excluded.")).toBeInTheDocument();
});

it("has no basic accessibility violations", async () => {
    getFamilyOfficeOverview.mockResolvedValue(buildFamilyOfficeOverviewFixture());
    const { container } = renderWithRouter(<FamilyOfficeScreen />, { initialEntries: ["/portfolio/family-office"] });

    await waitFor(() => expect(screen.getByLabelText("Family office summary panels")).toBeInTheDocument());

    const results = await axe(container);
    expect(results.violations).toHaveLength(0);
  });
});

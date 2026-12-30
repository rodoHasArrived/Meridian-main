import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { EntitySetupWizard } from "@/features/fund-structure/entity-setup-wizard";

const { validate, create } = vi.hoisted(() => ({ validate: vi.fn(), create: vi.fn() }));
vi.mock("@/lib/api", () => ({
  validateFundStructureSetupDraft: validate,
  createFundStructureSetupDraft: create
}));

const valid = { nodes: [], ownershipLinks: [], validationSummary: { isValid: true, issues: [] } };
const field = (label: string) => screen.getByLabelText(label, { exact: false });
const enter = (label: string, value: string) => fireEvent.change(field(label), { target: { value } });
const validateButton = () => screen.getByRole("button", { name: /validate draft/i });
const createButton = () => screen.getByRole("button", { name: /review and create/i });

function fillRequired() {
  for (const [label, value] of Object.entries({
    "Organization code": "ORG-A", "Organization name": "Example Group", "Base currency": "CAD",
    "Business code": "BUS-A", "Business name": "Example Advisors", "Business kind": "Hybrid",
    "Fund code": "FND-A", "Fund name": "Example Income",
    "Jurisdiction": "CA-ON", "Entity type": "Vehicle", "Legal form": "Corporation",
    "Lifecycle status": "Restructuring", "Lifecycle event": "Amendment",
    "Legal entity code": "ENT-A", "Legal entity name": "Example Holdings",
    "Vehicle code": "VEH-A", "Vehicle name": "Example Vehicle",
    "Portfolio code": "PF-A", "Portfolio name": "Income Portfolio",
    "Account code": "CASH-A", "Account name": "Income Cash", "Account type": "Custody"
  })) enter(label, value);
}

describe("EntitySetupWizard", () => {
  beforeEach(() => {
    validate.mockReset().mockResolvedValue(valid);
    create.mockReset().mockResolvedValue({
      businessLane: { name: "Example Advisors" }, investmentPortfolio: { name: "Income Portfolio" },
      graph: { nodes: [], ownershipLinks: [] }, validationSummary: valid.validationSummary
    });
  });

  it("opens with no saved-looking facts and cannot submit a blank graph", async () => {
    const user = userEvent.setup();
    render(<EntitySetupWizard />);
    expect(screen.getByRole("heading", { name: /entity setup wizard/i })).toBeInTheDocument();
    expect(screen.getByText("Not validated")).toBeInTheDocument();
    expect(screen.getByText("Organization and fund")).toBeInTheDocument();
    expect(screen.getByText("Legal entity")).toBeInTheDocument();
    expect(screen.getByText(/draft validation summary/i)).toBeInTheDocument();
    expect(screen.getByText(/resulting graph \/ ownership preview/i)).toBeInTheDocument();
    for (const control of [...screen.getAllByRole("textbox"), ...screen.getAllByRole("combobox")]) {
      expect(control).toHaveValue("");
    }
    expect(field("Vehicle name")).toBeVisible();
    expect(screen.queryByLabelText(/requested by/i)).not.toBeInTheDocument();
    expect(validateButton()).toBeDisabled();
    expect(createButton()).toBeDisabled();
    await user.click(validateButton());
    await user.click(createButton());
    expect(validate).not.toHaveBeenCalled();
    expect(create).not.toHaveBeenCalled();
  });

  it("validates only explicit entries, invalidates an edit and creates the reviewed draft once", async () => {
    const user = userEvent.setup();
    validate.mockResolvedValueOnce({
      ...valid,
      nodes: [{ nodeId: "portfolio", kind: "InvestmentPortfolio", code: "PF-A", name: "Income Portfolio" }],
      ownershipLinks: [{ parent: "Vehicle", child: "InvestmentPortfolio", relationshipType: "AllocatesTo" }]
    });
    render(<EntitySetupWizard />);
    fillRequired();
    enter("Fund code", "   ");
    expect(validateButton()).toBeDisabled();
    enter("Fund code", "FND-A");
    await user.click(validateButton());
    await waitFor(() => expect(createButton()).toBeEnabled());
    expect(screen.getByText("Investment portfolio: PF-A")).toBeVisible();
    expect(screen.getByText("Vehicle → Investment portfolio (Allocates to)")).toBeVisible();
    expect(validate.mock.calls[0][0]).toMatchObject({
      businessLane: { businessKind: "Hybrid", baseCurrency: "CAD" },
      legalEntity: { name: "Example Holdings", entityType: "Vehicle", legalForm: "Corporation",
        lifecycleStatus: "Restructuring", initialLifecycleEventKind: "Amendment",
        registrationNumber: null, beneficialOwners: [], initialLifecycleEventSummary: null },
      accountHandoff: { accountType: "Custody", accountCode: "CASH-A" }
    });
    expect(validate.mock.calls[0][0].requestedBy ?? null).toBeNull();
    enter("Registration number", "ON-2721");
    expect(createButton()).toBeDisabled();
    expect(screen.queryByText("Investment portfolio: PF-A")).not.toBeInTheDocument();
    expect(field("Legal entity name")).toHaveValue("Example Holdings");
    enter("Beneficial owner", "Example Partner");
    enter("Owner percent", "0");
    expect(validateButton()).toBeDisabled();
    enter("Control person", "No");
    await user.click(validateButton());
    await waitFor(() => expect(createButton()).toBeEnabled());
    await user.click(createButton());
    expect(await screen.findByText("Created Example Advisors and Income Portfolio.")).toBeVisible();
    expect(create).toHaveBeenCalledTimes(1);
    expect(create.mock.calls[0][0]).toEqual(validate.mock.calls[1][0]);
    expect(create.mock.calls[0][0].legalEntity).toMatchObject({
      registrationNumber: "ON-2721",
      beneficialOwners: [{ ownerName: "Example Partner", ownershipPercent: 0, isControlPerson: false }]
    });
    expect(createButton()).toBeDisabled();
    expect(field("Registration number")).toHaveValue("ON-2721");
  });

  it("keeps an absent percentage unknown and requires an owner for any ownership details", async () => {
    render(<EntitySetupWizard />);
    fillRequired();
    enter("Owner percent", "25");
    expect(validateButton()).toBeDisabled();
    enter("Beneficial owner", "Example Partner");
    enter("Control person", "Yes");
    for (const invalid of ["25oops", "-1", "101", "1,5", "100.000000000000001", "24.999999999999999", "0.00000000000000000000000000001"]) {
      enter("Owner percent", invalid);
      expect(validateButton()).toBeDisabled();
    }
    enter("Owner percent", ".500");
    expect(validateButton()).toBeEnabled();
    enter("Owner percent", "");
    fireEvent.click(validateButton());
    await waitFor(() => expect(createButton()).toBeEnabled());
    expect(validate.mock.calls[0][0].legalEntity.beneficialOwners).toEqual([
      { ownerName: "Example Partner", ownershipPercent: null, isControlPerson: true }
    ]);
    expect(create).not.toHaveBeenCalled();
  });

  it("keeps entered values after a failed validation and refuses creation", async () => {
    validate.mockRejectedValueOnce(new Error("Unavailable"));
    render(<EntitySetupWizard />);
    fillRequired();
    fireEvent.click(validateButton());
    expect(await screen.findByText(/Validation could not be completed/i)).toBeVisible();
    expect(createButton()).toBeDisabled();
    expect(field("Fund name")).toHaveValue("Example Income");
    expect(create).not.toHaveBeenCalled();
  });

  it("never calls a draft valid while the workflow reports a blocker", async () => {
    validate.mockResolvedValueOnce({ ...valid, validationSummary: {
      isValid: true, issues: [{ isBlocking: true, message: "Check the fund name", fieldPath: "clientOrFund.name", code: "duplicate" }]
    } });
    render(<EntitySetupWizard />);
    fillRequired();
    fireEvent.click(validateButton());
    expect(await screen.findByText("Check the fund name")).toBeVisible();
    expect(screen.queryByText(/draft is valid/i)).not.toBeInTheDocument();
    expect(createButton()).toBeDisabled();
  });

  it("preserves the draft and requires another check after an uncertain creation", async () => {
    create.mockRejectedValueOnce(new Error("Lost response"));
    render(<EntitySetupWizard />);
    fillRequired();
    fireEvent.click(validateButton());
    await waitFor(() => expect(createButton()).toBeEnabled());
    fireEvent.click(createButton());
    expect(await screen.findByText(/check existing records/i)).toBeVisible();
    expect(field("Fund name")).toHaveValue("Example Income");
    expect(createButton()).toBeDisabled();
    expect(validateButton()).toBeEnabled();
    expect(create).toHaveBeenCalledTimes(1);
  });
});

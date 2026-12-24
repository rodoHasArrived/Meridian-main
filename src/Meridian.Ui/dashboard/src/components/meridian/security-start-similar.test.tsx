import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import type { SecurityAssetClassDefinition, SecurityAssetTermFieldDefinition } from "@/lib/api/security-master-schema.api";
import { instrumentTermField, instrumentTermsFixture } from "@/test/security-instrument-terms-fixtures";
import { SecurityCreateDraftPanel } from "./security-create-draft";
import { creatableAssetClasses, createDraftFormFromSimilar, placeRefusal } from "./security-create-draft.view-model";
import { SecurityStartSimilar } from "./security-start-similar";

function term(key: string, label: string, overrides: Partial<SecurityAssetTermFieldDefinition> = {}): SecurityAssetTermFieldDefinition {
  return {
    key, fieldPath: `assetSpecificTerms.${key}`, label, type: "String", editor: "Text", group: "Core terms", order: 0,
    required: false, scalarEditable: true, choices: [], aliases: [], ...overrides
  };
}

const bond: SecurityAssetClassDefinition = {
  assetClass: "Bond", termsVersion: 5, lotUnit: "FaceValue", cashFlowBehavior: "ContractualSchedule", supportsSchemaDrivenCreate: true,
  fields: [
    term("maturity", "Maturity", { editor: "Date", required: true, order: 1 }),
    term("issueDate", "Issue date", { editor: "Date", order: 2 }),
    term("couponRate", "Coupon rate", { editor: "Decimal", order: 3 }),
    term("issuerName", "Issuer name", { order: 4 }),
    term("callSchedule", "Call schedule", { type: "Array", editor: "Json", scalarEditable: false, order: 5 })
  ]
};
const swap: SecurityAssetClassDefinition = {
  ...bond, assetClass: "Swap", fields: [term("legs", "Legs", { type: "Array", editor: "Json", required: true, scalarEditable: false })]
};
const custom: SecurityAssetClassDefinition = { ...bond, assetClass: "CustomAsset", supportsSchemaDrivenCreate: false, fields: [] };

const field = (key: string, valueText: string, children: ReturnType<typeof instrumentTermField>[] = []) =>
  instrumentTermField({ path: `/assetSpecificTerms/${key}`, key, valueText, children });
const source = instrumentTermsFixture({
  fields: [
    field("maturity", "2031-06-15"), field("issueDate", "2021-06-15"), field("couponRate", "4.12500000000000000001"),
    field("issuerName", "Acme Corp"), field("callSchedule", "", [field("callDate", "2028-06-15")])
  ]
});

describe("what the create picker offers", () => {
  it("offers only classes the served schema supports and whose required terms the form can enter", () => {
    expect(creatableAssetClasses([bond, swap, custom])).toEqual(["Bond"]);
  });

  it("lists the served classes and stops a class the form cannot finish", async () => {
    render(
      <SecurityCreateDraftPanel
        initial={createDraftFormFromSimilar(source, "Acme 2031", { ...bond, assetClass: "Swap" }, "2026-12-24")}
        loadClasses={() => Promise.resolve([bond, swap, custom])}
        loadSchema={() => Promise.resolve(swap)}
        propose={vi.fn()}
      />
    );
    expect(await screen.findByText(/Swap needs terms this form cannot enter/)).toBeInTheDocument();
    expect(screen.getAllByRole("option").map((option) => option.textContent)).toEqual(["Swap", "Bond"]);
    expect(screen.getByRole("button", { name: "Review" })).toBeDisabled();
  });
});

describe("start from a similar security", () => {
  it("copies terms as recorded, leaves dates and identity blank, and names what it did not copy", () => {
    const form = createDraftFormFromSimilar(source, "Acme 2031", bond, "2026-12-24");

    expect(form.terms).toEqual({ couponRate: "4.12500000000000000001", issuerName: "Acme Corp" });
    expect(form.displayName).toBe("");
    expect(form.identifiers).toEqual([{ kind: "Isin", value: "" }]);
    expect(form.copied).toEqual(["currency", "term:couponRate", "term:issuerName"]);
    expect(form.notCopied).toEqual(["Maturity", "Issue date", "Call schedule"]);
    expect(form.justification).toBe("Started from Acme 2031, version 7.");
  });

  it("marks a copied field until it is edited", async () => {
    const loadSchema = vi.fn().mockResolvedValue(bond);
    render(<SecurityStartSimilar securityId="sec-bond" name="Acme 2031" loadTerms={() => Promise.resolve(source)} loadSchema={loadSchema} />);
    fireEvent.click(screen.getByRole("button", { name: "Start a similar security" }));

    const coupon = await screen.findByLabelText("Coupon rate");
    expect(screen.getByRole("note", { name: "Copied terms" })).toHaveTextContent("Not copied: Maturity, Issue date, Call schedule.");
    expect(screen.getAllByText("Copied")).toHaveLength(3);
    fireEvent.change(coupon, { target: { value: "4.5" } });
    expect(screen.getAllByText("Copied")).toHaveLength(2);
    // Once to check the class, once for the form; typing never reads the schema again.
    expect(loadSchema).toHaveBeenCalledTimes(2);
  });

  it("explains a class it cannot start", async () => {
    render(<SecurityStartSimilar securityId="sec-swap" name="Pay fixed" loadTerms={() => Promise.resolve(source)} loadSchema={() => Promise.resolve(swap)} />);
    fireEvent.click(screen.getByRole("button", { name: "Start a similar security" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Swap needs legs, which this form cannot enter.");
  });
});

describe("a refused creation", () => {
  const issue = { severity: "Error", code: "bond_coupon_invalid", title: "Create refused", message: "Bond coupon rate must be zero or greater.", affectedFields: ["assetSpecificTerms.couponRate"], suggestedAction: "Correct the named value and try again." };

  it("places each issue on its field and keeps the rest", () => {
    const other = { ...issue, code: "SM_CREATE_ALREADY_STAGED", affectedFields: ["securityId"] };
    const placed = placeRefusal([issue, other, { ...issue, affectedFields: ["identifiers", "identifiers.Isin"] }], bond);
    expect(Object.keys(placed.byField)).toEqual(["term:couponRate", "identifiers"]);
    expect(placed.byField.identifiers).toHaveLength(1);
    expect(placed.general).toEqual([other]);
  });

  it("returns to the form with the reason on the field, and clears it once the field changes", async () => {
    const propose = vi.fn().mockRejectedValue(new ApiError({
      path: "/api/security-master/workbench/create", status: 422, detail: "Security creation refused.",
      responseBody: JSON.stringify({ error: "unprocessable", message: "Security creation refused.", issues: [issue] })
    }));
    const form = createDraftFormFromSimilar(source, "Acme 2031", bond, "2026-12-24");
    render(
      <SecurityCreateDraftPanel
        initial={{ ...form, displayName: "Acme 2036", identifiers: [{ kind: "Isin", value: "US0000000001" }], terms: { ...form.terms, maturity: "2036-06-15" } }}
        loadClasses={() => Promise.resolve([bond])}
        loadSchema={() => Promise.resolve(bond)}
        propose={propose}
      />
    );
    await screen.findByLabelText("Coupon rate");
    fireEvent.click(screen.getByRole("button", { name: "Review" }));
    fireEvent.click(screen.getByRole("button", { name: "Stage creation draft" }));

    await waitFor(() => expect(screen.getByLabelText("Coupon rate").closest("label")).toHaveTextContent("must be zero or greater. Correct the named value"));
    fireEvent.change(screen.getByLabelText("Coupon rate"), { target: { value: "4.25" } });
    expect(screen.queryByText(/must be zero or greater/)).not.toBeInTheDocument();
  });
});

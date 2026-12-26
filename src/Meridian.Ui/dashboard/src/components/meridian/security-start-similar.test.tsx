import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import type { SecurityAssetClassDefinition, SecurityAssetTermFieldDefinition } from "@/lib/api/security-master-schema.api";
import { proposeSecurityCreation } from "@/lib/api/security-master-workbench.api";
import parityFixture from "@/test/fixtures/security-asset-term-form-parity.json";
import { instrumentTermField, instrumentTermsFixture } from "@/test/security-instrument-terms-fixtures";
import { SecurityCreateDraftPanel } from "./security-create-draft";
import { buildAssetTerms, buildCreateDraftRequest, creatableAssetClasses, createDraftFormFromSimilar, placeRefusal } from "./security-create-draft.view-model";
import { buildEconomicSummary } from "./security-economic-summary";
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
  instrumentTermField({ path: `/assetSpecificTerms/${key}`, key, valueText, children, unit: null, unitStatus: "Unspecified", unitPath: null });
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

  it("names every recorded term it left out, whatever its state", () => {
    const form = createDraftFormFromSimilar(instrumentTermsFixture({
      fields: [
        field("issuer", "Acme Corp"),
        { ...field("couponRate", "many"), state: "Invalid" },
        { ...field("seniority", "Senior"), state: "Ambiguous" },
        { ...field("vendorFlag", "false"), label: "Vendor flag", isDeclared: false },
        { ...field("schemaVersion", "2"), group: "Envelope" },
        { ...field("maturity", ""), valueText: null, state: "Missing" },
        instrumentTermField({ path: "/commonTerms/displayName", key: "displayName", valueText: "Acme 2031" }),
        instrumentTermField({ path: "/commonTerms/currency", key: "currency", valueText: "USD" }),
        instrumentTermField({ path: "/commonTerms/lotSize", key: "lotSize", label: "lotSize", valueText: "1000", isDeclared: false }),
        instrumentTermField({ path: "/commonTerms/exchange", key: "exchange", label: "exchange", valueText: null, state: "Null", isDeclared: false })
      ]
    }), "Acme 2031", { ...bond, fields: [...bond.fields.map((item) => (item.key === "issuerName" ? { ...item, aliases: ["issuer"] } : item)), term("seniority", "Seniority", { order: 6 })] }, "2026-12-24");

    expect(form.terms).toEqual({ issuerName: "Acme Corp" });
    expect(form.notCopied).toEqual(["Coupon rate (recorded value not recognized)", "Seniority (recorded value not recognized)", "Vendor flag", "Lot size"]);
  });

  it.each([
    ["a profile", instrumentTermsFixture({ schema: { ...source.schema, profileId: "house-fund" } })],
    ["terms this version cannot read", instrumentTermsFixture({ status: "Unsupported" })]
  ])("refuses to start from %s", async (_, terms) => {
    render(<SecurityStartSimilar securityId="sec-1" name="House fund" loadTerms={() => Promise.resolve(terms)} loadSchema={() => Promise.resolve(bond)} />);
    fireEvent.click(screen.getByRole("button", { name: "Start a similar security" }));
    expect(await screen.findByRole("alert")).toHaveTextContent(/House fund/);
    expect(screen.queryByLabelText("New security creation draft")).not.toBeInTheDocument();
  });

  it("leaves terms of one contract, holding or deal blank in every served class", () => {
    const blank = new Set(["contractMonth", "optChainId", "poolId", "costBasis", "latestValuation", "appraisalValue", "commitment", "fundedAmount", "unfundedAmount", "committedAmount",
      "addressOrMarket", "ownershipPercent", "debtStack", "round", "tranche", "attachmentPoint", "detachmentPoint", "weightedAverageCoupon", "factorSchedule",
      "isRollTarget", "collateral"]);
    const seen = new Set<string>();
    for (const definition of parityFixture.assetClasses as unknown as SecurityAssetClassDefinition[]) {
      const form = createDraftFormFromSimilar(instrumentTermsFixture({
        assetClass: definition.assetClass, fields: definition.fields.filter((item) => item.scalarEditable).map((item) => field(item.key, "1"))
      }), "Source", definition, "2026-12-24");
      for (const item of definition.fields.filter((candidate) => candidate.editor === "Date" || blank.has(candidate.key))) {
        seen.add(item.key);
        expect(form.terms, `${definition.assetClass}.${item.key}`).not.toHaveProperty(item.key);
        expect(form.notCopied, `${definition.assetClass}.${item.key}`).toContain(item.label);
      }
    }
    expect([...blank].filter((key) => !seen.has(key))).toEqual([]);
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

describe("a copied rate keeps its unit and its digits", () => {
  const withConventions: SecurityAssetClassDefinition = {
    ...bond,
    fields: [
      ...bond.fields,
      term("paymentFrequency", "Payment frequency", { editor: "Convention", choices: ["Semiannual"], order: 6 }),
      term("scheduleConventions", "Schedule conventions", { type: "Object", editor: "Json", scalarEditable: false, order: 7 })
    ]
  };
  const fraction = instrumentTermsFixture({
    fields: [
      { ...field("couponRate", "0.045"), unit: "Fraction", unitStatus: "Explicit", unitPath: "/assetSpecificTerms/scheduleConventions/couponRateUnit" },
      field("paymentFrequency", "Semiannual"),
      field("scheduleConventions", "", [field("couponRateUnit", "Fraction"), field("rollConvention", "Eom")])
    ]
  });

  it("copies the unit, shows it beside the rate and stages it", async () => {
    const propose = vi.fn().mockResolvedValue({ revisionId: "rev-1", securityId: "sec-2" });
    render(
      <SecurityCreateDraftPanel
        initial={{ ...createDraftFormFromSimilar(fraction, "Acme 2031", withConventions, "2026-12-24"), displayName: "Acme 2036", identifiers: [{ kind: "Isin", value: "US0000000001" }] }}
        loadClasses={() => Promise.resolve([withConventions])} loadSchema={() => Promise.resolve(withConventions)} propose={propose}
      />
    );
    expect(screen.getByRole("note", { name: "Copied terms" })).toHaveTextContent("Schedule conventions (only the coupon rate unit was copied)");
    const unit = await screen.findByLabelText("Coupon rate unit");
    expect(unit).toHaveValue("Fraction");
    expect(unit.closest("label")).toHaveTextContent("Copied");

    fireEvent.change(screen.getByLabelText("Maturity"), { target: { value: "2036-06-15" } });
    // The server reads a declared unit only with the dates that anchor the schedule.
    expect(screen.getByRole("list", { name: "Before review" })).toHaveTextContent("Issue date is required with a coupon rate unit.");
    fireEvent.change(screen.getByLabelText("Issue date"), { target: { value: "2026-06-15" } });
    fireEvent.click(screen.getByRole("button", { name: "Review" }));
    expect(screen.getByTestId("economic-summary")).toHaveTextContent("4.5%");
    fireEvent.click(screen.getByRole("button", { name: "Stage creation draft" }));

    await waitFor(() => expect(propose).toHaveBeenCalled());
    expect(propose.mock.calls[0][0].security.assetSpecificTerms).toEqual({
      couponRate: 0.045, paymentFrequency: "Semiannual", maturity: "2036-06-15", issueDate: "2026-06-15", scheduleConventions: { couponRateUnit: "Fraction" }
    });
  });

  it("uses the class's own rate unit term when it has one, and names a unit it cannot carry", () => {
    const flat = createDraftFormFromSimilar(fraction, "CD", { ...withConventions, fields: [...withConventions.fields, term("rateUnit", "Rate unit", { editor: "Choice", choices: ["Fraction", "Percent"] })] }, "2026-12-24");
    expect(flat.terms).toMatchObject({ couponRate: "0.045", rateUnit: "Fraction" });
    expect(flat.copied).toContain("term:rateUnit");

    const none = createDraftFormFromSimilar(fraction, "Acme", bond, "2026-12-24");
    expect(none.notCopied).toContain("Coupon rate unit (recorded as Fraction)");
  });

  it("sends a number with more digits than JavaScript keeps exactly as it is shown", async () => {
    const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify({ revisionId: "rev-1", securityId: "sec-2" }), { status: 200, headers: { "Content-Type": "application/json" } }));
    vi.stubGlobal("fetch", fetchMock);
    try {
      const form = createDraftFormFromSimilar(source, "Acme 2031", bond, "2026-12-24");
      const summary = buildEconomicSummary("Bond", {}, buildAssetTerms(form, bond));
      expect(summary.sentence).toContain("4.12500000000000000001");
      await proposeSecurityCreation(buildCreateDraftRequest(form, bond));
      expect(fetchMock.mock.calls[0][1].body).toContain('"couponRate":4.12500000000000000001');
      expect(JSON.parse(fetchMock.mock.calls[0][1].body).security.assetSpecificTerms.issuerName).toBe("Acme Corp");
    } finally {
      vi.unstubAllGlobals();
    }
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

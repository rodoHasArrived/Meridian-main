import { useState, type ChangeEventHandler } from "react";
import { CheckCircle2, GitBranch, LoaderCircle, Network, ShieldAlert } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { Badge } from "@/components/ui/badge";
import { formatEnumLabel } from "@/lib/display-labels";
import { equalExactDecimals } from "@/lib/exact-financial-value";
import { createFundStructureSetupDraft, validateFundStructureSetupDraft, type FundStructureSetupDraft, type FundStructureSetupPreview, type FundStructureSetupResult } from "@/lib/api";

const legalEntityTypes = ["Fund", "ManagementCompany", "GeneralPartner", "LimitedPartner", "Vehicle", "Custodian", "Broker", "Counterparty", "Other"] as const;
const legalForms = ["Unspecified", "LimitedPartnership", "GeneralPartnership", "ExemptedCompany", "LimitedLiabilityCompany", "SeriesLimitedLiabilityCompany", "SegregatedPortfolioCompany", "StatutoryTrust", "Corporation", "Trust", "Foundation", "Other"] as const;
const lifecycleStatuses = ["Draft", "Forming", "Active", "AmendmentPending", "Restructuring", "WindingDown", "Dissolved", "Merged"] as const;
const lifecycleEventKinds = ["Formation", "Amendment", "Restructure", "SpvRollup", "BeneficialOwnershipChange", "LegalFormChange", "JurisdictionChange", "NameChange", "Dissolution", "Reactivation", "Other"] as const;

const groups = [
  {
    title: "Organization and fund",
    fields: [
      { key: "organizationCode", label: "Organization code" },
      { key: "organizationName", label: "Organization name" },
      { key: "baseCurrency", label: "Base currency", hint: "Three-letter ISO code" },
      { key: "businessCode", label: "Business code" },
      { key: "businessName", label: "Business name" },
      { key: "businessKind", label: "Business kind", choices: ["FinancialAdvisor", "FundManager", "Hybrid"] },
      { key: "clientOrFundCode", label: "Fund code" },
      { key: "clientOrFundName", label: "Fund name" }
    ]
  },
  {
    title: "Legal entity",
    fields: [
      { key: "legalEntityCode", label: "Legal entity code" },
      { key: "legalEntityName", label: "Legal entity name", hint: "Registered name" },
      { key: "jurisdiction", label: "Jurisdiction", hint: "Place of registration" },
      { key: "legalEntityType", label: "Entity type", choices: legalEntityTypes },
      { key: "legalForm", label: "Legal form", choices: legalForms },
      { key: "registrationNumber", label: "Registration number", hint: "As shown on registry documents", optional: true },
      { key: "lifecycleStatus", label: "Lifecycle status", choices: lifecycleStatuses },
      { key: "lifecycleEventKind", label: "Lifecycle event", choices: lifecycleEventKinds },
      { key: "lifecycleEventSummary", label: "Lifecycle summary", optional: true },
      { key: "beneficialOwnerName", label: "Beneficial owner", optional: true },
      { key: "beneficialOwnerPercent", label: "Owner percent", hint: "0–100, leave blank if unknown", optional: true },
      { key: "controlPerson", label: "Control person", choices: ["Yes", "No"], optional: true }
    ]
  },
  {
    title: "Vehicle and portfolio",
    fields: [
      { key: "vehicleCode", label: "Vehicle code" },
      { key: "vehicleName", label: "Vehicle name" },
      { key: "portfolioCode", label: "Portfolio code" },
      { key: "portfolioName", label: "Portfolio name" }
    ]
  },
  {
    title: "Account",
    fields: [
      { key: "accountCode", label: "Account code" },
      { key: "accountDisplayName", label: "Account name" },
      { key: "accountType", label: "Account type", choices: ["Brokerage", "Custody", "Bank", "Margin", "PrimeBroker", "LedgerControl", "Other"] }
    ]
  }
] as const;

type DraftKey = (typeof groups)[number]["fields"][number]["key"];
type DraftFields = Record<DraftKey, string>;
type Field = { key: DraftKey; label: string; choices?: readonly string[]; hint?: string; optional?: boolean };
const inputFields = groups.flatMap<Field>((group) => group.fields);
const initialFields = Object.fromEntries(inputFields.map(({ key }) => [key, ""])) as DraftFields;

function draftBlocker(fields: DraftFields): string | null {
  const owner = fields.beneficialOwnerName.trim();
  const percent = fields.beneficialOwnerPercent.trim();
  if (!owner && (percent || fields.controlPerson)) return "Enter the beneficial owner or clear the ownership details.";
  if (owner && !fields.controlPerson) return "Choose whether the beneficial owner is a control person.";
  if (percent) {
    if (!/^(?:\d+|\d*\.\d+)$/.test(percent) || Number(percent) > 100) {
      return "Enter an owner percent from 0 to 100 or leave it blank if unknown.";
    }
    // The request sends a JSON number and the service stores a .NET decimal.
    const fraction = percent.split(".")[1] ?? "";
    if (!equalExactDecimals(percent.replace(/^\./, "0."), Number(percent)) || /[1-9]/.test(fraction.slice(28))) {
      return "Owner percent cannot be saved at this precision.";
    }
  }
  const missing = inputFields.find((field) => !field.optional && !fields[field.key].trim());
  if (missing) return `${missing.label} is required.`;
  if (!/^[a-z]{3}$/i.test(fields.baseCurrency.trim())) return "Enter a three-letter currency code.";
  return null;
}

export function EntitySetupWizard() {
  const [fields, setFields] = useState(initialFields);
  const [preview, setPreview] = useState<FundStructureSetupPreview | null>(null);
  const [result, setResult] = useState<FundStructureSetupResult | null>(null);
  const [status, setStatus] = useState("Validate the setup draft before review and create.");
  const [busy, setBusy] = useState(false);
  const [validated, setValidated] = useState<FundStructureSetupDraft | null>(null);
  const blocker = draftBlocker(fields);
  const blockingCount = preview?.validationSummary.issues.filter((issue) => issue.isBlocking).length ?? 0;
  const blocked = preview && (!preview.validationSummary.isValid || blockingCount > 0);
  const createDisabledReason = busy
    ? "Validation or creation is in progress."
    : result
      ? "These records have already been created."
      : blocker || !preview || !validated
        ? "Validate the current draft before creating records."
        : blocked
          ? "Resolve blocking validation issues before creating records."
          : null;

  const update = (key: DraftKey): ChangeEventHandler<HTMLInputElement | HTMLSelectElement> => (event) => {
    const value = event.target.value;
    setFields((current) => ({ ...current, [key]: value }));
    setPreview(null);
    setResult(null);
    setValidated(null);
    setStatus("Draft changed. Validate it again before creating records.");
  };

  async function validate() {
    if (blocker || busy || result) return;
    const draft = buildDraft(fields);
    setBusy(true);
    try {
      const response = await validateFundStructureSetupDraft(draft);
      setPreview(response);
      setValidated(draft);
      const { isValid, issues } = response.validationSummary;
      setStatus(isValid && !issues.some((issue) => issue.isBlocking)
        ? "Draft is valid. Review the graph preview."
        : "The draft did not pass validation. Review the setup before creating records.");
    } catch {
      setPreview(null);
      setValidated(null);
      setStatus("Validation could not be completed. No records can be created until the shared setup workflow responds.");
    } finally {
      setBusy(false);
    }
  }

  async function create() {
    if (!validated || createDisabledReason) return;

    setBusy(true);
    try {
      const response = await createFundStructureSetupDraft(validated);
      setResult(response);
      setPreview({ nodes: response.graph.nodes, ownershipLinks: [], validationSummary: response.validationSummary });
      setStatus(`Created ${response.businessLane.name} and ${response.investmentPortfolio.name}.`);
    } catch {
      setResult(null);
      setPreview(null);
      setValidated(null);
      setStatus("Creation could not be confirmed. Check existing records before validating this draft again.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <section className="space-y-4" aria-labelledby="entity-setup-title">
      <Card>
        <CardHeader>
          <div className="flex flex-wrap items-start justify-between gap-3">
            <div>
              <CardTitle id="entity-setup-title" className="flex items-center gap-2 text-base">
                <Network className="h-4 w-4" aria-hidden="true" /> Entity setup wizard
              </CardTitle>
              <CardDescription>Enter the details from your records. Review the fund structure before creating it.</CardDescription>
            </div>
            <Badge variant={!preview ? "outline" : blocked ? "warning" : "success"}>
              {!preview ? "Not validated" : blockingCount ? `${blockingCount} blocking issue(s)` : blocked ? "Validation failed" : "Validated"}
            </Badge>
          </div>
        </CardHeader>
        <CardContent className="space-y-4 p-4">
          {groups.map((group) => (
            <fieldset key={group.title} disabled={busy} className="space-y-3 rounded-sm border border-border/70 p-3">
              <legend className="px-1 text-sm font-semibold text-foreground">{group.title}</legend>
              <div className={group.fields.length === 4 ? "grid gap-3 md:grid-cols-2" : "grid gap-3 md:grid-cols-3"}>
                {group.fields.map((field: Field) => {
                  const required = !field.optional || (field.key === "controlPerson" && Boolean(fields.beneficialOwnerName.trim()));
                  const props = { value: fields[field.key], required, onChange: update(field.key), "aria-label": field.label };
                  return (
                    <label key={field.key} className="space-y-1 text-sm text-muted-foreground">
                      <span>{field.label}{!required && " (optional)"}</span>
                      {field.choices ? (
                        <Select {...props}>
                          <option value="">Choose…</option>
                          {field.choices.map((item) => <option key={item} value={item}>{formatEnumLabel(item)}</option>)}
                        </Select>
                      ) : (
                        <Input {...props} placeholder={field.hint} />
                      )}
                    </label>
                  );
                })}
              </div>
            </fieldset>
          ))}
          <div className="flex flex-wrap items-center gap-3">
            <div className="flex flex-wrap gap-2">
              <Button type="button" variant="secondary" onClick={validate} disabled={busy || Boolean(blocker) || Boolean(result)} disabledReason={blocker ?? undefined}>
                {busy ? <LoaderCircle className="h-4 w-4 animate-spin" /> : <ShieldAlert className="h-4 w-4" />} Validate draft
              </Button>
              <Button type="button" onClick={create} disabled={createDisabledReason !== null} disabledReason={createDisabledReason ?? undefined}>
                {busy ? <LoaderCircle className="h-4 w-4 animate-spin" /> : <CheckCircle2 className="h-4 w-4" />} Review and create
              </Button>
            </div>
            <p className="min-w-0 flex-[1_1_16rem] text-sm text-muted-foreground" role="status">{blocker ?? status}</p>
          </div>
        </CardContent>
      </Card>

      <div className="grid gap-4 lg:grid-cols-[minmax(0,0.9fr)_minmax(0,1.1fr)]">
        <Card>
          <CardHeader>
            <CardTitle>Draft validation summary</CardTitle>
            <CardDescription>Blocking issues come from the shared setup workflow.</CardDescription>
          </CardHeader>
          <CardContent className="space-y-2 p-4">
            {preview?.validationSummary.issues.length ? preview.validationSummary.issues.map((issue) => (
              <div key={`${issue.fieldPath}-${issue.code}`} className="rounded-sm border border-warning/40 bg-warning/10 p-2 text-sm">
                <div className="font-medium">{issue.message}</div>
                <div className="font-mono text-xs text-muted-foreground">{issue.fieldPath}</div>
              </div>
            )) : <p className="text-sm text-muted-foreground">{!preview ? "Validate the draft to see issues." : blocked ? "No issue details were returned." : "No issues reported."}</p>}
          </CardContent>
        </Card>

        <Card>
          <CardHeader>
            <CardTitle className="flex items-center gap-2"><GitBranch className="h-4 w-4" aria-hidden="true" /> Resulting graph / ownership preview</CardTitle>
            <CardDescription>Review the entity graph before creating the durable fund-structure records.</CardDescription>
          </CardHeader>
          <CardContent className="space-y-3 p-4">
            {(preview?.nodes ?? []).map((node) => (
              <div key={node.nodeId} className="rounded-sm border border-border/70 p-2 text-sm">
                <div className="font-medium">{formatEnumLabel(node.kind)}: {node.code}</div>
                <div className="text-muted-foreground">{node.name}</div>
              </div>
            ))}
            {(preview?.ownershipLinks ?? []).map((link, index) => (
              <div key={`${link.parent}-${link.child}-${index}`} className="font-mono text-xs text-muted-foreground">
                {formatEnumLabel(link.parent)} → {formatEnumLabel(link.child)} ({formatEnumLabel(link.relationshipType)})
              </div>
            ))}
            {result ? <div className="rounded-sm border border-success/50 bg-success/10 p-3 text-sm">Created graph with {result.graph.nodes.length} nodes and {result.graph.ownershipLinks.length} ownership links.</div> : null}
          </CardContent>
        </Card>
      </div>
    </section>
  );
}

function buildDraft(fields: DraftFields): FundStructureSetupDraft {
  const percent = fields.beneficialOwnerPercent.trim();
  const beneficialOwners = fields.beneficialOwnerName.trim()
    ? [{
        ownerName: fields.beneficialOwnerName.trim(),
        ownershipPercent: percent ? Number(percent) : null,
        isControlPerson: fields.controlPerson === "Yes"
      }]
    : [];

  return {
    organization: { code: fields.organizationCode, name: fields.organizationName, baseCurrency: fields.baseCurrency },
    businessLane: { businessKind: fields.businessKind, code: fields.businessCode, name: fields.businessName, baseCurrency: fields.baseCurrency },
    clientOrFund: { createClient: false, code: fields.clientOrFundCode, name: fields.clientOrFundName, baseCurrency: fields.baseCurrency, clientSegmentKind: "Unspecified" },
    legalEntity: {
      entityType: fields.legalEntityType,
      legalForm: fields.legalForm,
      lifecycleStatus: fields.lifecycleStatus,
      code: fields.legalEntityCode,
      name: fields.legalEntityName,
      jurisdiction: fields.jurisdiction,
      baseCurrency: fields.baseCurrency,
      registrationNumber: fields.registrationNumber.trim() || null,
      beneficialOwners,
      initialLifecycleEventKind: fields.lifecycleEventKind,
      initialLifecycleEventSummary: fields.lifecycleEventSummary.trim() || null
    },
    vehicle: { code: fields.vehicleCode, name: fields.vehicleName, baseCurrency: fields.baseCurrency },
    investmentPortfolio: { code: fields.portfolioCode, name: fields.portfolioName, baseCurrency: fields.baseCurrency },
    accountHandoff: { accountCode: fields.accountCode, displayName: fields.accountDisplayName, accountType: fields.accountType, baseCurrency: fields.baseCurrency },
    initialOwnershipLinks: []
  };
}

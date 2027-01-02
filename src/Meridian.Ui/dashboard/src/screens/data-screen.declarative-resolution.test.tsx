import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { renderWithRouter } from "@/test/render";
import { DeclarativeSourceResolutionRegion } from "./data-screen.declarative-resolution";
import type { DeclarativeConnectorCatalog, DeclarativeSourceResolutionResponse } from "@/lib/api/declarative-connectors.api";

const catalog: DeclarativeConnectorCatalog = {
  instances: [{
    instanceId: "eod-a", connectorId: "eod", displayName: "EOD primary", connectorVersion: "1.0.0",
    definitionRevision: "d1", instanceRevision: "i1", environment: "production", baseHost: "api.example.test",
    priceBasis: "splitAdjusted", currency: "USD", markets: ["US"], priority: 10, authenticationType: "apiKey",
    secretReference: "EOD_API_KEY", secretSource: "environment", revisionRetained: true
  }],
  disabledInstanceIds: [],
  failures: [{ instanceId: "broken", definitionPath: "connectors/broken.json", diagnostics: [{ path: "$.request.url", code: "private-network", message: "Private hosts are refused." }] }],
  retainedOnlyInstanceIds: ["old-eod"],
  evidenceRetained: true
};

const revision = `sha256:${"a".repeat(64)}`;
const resolved: DeclarativeSourceResolutionResponse = {
  scope: "declarative-instances",
  decision: {
    requirement: { symbol: "AAPL", from: "2020-01-01", to: "2020-12-31", priceBasis: "splitAdjusted", currency: "USD", use: "research", market: null, pinnedSources: null },
    status: "resolved",
    eligibleInOrder: ["eod-a"],
    evaluations: [
      { sourceId: "eod-a", kind: "declarative", instanceRevision: revision, eligible: true, rank: 1,
        instrument: { canonicalSymbol: "AAPL", status: "mapped", segments: [{ providerSymbol: "AAPL.US", from: null, to: null }], unresolved: [] },
        findings: [{ code: "entitlement-undeclared", detail: "Treated as internal research only.", blocking: false }] },
      { sourceId: "fx-feed", kind: "declarative", eligible: false, rank: null, instrument: null,
        findings: [{ code: "currency-mismatch", detail: "Declares EUR; USD required.", blocking: true }] }
    ]
  }
};

const unavailable: DeclarativeSourceResolutionResponse = {
  scope: "declarative-instances",
  decision: {
    requirement: { symbol: "AAPL", use: "redistribution" },
    status: "unavailable",
    eligibleInOrder: [],
    evaluations: [{ sourceId: "eod-a", kind: "declarative", eligible: false, rank: null, instrument: null,
      findings: [{ code: "use-not-entitled", detail: "Not entitled for redistribution.", blocking: true }] }]
  }
};

function jsonResponse(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
}

const fetchMock = vi.fn<typeof fetch>();

beforeEach(() => {
  fetchMock.mockReset();
  vi.stubGlobal("fetch", fetchMock);
});
afterEach(() => vi.unstubAllGlobals());

function routeFetch(resolve: () => Response) {
  fetchMock.mockImplementation(async (input) => {
    const url = String(input);
    if (url.startsWith("/api/providers/declarative-connectors/resolve")) return resolve();
    if (url === "/api/providers/declarative-connectors") return jsonResponse(catalog);
    return jsonResponse({ error: "unexpected" }, 404);
  });
}

async function open(canManageProviders = false) {
  const user = userEvent.setup();
  const view = renderWithRouter(<DeclarativeSourceResolutionRegion canManageProviders={canManageProviders} />);
  expect(fetchMock).not.toHaveBeenCalled();
  await user.click(screen.getByText("Review declarative connectors and source resolution"));
  await screen.findByRole("table", { name: "Declarative connector instances" });
  return { user, ...view };
}

describe("DeclarativeSourceResolutionRegion", () => {
  it("pins the selected source and keeps refused rows separate from expected sessions", async () => {
    routeFetch(() => jsonResponse(resolved));
    const { user } = await open();
    await user.type(screen.getByLabelText("Resolution symbol"), "AAPL");
    await user.selectOptions(screen.getByLabelText("Acquisition evidence"), "attested");
    await user.click(screen.getByRole("button", { name: "Resolve sources" }));
    const run = await screen.findByRole("button", { name: "Backfill from eod-a" });
    expect(screen.queryByRole("button", { name: "Backfill from fx-feed" })).toBeNull();
    expect(String(fetchMock.mock.calls.at(-1)?.[0])).toContain("completeness=attested");
    fetchMock.mockResolvedValueOnce(jsonResponse({
      success: false, barsWritten: 0, provider: "eod-a", symbols: ["AAPL"],
      providerProvenance: {
        capability: "HistoricalBars", providers: [], fallbackChain: [], validationProfile: { version: "v1" },
        request: { symbols: ["AAPL"] }, acquisitions: [{
          symbol: "AAPL", sourceId: "provider-1", priceBasis: "Raw", currency: "USD",
          permittedUses: ["Research"], intendedUse: "Research", requirement: "attested", outcome: "incomplete",
          completeness: "Partial", evidence: "Retained", rowsAdmitted: 2, rowsRejected: 1, rowsReceived: 3,
          duplicateRowsCollapsed: 0, gaps: [{ from: "2026-01-07", to: "2026-01-07", code: "missing-field", dated: true }],
          expectedSessions: 5, observedSessions: 2, missingSessions: ["2026-01-06", "2026-01-07", "2026-01-08"]
        }]
      }
    }));
    await user.click(run);
    expect(JSON.parse(String(fetchMock.mock.calls.at(-1)?.[1]?.body))).toMatchObject({
      provider: "eod-a", sourcePolicy: { use: "research", pinnedSources: [`eod-a@${revision}`], completeness: "attested" }
    });
    await user.click(await screen.findByText(/Provider provenance · Partial/));
    expect(screen.getByText(/run “Resolve sources” again/)).toBeVisible();
    expect(screen.getByText(/2 admitted · 1 refused/)).toBeVisible();
    expect(screen.getByText("2 of 5 observed")).toBeVisible();
    expect(screen.getByText(/missing-field · 2026-01-07/)).toBeVisible();
    expect(screen.getByText(/select another eligible source/)).toBeVisible();
    await user.type(screen.getByLabelText("Resolution symbol"), "X");
    expect(screen.queryByText(/2 admitted · 1 refused/)).toBeNull();
  });

  it("keeps the decision visible but refuses acquisition without a valid revision", async () => {
    const legacy = structuredClone(resolved);
    legacy.decision.evaluations[0]!.instanceRevision = null;
    routeFetch(() => jsonResponse(legacy));
    const { user } = await open();
    await user.type(screen.getByLabelText("Resolution symbol"), "AAPL");
    await user.click(screen.getByRole("button", { name: "Resolve sources" }));
    expect(await screen.findByText(/no verifiable configuration revision/)).toBeVisible();
    expect(screen.queryByRole("button", { name: "Backfill from eod-a" })).toBeNull();
  });

  it("lazily loads the catalog and shows registered, rejected and retained-only instances without secret values", async () => {
    routeFetch(() => jsonResponse(resolved));
    await open();
    expect(screen.queryByText("Build daily-bar connector")).toBeNull();
    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(screen.getByText("1 registered · 0 disabled · 1 rejected · 1 retained only")).toBeInTheDocument();
    expect(screen.getByText("apiKey · secret name EOD_API_KEY · supply via environment")).toBeInTheDocument();
    expect(within(screen.getByRole("table", { name: "Rejected definition diagnostics" })).getByText("Private hosts are refused.")).toBeInTheDocument();
    expect(within(screen.getByRole("region", { name: /Retained-only instances/ })).getByText("old-eod")).toBeInTheDocument();
  });

  it("validates locally before calling the resolve endpoint", async () => {
    routeFetch(() => jsonResponse(resolved));
    const { user } = await open();
    await user.click(screen.getByRole("button", { name: "Resolve sources" }));
    expect(screen.getByRole("alert")).toHaveTextContent("Enter a symbol.");
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it("resolves a request and shows eligible sources in order plus excluded sources with blocking findings", async () => {
    routeFetch(() => jsonResponse(resolved));
    const { user } = await open();
    await user.type(screen.getByLabelText("Resolution symbol"), "AAPL");
    await user.selectOptions(screen.getByLabelText("Resolution price basis"), "splitAdjusted");
    await user.type(screen.getByLabelText("Resolution currency"), "usd");
    await user.type(screen.getByLabelText("Resolution pinned sources"), "eod-a, fx-feed");
    await user.click(screen.getByRole("button", { name: "Resolve sources" }));

    expect(await screen.findByText("1 source may serve AAPL")).toBeInTheDocument();
    const url = String(fetchMock.mock.calls.at(-1)?.[0]);
    expect(url).toBe("/api/providers/declarative-connectors/resolve?symbol=AAPL&priceBasis=splitAdjusted&currency=USD&use=research&pin=eod-a%2Cfx-feed");

    const eligible = screen.getByRole("region", { name: "Eligible sources in order" });
    expect(within(eligible).getByText("#1")).toBeInTheDocument();
    expect(within(eligible).getByText("Note: Entitlement undeclared")).toBeInTheDocument();
    expect(within(eligible).getByText("AAPL.US")).toBeInTheDocument();

    const excluded = screen.getByRole("region", { name: "Excluded sources" });
    const reasons = within(excluded).getByRole("list", { name: "Why fx-feed is excluded" });
    expect(reasons).toHaveTextContent("Currency mismatch");
    expect(reasons).toHaveTextContent("currency-mismatch");
    expect(reasons).toHaveTextContent("Declares EUR; USD required.");

    // Editing the request discards the decision so it never describes a different request.
    await user.type(screen.getByLabelText("Resolution symbol"), "X");
    expect(screen.queryByText("1 source may serve AAPL")).not.toBeInTheDocument();
  });

  it("shows unavailable as an explicit state rather than an empty table", async () => {
    routeFetch(() => jsonResponse(unavailable));
    const { user, container } = await open();
    await user.type(screen.getByLabelText("Resolution symbol"), "AAPL");
    await user.selectOptions(screen.getByLabelText("Resolution use"), "redistribution");
    await user.click(screen.getByRole("button", { name: "Resolve sources" }));
    expect(await screen.findByText("Unavailable: no declarative source may serve AAPL")).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Eligible sources in order" })).not.toBeInTheDocument();
    expect(screen.getByRole("list", { name: "Why eod-a is excluded" })).toHaveTextContent("Use not entitled");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("reports a server rejection without fabricating a decision", async () => {
    routeFetch(() => jsonResponse({ error: "currency must be an ISO 4217 code." }, 400));
    const { user } = await open();
    await user.type(screen.getByLabelText("Resolution symbol"), "AAPL");
    await user.click(screen.getByRole("button", { name: "Resolve sources" }));
    expect(await screen.findByText("Source resolution unavailable")).toBeInTheDocument();
    expect(screen.getByText(/currency must be an ISO 4217 code/)).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Source resolution decision" })).not.toBeInTheDocument();
  });

  it("shows an error state when the catalog cannot be loaded", async () => {
    fetchMock.mockResolvedValue(jsonResponse({ error: "Forbidden" }, 403));
    const user = userEvent.setup();
    renderWithRouter(<DeclarativeSourceResolutionRegion />);
    await user.click(screen.getByText("Review declarative connectors and source resolution"));
    expect(await screen.findByText("Declarative connector catalog unavailable")).toBeInTheDocument();
  });
});

describe("Daily-bar authoring from the catalog", () => {
  it("corrects a rejected mapping, previews only pasted pages and exports only the validated revision", async () => {
    const canonical = JSON.stringify({ schemaVersion: 1, connectorVersion: "1.0.0", connectorId: "example-daily" });
    fetchMock.mockResolvedValueOnce(jsonResponse(catalog))
      .mockResolvedValueOnce(jsonResponse({ valid: false, diagnostics: [
        { path: "historicalBars.fields.close", code: "invalid-path", message: "Wildcards are refused." }
      ] }))
      .mockResolvedValueOnce(jsonResponse({ valid: true, revision: "abc", canonicalDefinition: canonical }))
      .mockResolvedValueOnce(jsonResponse({
        valid: true, definitionRevision: "abc", priceBasis: "SplitAdjusted", currency: "USD",
        outcome: "partial", rowsReceived: 2, barsOmitted: 0, duplicateRowsCollapsed: 0, unusedSamplePages: 0,
        bars: [{ symbol: "AAPL", sessionDate: "2026-01-05", open: 100, high: 110, low: 95, close: 105, volume: 12 }],
        rejectionsByCode: { "currency-mismatch": 1 },
        rejections: [{ rowIndex: 1, code: "currency-mismatch", detail: "Expected USD." }]
      }));
    const { user } = await open(true);
    await user.click(screen.getByText("Build daily-bar connector"));
    const form = within(screen.getByRole("form", { name: "Daily-bar definition" }));
    const close = form.getByLabelText("Close path");
    const submit = form.getByText("Validate and preview offline");
    await user.selectOptions(form.getByLabelText("Price basis"), "splitAdjusted");
    await user.selectOptions(form.getByLabelText("Authentication"), "bearer");
    await user.type(close, ".*");
    await user.click(submit);
    expect(await form.findByRole("alert")).toHaveTextContent("historicalBars.fields.close (invalid-path)");
    expect(fetchMock).toHaveBeenCalledTimes(2);
    await user.clear(close);
    await user.type(close, "$.c");
    const page = form.getByLabelText("Sample response 1");
    await user.clear(page);
    await user.paste('{"data":[{"c":105},{"c":90}],"token":"sample-only-value"}');
    await user.click(submit);
    expect(await form.findByRole("table", { name: "Admitted daily bars" })).toHaveTextContent("105");
    expect(form.getByText(/Expected USD/)).toBeInTheDocument();
    expect(form.getByText(/Mapped symbol/)).toHaveTextContent("AAPL · Session date (yyyy-MM-dd) · USD · Split adjusted");
    expect(form.getByText("MERIDIAN_CONNECTOR_SECRET__EXAMPLE_DAILY").closest("li")).toHaveTextContent("Meridian host process environment before restarting");
    expect(form.getByText(/"DefinitionPath"/)).toHaveTextContent('"Enabled": false');
    const exportLink = form.getByRole("link", { name: /Export definition v1.0.0/ });
    expect(decodeURIComponent(exportLink.getAttribute("href")!.split(",")[1])).toBe(canonical);
    const base = "/api/providers/declarative-connectors";
    expect(fetchMock.mock.calls.map(([path]) => path)).toEqual([base, base + "/validate", base + "/validate", base + "/preview"]);
    const definition = String(fetchMock.mock.calls[2][1]?.body);
    expect(JSON.parse(definition).historicalBars.fields.close).toBe("$.c");
    expect(definition).not.toContain("sample-only-value");
    expect(JSON.parse(String(fetchMock.mock.calls[3][1]?.body))).toMatchObject({ definition, samplePages: [expect.stringContaining("sample-only-value")] });
    await user.type(close, "2");
    expect(form.queryByRole("link")).toBeNull();
    await user.click(form.getByText("Cancel"));
    expect(screen.queryByRole("form", { name: "Daily-bar definition" })).toBeNull();
    expect(screen.getByText("1 registered · 0 disabled · 1 rejected · 1 retained only")).toBeInTheDocument();
  });

  it("keeps export unavailable when the server refuses the basis or permission", async () => {
    fetchMock.mockResolvedValueOnce(jsonResponse(catalog))
      .mockResolvedValueOnce(jsonResponse({ valid: false, diagnostics: [
        { path: "priceBasis", code: "undeclared-price-basis", message: "Unknown basis." }
      ] })).mockResolvedValueOnce(jsonResponse({}, 403));
    const { user } = await open(true);
    await user.click(screen.getByText("Build daily-bar connector"));
    const form = within(screen.getByRole("form", { name: "Daily-bar definition" }));
    const submit = form.getByText("Validate and preview offline");
    await user.click(submit);
    expect(fetchMock).toHaveBeenCalledTimes(1);
    await user.selectOptions(form.getByLabelText("Price basis"), "raw");
    await user.click(submit);
    expect(await form.findByRole("alert")).toHaveTextContent("undeclared-price-basis");
    await user.click(submit);
    expect(await form.findByRole("alert")).toHaveTextContent("ManageProviders");
    expect(form.queryByRole("link")).toBeNull();
    expect(fetchMock.mock.calls.some(([url]) => String(url).endsWith("/preview"))).toBe(false);
  });
});

it("aborts in-flight validation on cancel and never previews the abandoned draft", async () => {
  let finish!: (response: Response) => void;
  fetchMock.mockResolvedValueOnce(jsonResponse(catalog))
    .mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }));
  const { user } = await open(true);
  await user.click(screen.getByText("Build daily-bar connector"));
  const form = within(screen.getByRole("form", { name: "Daily-bar definition" }));
  await user.selectOptions(form.getByLabelText("Price basis"), "raw");
  await user.click(form.getByText("Validate and preview offline"));
  const signal = fetchMock.mock.calls[1][1]?.signal;
  expect(signal?.aborted).toBe(false);
  await user.click(form.getByText("Cancel"));
  expect(signal?.aborted).toBe(true);
  finish(jsonResponse({ valid: true, revision: "abc", canonicalDefinition: "{}" }));
  await user.click(screen.getByText("Build daily-bar connector"));
  expect(fetchMock).toHaveBeenCalledTimes(2);
  expect(screen.queryByText(/Export definition/)).toBeNull();
});

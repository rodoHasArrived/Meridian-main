import { useState } from "react";
import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { citedDraftReference, withDraftCitation } from "./trading-screen.deployment-draft-citation";
import { DeploymentDraftCitationPanel } from "./trading-screen.deployment-draft-citation-panel";

const REFERENCE = "DEPLOYMENT_DRAFT:deployment-draft/dd-1@2";
const OTHER = "DK1_TRUST_PACKET_REVIEWED:evidence-vault/dk1";

describe("draft citation text", () => {
  it("adds one citation, replaces an earlier one, and leaves the other references alone", () => {
    expect(withDraftCitation("", REFERENCE)).toBe(REFERENCE);
    expect(withDraftCitation(`${OTHER}\n`, REFERENCE)).toBe(`${OTHER}\n${REFERENCE}`);
    expect(withDraftCitation(`${OTHER}\ndeployment draft:deployment-draft/dd-0@1`, REFERENCE)).toBe(`${OTHER}\n${REFERENCE}`);
    expect(withDraftCitation(`${OTHER}\n${REFERENCE}`, null)).toBe(OTHER);
    expect(withDraftCitation(OTHER, null)).toBe(OTHER);
    expect(citedDraftReference(OTHER)).toBeNull();
  });
});

function draft(overrides: Record<string, unknown> = {}) {
  return {
    draftId: "dd-1", status: "open", readiness: "citable", readinessDetail: "A promotion approval may cite revision 2.", evidenceReference: REFERENCE,
    current: { name: "Paper sleeve", revision: 2, plannedCapital: 250000, lossTolerance: 25000, currency: "USD" }, ...overrides
  };
}

function serve(routes: Record<string, unknown>) {
  const fetchMock = vi.fn(async (url: RequestInfo | URL, _init?: RequestInit) => {
    const body = routes[String(url)];
    return new Response(JSON.stringify(body ?? { error: "unavailable" }), { status: body === undefined ? 500 : 200, headers: { "Content-Type": "application/json" } });
  });
  vi.stubGlobal("fetch", fetchMock);
  return fetchMock;
}

function Harness({ initial = OTHER }: { initial?: string }) {
  const [text, setText] = useState(initial);
  return <><DeploymentDraftCitationPanel runId="bt-1" evidenceReferences={text} onEvidenceReferencesChange={setText} /><output aria-label="evidence">{text}</output></>;
}

const LINKS = "/api/workstation/runs/bt-1/deployment-drafts";
const links = (...drafts: { draftId: string; status: string }[]) => ({ runId: "bt-1", runMode: "Backtest", approvedUnder: null, draftsFromThisRun: drafts, notes: [] });

afterEach(() => vi.unstubAllGlobals());

describe("DeploymentDraftCitationPanel", () => {
  it("cites the revision the server says can be cited, and removes it again", async () => {
    serve({ [LINKS]: links({ draftId: "dd-1", status: "open" }, { draftId: "dd-9", status: "withdrawn" }), "/api/workstation/deployment-drafts/dd-1": draft() });
    render(<Harness />);

    await userEvent.click(await screen.findByRole("button", { name: "Cite draft Paper sleeve" }));
    expect(screen.getByLabelText("evidence").textContent).toBe(`${OTHER}\n${REFERENCE}`);
    await userEvent.click(screen.getByRole("button", { name: "Remove the citation of draft Paper sleeve" }));
    expect(screen.getByLabelText("evidence").textContent).toBe(OTHER);
    expect(screen.getAllByRole("listitem")).toHaveLength(1);
  });

  it("shows what the draft asks for when its loss tolerance is passed", async () => {
    serve({ [LINKS]: links({ draftId: "dd-1", status: "open" }), "/api/workstation/deployment-drafts/dd-1": { ...draft(), current: { ...draft().current, lossToleranceAction: "pause" } } });
    render(<Harness />);

    expect(await screen.findByRole("listitem", { name: "Draft Paper sleeve" })).toHaveTextContent("Pause the run");
  });

  it("offers no citation for a blocked draft and warns about a citation that would be refused", async () => {
    serve({ [LINKS]: links({ draftId: "dd-1", status: "open" }), "/api/workstation/deployment-drafts/dd-1": draft({ readiness: "blocked", readinessDetail: "The source run changed.", evidenceReference: null }) });
    render(<Harness initial={REFERENCE} />);

    expect(await screen.findByText("The source run changed.")).toBeInTheDocument();
    expect(screen.queryByRole("button")).not.toBeInTheDocument();
    expect(screen.getByRole("alert")).toHaveTextContent("The approval would be refused.");
  });

  it("does not report drafts it could not read as none", async () => {
    serve({});
    const { unmount } = render(<Harness />);
    expect(await screen.findByText(/could not be read\. This does not mean there are none/)).toBeInTheDocument();
    unmount();

    serve({ [LINKS]: links({ draftId: "dd-1", status: "open" }) });
    render(<Harness />);
    expect(await screen.findByText("1 draft of this run could not be read.")).toBeInTheDocument();
    expect(screen.queryByText(/No open draft was written/)).not.toBeInTheDocument();
  });
});

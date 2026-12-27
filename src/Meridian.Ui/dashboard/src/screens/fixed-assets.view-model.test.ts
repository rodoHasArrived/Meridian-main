import { describe, expect, it } from "vitest";
import { ApiError } from "@/lib/api-errors";
import { isMonthEnd } from "@/lib/local-date";
import { asset, run, schedulePreview } from "@/screens/fixed-assets.fixtures";
import {
  EMPTY_ASSET_FORM, assetFormProblem, assetStatus, buildRegistration, describeFixedAssetError, needsEarlierAnswer, previewProblem, previewRunStatus, reviseAsset, runStatus
} from "@/screens/fixed-assets.view-model";

const today = "2026-12-22";
const scope = { fundProfileId: "fund-alpha", ledgerBookId: "book" };
const form = { ...EMPTY_ASSET_FORM, displayName: "Server", cost: "36000", inServiceDate: "2026-12-05", usefulLifeMonths: "36", evidenceUri: "evidence://a" };

describe("fixed-asset registration", () => {
  it.each([["2026-02-28", true], ["2028-02-28", false], ["2028-02-29", true], ["2026-11-30", true], ["2026-12-30", false], ["", false]])("reads %s as a month end: %s", (date, expected) => {
    expect(isMonthEnd(date)).toBe(expected);
  });

  it.each([
    [{ cost: "36,000" }, /no separators/], [{ cost: "0" }, /positive/], [{ salvageValue: "36000.01" }, /cannot exceed/], [{ usefulLifeMonths: "1.5" }, /whole months/],
    [{ method: "DecliningBalance" as const, factor: "" }, /factor/], [{ evidenceUri: " " }, /source/],
    [{ inServiceDate: "2026-11-30" }, /already in the ledger/], [{ inServiceDate: "2026-01-01", earlier: "recorded" as const, recordedThrough: "2026-10-30" }, /last day/],
    [{ inServiceDate: "2026-06-15", earlier: "recorded" as const, recordedThrough: "2026-05-31" }, /before the asset entered/]
  ])("explains what %o is missing", (patch, message) => {
    expect(assetFormProblem({ ...form, ...patch }, today)).toMatch(message);
  });

  it("asks about earlier months only when one has ended, and states the answer explicitly", () => {
    expect(assetFormProblem(form, today)).toBeNull();
    expect(needsEarlierAnswer("2026-12-01", today)).toBe(false);
    expect(buildRegistration(form, scope, "USD", "id", today).depreciatedThrough).toBeNull();
    const earlier = { ...form, inServiceDate: "2026-01-01" };
    expect(buildRegistration({ ...earlier, earlier: "none" }, scope, "USD", "id", today).depreciatedThrough).toBe("2025-12-31");
    expect(buildRegistration({ ...earlier, earlier: "recorded", recordedThrough: "2026-10-31" }, scope, "USD", "id", today)).toMatchObject({
      asset: { assetId: "id", cost: 36000, currency: "USD" }, depreciatedThrough: "2026-10-31", retiredOn: null
    });
    // An answer left behind after the date moved to this month is not sent.
    expect(buildRegistration({ ...form, earlier: "none" }, scope, "USD", "id", today).depreciatedThrough).toBeNull();
  });

  it("retires an asset without changing its registered terms or its stated history", () => {
    expect(reviseAsset(asset(), scope, { retiredOn: "2026-12-31", evidenceUri: " evidence://sale " })).toMatchObject({
      asset: { cost: 36000, usefulLifeMonths: 36, inServiceDate: "2026-01-01" }, retiredOn: "2026-12-31", depreciatedThrough: "2026-10-31", evidenceUri: "evidence://sale"
    });
  });
});

describe("fixed-asset states", () => {
  it.each([
    [{}, "Depreciating"], [{ remaining: 0 }, "Fully depreciated"], [{ issue: "Units of production is not supported." }, "Blocks runs"], [{ withdrawn: 5 }, "Withdrawn charge"],
    [{ depreciatedThrough: null, posted: 0 }, "Earlier months undecided"], [{ retiredOn: "2026-11-15" }, "Retired"], [{ retiredOn: "2026-11-15", chargedAfterRetirement: 1 }, "Needs correction"]
  ])("reads %o as %s", (patch, label) => {
    expect(assetStatus(asset(patch), today).label).toBe(label);
  });

  it.each([
    [{}, "Awaiting approval"], [{ journalStatus: "Posted" }, "Posted"], [{ journalStatus: "CloseLocked" }, "Posted"], [{ journalStatus: "Rejected" }, "Rejected"], [{ journalStatus: "NeedsFix" }, "Needs a fix"], [{ journalStatus: "Reversed" }, "Reversed"], [{ journalStatus: "Approved" }, "Approved, not posted"],
    [{ state: "NoDraftRequired", journalStatus: null }, "Nothing to charge"], [{ state: "Claimed", journalStatus: null }, "Interrupted"], [{ state: "Blocked", journalStatus: null }, "Blocked"]
  ])("reads run %o as %s", (patch, label) => {
    expect(runStatus(run(patch)).label).toBe(label);
  });

  it("stops retention for a real blocker, but not for a period that does not exist yet", () => {
    const ready = schedulePreview().runs[0]!;
    const missing = { ...ready, effectiveDate: "2027-01-31", blocker: "No period covers the date.", periodMissing: true };
    expect(previewProblem([ready, missing])).toBeNull();
    expect(previewRunStatus(missing, today).label).toBe("Period not created yet");
    expect(previewRunStatus(ready, today).label).toBe("Due now");
    expect(previewProblem([ready, { ...ready, blocker: "The period is closed." }])).toMatch(/period is closed/);
    expect(previewProblem([{ ...ready, amount: 0 }])).toMatch(/No run/);
  });

  it.each([[403, /Manage ledger reports/, false], [429, /Wait a minute/, false], [409, /changed/, false], [503, /changed/, true]])("explains a %d response", (status, detail, retryable) => {
    const result = describeFixedAssetError(new ApiError({ path: "/api", status, detail: "The amounts changed." }), "Could not save");
    expect(result.detail).toMatch(detail);
    expect(result.retryable).toBe(retryable);
  });

  it("says a lost response is safe to send again", () => {
    expect(describeFixedAssetError(new TypeError("Failed to fetch"), "Could not save")).toMatchObject({ retryable: true, detail: expect.stringMatching(/recorded once/) });
  });
});

module Meridian.FSharp.Tests.ReconciliationBreakRulesTests

open System
open Xunit
open Meridian.FSharp.Ledger

module Rules = ReconciliationBreakRules

let private check : PortfolioLedgerCheckResultDto =
    { CheckId = "balance"; Label = "Balance"; IsMatch = false
      Category = "amount_mismatch"; Status = "open"; MissingSource = "portfolio"
      ExpectedSource = "portfolio"; ActualSource = "ledger"
      ExpectedAmount = 0m; ActualAmount = 0m; HasExpectedAmount = false; HasActualAmount = false
      Variance = 0m; Reason = "original"; Severity = "High"
      ExpectedAsOf = DateTimeOffset.UnixEpoch; ActualAsOf = DateTimeOffset.UnixEpoch
      HasExpectedAsOf = false; HasActualAsOf = false }

[<Fact>]
let ``Cash precedes statement evidence except for missing portfolio coverage`` () =
    for source in [ "BANK"; "External_Statement"; "statement" ] do
        for row in [ { check with ExpectedSource = source }; { check with ActualSource = source } ] do
            let classify category cash missing =
                Rules.Project({ row with Category = category; MissingSource = missing }, cash, null).Category
            Assert.Equal(Rules.Category.CashMismatch, classify "amount_mismatch" true "")
            Assert.Equal(Rules.Category.ExternalStatementMismatch, classify "amount_mismatch" false "")
            Assert.Equal(Rules.Category.MissingCashCoverage, classify "missing_ledger_coverage" true "")
            Assert.Equal(Rules.Category.MissingExternalStatementCoverage, classify "missing_ledger_coverage" false "")
            Assert.Equal(Rules.Category.MissingExternalStatementCoverage, classify "missing_portfolio_coverage" true "")
            Assert.Equal(Rules.Category.MissingBankCoverage, classify "missing_portfolio_coverage" true "BaNk")

[<Fact>]
let ``Only partial status accepts mixed case or an override from category`` () =
    let project status category =
        Rules.Project({ check with Status = status; Category = category }, false, null)
    let partial = project "resolved" "PARTIAL_MATCH"
    Assert.Equal(Rules.Status.PartialMatch, partial.Status)
    Assert.Equal(Rules.Category.ClassificationGap, partial.Category)
    Assert.Equal(Rules.Status.PartialMatch, (project "Partial_Match" "amount_mismatch").Status)
    Assert.Equal(Rules.Status.Open, (project "Resolved" "timing_mismatch").Status)
    Assert.Equal(Rules.Status.Resolved, (project "resolved" "timing_mismatch").Status)

[<Fact>]
let ``Unavailable balances replace only the finding even for an empty reason`` () =
    let row = { check with Category = "partial_match" }
    for reason in [ ""; "population incomplete" ] do
        let decision = Rules.Project(row, true, reason)
        Assert.Equal(Rules.Category.ClassificationGap, decision.Category)
        Assert.Equal(Rules.Status.PartialMatch, decision.Status)
        Assert.Equal(BreakSeverity.High, decision.Severity)
        Assert.Equal("account-stock-population", decision.MissingSource)
        Assert.Equal(reason, decision.Reason)
    let available = Rules.Project(row, true, null)
    Assert.Equal(Rules.Category.PartialMatch, available.Category)
    Assert.Equal(row.MissingSource, available.MissingSource)
    Assert.Equal(row.Reason, available.Reason)

[<Fact>]
let ``Run and governance retain distinct defaults for unrecognized severity`` () =
    for label in [ null; " "; "high"; "future" ] do
        let row = { check with Severity = label; Variance = -50000.01m }
        Assert.Equal(BreakSeverity.Medium, Rules.Project(row, false, null).Severity)
        let expected = if String.IsNullOrWhiteSpace label then BreakSeverity.Critical else BreakSeverity.Info
        Assert.Equal(expected, Rules.GovernanceSeverity row)

namespace Meridian.FSharp.Ledger

open System

/// Project portfolio/ledger checks into strategy breaks. These categories are
/// distinct from the canonical taxonomy used for cross-system reporting.
[<RequireQualifiedAccess>]
module ReconciliationBreakRules =
    [<RequireQualifiedAccess>]
    type Category =
        | AmountMismatch | CashMismatch | ExternalStatementMismatch
        | MissingLedgerCoverage | MissingPortfolioCoverage | MissingCashCoverage
        | MissingBankCoverage | MissingExternalStatementCoverage
        | TimingMismatch | PartialMatch | ClassificationGap

    [<RequireQualifiedAccess>]
    type Status = Open | Matched | Investigating | Resolved | PartialMatch

    [<Struct>]
    type Decision =
        { Category: Category
          Status: Status
          Severity: BreakSeverity
          MissingSource: string
          Reason: string }

    let private equals (expected: string) actual =
        String.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)

    let private externalSource source =
        equals "bank" source || equals "external_statement" source || equals "statement" source

    let private category (result: PortfolioLedgerCheckResultDto) cash =
        let external = externalSource result.ExpectedSource || externalSource result.ActualSource
        match result.Category with
        | "amount_mismatch" when cash -> Category.CashMismatch
        | "amount_mismatch" when external -> Category.ExternalStatementMismatch
        | "amount_mismatch" -> Category.AmountMismatch
        | "missing_ledger_coverage" when cash -> Category.MissingCashCoverage
        | "missing_ledger_coverage" when external -> Category.MissingExternalStatementCoverage
        | "missing_ledger_coverage" -> Category.MissingLedgerCoverage
        // For missing portfolio coverage the missing bank and statement
        // evidence take precedence over the cash flag, in that order.
        | "missing_portfolio_coverage" when equals "bank" result.MissingSource -> Category.MissingBankCoverage
        | "missing_portfolio_coverage" when external -> Category.MissingExternalStatementCoverage
        | "missing_portfolio_coverage" when cash -> Category.MissingCashCoverage
        | "missing_portfolio_coverage" -> Category.MissingPortfolioCoverage
        | "timing_mismatch" -> Category.TimingMismatch
        | "partial_match" -> Category.PartialMatch
        | _ -> Category.ClassificationGap

    let private status (result: PortfolioLedgerCheckResultDto) =
        if equals "partial_match" result.Status || equals "partial_match" result.Category then
            Status.PartialMatch
        else
            match result.Status with
            | "matched" -> Status.Matched
            | "investigating" -> Status.Investigating
            | "resolved" -> Status.Resolved
            | _ -> Status.Open

    let private severity fallback = function
        | "Critical" -> BreakSeverity.Critical
        | "High" -> BreakSeverity.High
        | "Medium" -> BreakSeverity.Medium
        | "Low" -> BreakSeverity.Low
        | "Info" -> BreakSeverity.Info
        | _ -> fallback

    /// A non-null population reason replaces the finding, even when empty.
    /// Status and severity still describe the original check.
    let Project(result: PortfolioLedgerCheckResultDto, cash: bool, populationReason: string) =
        let unavailable = not (isNull populationReason)
        { Category = if unavailable then Category.ClassificationGap else category result cash
          Status = status result
          Severity = severity BreakSeverity.Medium result.Severity
          MissingSource = if unavailable then "account-stock-population" else result.MissingSource
          Reason = if unavailable then populationReason else result.Reason }

    /// Only absent severity enables the historical variance thresholds.
    /// Unknown nonblank labels retain the governance queue's Info fallback.
    let GovernanceSeverity(result: PortfolioLedgerCheckResultDto) =
        if not (String.IsNullOrWhiteSpace result.Severity) then
            severity BreakSeverity.Info result.Severity
        else
            let magnitude = abs result.Variance
            match result.Category with
            | "currency_mismatch" | "missing_ledger_coverage" when magnitude > 100000m -> BreakSeverity.Critical
            | "missing_ledger_coverage" | "missing_portfolio_coverage" -> BreakSeverity.High
            | "amount_mismatch" when magnitude > 50000m -> BreakSeverity.Critical
            | "amount_mismatch" when magnitude > 10000m -> BreakSeverity.High
            | "classification_gap" -> BreakSeverity.High
            | "timing_mismatch" -> BreakSeverity.Low
            | _ -> BreakSeverity.Medium

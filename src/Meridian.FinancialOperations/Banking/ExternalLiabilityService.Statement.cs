using System.Globalization;
using Meridian.Contracts.Banking;
using Meridian.Contracts.PrivateCapital;
using Microsoft.VisualBasic.FileIO;

namespace Meridian.FinancialOperations.Banking;

public sealed partial class ExternalLiabilityService
{
    public const string LenderStatementHeader =
        "observation_id,facility_id,lender_name,facility_kind,currency,as_of,principal,limit,rate_basis," +
        "fixed_rate_percent,floating_index,spread_percent,next_reset_date,maturity_date,accrued_interest," +
        "collateral_description,collateral_value,evidence_reference";

    public async Task<LenderStatementPreviewDto> PreviewStatementAsync(PrivateCapitalScope scope,
        string fundProfileId, string csv, string actor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(csv) || csv.Length > 32_768 || csv.Contains('\0'))
            throw new BankingException("Choose a nonempty lender CSV up to 32,768 characters.");
        string[] row;
        try
        {
            using var parser = new TextFieldParser(new StringReader(csv.TrimStart('\uFEFF')))
            {
                HasFieldsEnclosedInQuotes = true,
                TrimWhiteSpace = true
            };
            parser.SetDelimiters(",");
            if (parser.ReadFields() is not { } header || !header.SequenceEqual(LenderStatementHeader.Split(',')))
                throw new BankingException("Use the lender statement column names and order from the template.");
            row = parser.ReadFields() ?? [];
            if (row.Length != header.Length || !parser.EndOfData)
                throw new BankingException("Supply one complete facility observation per file.");
        }
        catch (MalformedLineException)
        {
            throw new BankingException("Check the CSV fields and quoted text.");
        }

        string? Field(int index) => string.IsNullOrWhiteSpace(row[index]) ? null : row[index].Trim();

        Guid Id(int index) => Guid.TryParseExact(Field(index), "D", out var value) && value != Guid.Empty
            ? value : throw new BankingException("Supply a valid observation ID and, for an existing facility, its facility ID.");

        DateOnly? Date(int index) => Field(index) is not { } text ? null :
            DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date : throw new BankingException("Dates must use YYYY-MM-DD.");

        decimal? Amount(int index)
        {
            if (Field(index) is not { } text)
                return null;
            if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var amount))
                throw new BankingException("Use plain decimal amounts without currency signs, grouping or percent signs.");
            var fraction = text.IndexOf('.');
            var scale = fraction < 0 ? 0 : text.Length - fraction - 1;
            if (scale > 28 || text.Length > 64 || text != amount.ToString("F" + scale, CultureInfo.InvariantCulture))
                throw new BankingException("Use exact decimal figures with no rounding, leading zeros or positive sign.");
            return amount;
        }

        T Term<T>(int index) where T : struct, Enum =>
            Field(index) is { } text && Enum.GetNames<T>().Contains(text) && Enum.TryParse<T>(text, out var term)
                ? term : throw new BankingException("Check the facility kind and rate basis against the template.");

        var statement = new RecordExternalLiabilityRequest(
            Field(2) ?? "", Term<ExternalFacilityKind>(3), Field(4) ?? "",
            Date(5) ?? throw new BankingException("An observation date is required."),
            ExternalLiabilitySource.Statement, Field(1) is null ? null : Id(1), Id(0), Amount(6), Amount(7),
            Field(8) is null ? null : Term<ExternalRateBasis>(8), Amount(9), Field(10), Amount(11),
            Date(13), Amount(14), Field(15), Amount(16), Field(17), NextRateResetDate: Date(12));
        var candidate = Normalize(fundProfileId, statement, actor);
        var records = Decode(await store.ReadAsync(scope, ct).ConfigureAwait(false));
        var normalized = statement with { Currency = candidate.Currency };
        if (records.SingleOrDefault(r => r.ObservationId == candidate.ObservationId) is { } existing)
        {
            if (candidate with
            {
                FacilityId = statement.FacilityId ?? existing.FacilityId,
                RecordedAt = existing.RecordedAt,
                RecordedBy = existing.RecordedBy
            } != existing)
                throw new BankingConflictException("That observation ID is unavailable. Verify the statement and its reference.");
            return new(normalized, true);
        }
        RequireConsistentFacility(records, candidate, statement.FacilityId.HasValue);
        return new(normalized, false);
    }
}

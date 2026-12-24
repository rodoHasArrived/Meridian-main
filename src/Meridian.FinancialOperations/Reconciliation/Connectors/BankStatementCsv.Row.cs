using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Core.ReferenceData;
using Field = Meridian.FinancialOperations.Reconciliation.StatementCanonicalField;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

internal static partial class BankStatementCsv
{
    private sealed class RowMapper(StatementMappingProfileDocument profile, CultureInfo culture,
        Dictionary<Field, int> columns, IReadOnlyList<Field> required, string? externalAccount, bool retainedReplay)
    {
        private readonly StatementMappingProfile _runtime = StatementMappingProfileLoader.ToRuntimeProfile(profile);

        public StatementParseIssue? Read(IReadOnlyList<string> values, int number, out StatementCanonicalRecord? record)
        {
            record = null;
            string Get(Field field) => columns.TryGetValue(field, out var index) ? values[index].Trim() : "";
            string? Optional(Field field) => Get(field) is { Length: > 0 } text ? text : null;
            StatementParseIssue Error(Field field, string message) =>
                StatementParseIssue.Error("BANK_ROW_INVALID", message, number, field.ToString());

            var account = columns.ContainsKey(Field.Account) ? Get(Field.Account) : externalAccount?.Trim();
            if (string.IsNullOrWhiteSpace(account) || externalAccount is not null &&
                !string.Equals(account, externalAccount.Trim(), StringComparison.OrdinalIgnoreCase))
                return StatementParseIssue.Error("ACCOUNT_SCOPE_MISMATCH", "Confirm the source bank account.", number, "Account");
            foreach (var field in required)
                if (Get(field).Length == 0)
                    return Error(field, "A required bank field is empty.");

            if (!TryDate(Get(Field.TradeDate), culture, profile.DateFormats!, out var booking))
                return Error(Field.TradeDate, "Booking date is invalid or ambiguous.");
            var valueDate = booking;
            if (Optional(Field.SettlementDate) is { } value && !TryDate(value, culture, profile.DateFormats!, out valueDate))
                return Error(Field.SettlementDate, "Value date is invalid or ambiguous.");
            DateOnly? statement = null;
            if (Optional(Field.StatementDate) is { } date)
            {
                if (!TryDate(date, culture, profile.DateFormats!, out var parsed))
                    return Error(Field.StatementDate, "Statement date is invalid or ambiguous.");
                statement = parsed;
            }

            if (!StatementCurrencyReading.TryMajor(Get(Field.Currency), retainedReplay, out var major, out var refusal))
                return Error(Field.Currency, refusal!);
            if (!CurrencyCodeCatalog.TryNormalizeRecognized(major, out var currency))
                return Error(Field.Currency, "Provide a recognized currency code.");
            decimal amount;
            if (columns.ContainsKey(Field.CashAmount))
            {
                if (!TryMoney(Get(Field.CashAmount), culture, out amount))
                    return Error(Field.CashAmount, "Enter a signed amount with the configured separators and at most six decimal places.");
                if (profile.Csv!.Bank!.SignConvention == "DebitPositive")
                    amount = -amount;
            }
            else
            {
                decimal debit = 0, credit = 0;
                if (Optional(Field.Debit) is { } d && (!TryMoney(d, culture, out debit) || debit < 0))
                    return Error(Field.Debit, "Use a nonnegative debit amount.");
                if (Optional(Field.Credit) is { } c && (!TryMoney(c, culture, out credit) || credit < 0))
                    return Error(Field.Credit, "Use a nonnegative credit amount.");
                if ((debit > 0) == (credit > 0))
                    return Error(Field.CashAmount, "Exactly one of debit and credit must be positive.");
                amount = credit - debit;
            }

            decimal? running = null;
            if (Optional(Field.RunningBalance) is { } balance)
            {
                if (!TryMoney(balance, culture, out var parsed))
                    return Error(Field.RunningBalance, "Running balance is invalid or exceeds storage precision.");
                running = parsed;
            }
            if (!TryIndex(Get(Field.LineSequence), number - 1, out var sequence))
                return Error(Field.LineSequence, "Use a positive source sequence.");
            if (!TryIndex(Get(Field.StatementRevision), 1, out var revision))
                return Error(Field.StatementRevision, "Use a positive statement revision.");

            var activity = _runtime.MapActivityType(Optional(Field.ActivityType) ?? "transaction");
            var description = Optional(Field.Description);
            var reference = Optional(Field.ExternalReference);
            var counterparty = Optional(Field.Counterparty);
            var id = Optional(Field.ExternalTransactionId);
            var digest = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
            {
                account,
                booking,
                valueDate,
                currency,
                amount,
                activity,
                description,
                reference,
                counterparty,
                id,
                running,
                statement,
                revision,
                sequence = Optional(Field.LineSequence)
            }));
            record = new(StatementRecordKind.Transaction, account, string.Empty, 0, 0, amount, activity, booking,
                valueDate, currency, ExternalTransactionId: id, Description: description)
            {
                BankSource = new(number, sequence, reference, counterparty, running, statement, revision, digest)
            };
            return null;
        }
    }
}

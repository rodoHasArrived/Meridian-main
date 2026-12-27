using System.Globalization;
using Meridian.Contracts.Etl;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>Only a trusted host can select folders, credentials, pinned SFTP hosts and account ownership.</summary>
internal sealed record StatementPickup(string Id, string Owner, string Tenant, string Company, Guid AccountId,
    string ExternalAccount, string Institution, int Minutes, EtlSourceDefinition Source, string? ExpectedName)
{
    internal static StatementPickup[] Read(IConfiguration? configuration)
    {
        if (configuration is null)
            return [];
        var feeds = new List<StatementPickup>();
        foreach (var section in configuration.GetSection("StatementPickup").GetChildren())
        {
            if (!bool.TryParse(section["Enabled"], out var enabled) || !enabled)
                continue;
            string Required(string key) => !string.IsNullOrWhiteSpace(section[key]) ? section[key]!.Trim() :
                throw new InvalidDataException($"A statement pickup needs {key}.");
            var location = Required("Location");
            var kind = Required("Kind") switch
            {
                "Local" when Path.IsPathFullyQualified(location) => EtlSourceKind.Local,
                "Sftp" when Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.Scheme == "sftp" &&
                    uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 => EtlSourceKind.Sftp,
                _ => throw new InvalidDataException("Use an absolute local directory or a credential-free SFTP location.")
            };
            if (!int.TryParse(Required("IntervalMinutes"), CultureInfo.InvariantCulture, out var minutes) ||
                minutes is < 1 or > 10080 || !Guid.TryParse(Required("AccountId"), out var accountId) || accountId == Guid.Empty)
                throw new InvalidDataException("Use an account GUID and a pickup interval from one minute to one week.");
            var remote = kind == EtlSourceKind.Sftp;
            var secretRef = remote ? Required("SecretRef") : null;
            if (remote && (!secretRef!.StartsWith("env:", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(secretRef[4..]) || secretRef[4..].Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')))
                throw new InvalidDataException("SFTP pickup requires a named environment secret (env:VARIABLE).");
            feeds.Add(new(section.Key, Required("Owner"), Required("TenantId"), Required("CompanyId"), accountId,
                Required("ExternalAccountId"), Required("Institution"), minutes, new EtlSourceDefinition
                {
                    Kind = kind,
                    Location = location,
                    FilePattern = "*.csv",
                    Username = remote ? Required("Username") : null,
                    SecretRef = secretRef,
                    HostKeySha256Fingerprint = remote ? Required("HostKeySha256Fingerprint") : null
                }, section["ExpectedName"]));
        }
        return feeds.ToArray();
    }
}

internal sealed record StatementPickupStatus(string Schedule, string Owner, DateTimeOffset CheckedAt, string Outcome);

public sealed partial class BankFeedTransportService
{
    internal async Task RunPickupsAsync(StatementInbox inbox, IEnumerable<StatementPickup> schedules,
        DateTimeOffset now, ILogger logger, CancellationToken ct)
    {
        foreach (var feed in schedules)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var tenant = FundScopeTenantAuthority.Enter(feed.Tenant, feed.Owner);
                var account = await ResolvePickupAsync(feed, ct).ConfigureAwait(false);
                var scope = StatementInbox.Scope(account, feed.Tenant, feed.Company);
                await using var lease = await inbox.LockAsync(scope, ct).ConfigureAwait(false);
                var previous = await inbox.StatusAsync(scope, feed.Id, ct).ConfigureAwait(false);
                if (previous?.CheckedAt.AddMinutes(feed.Minutes) > now)
                    continue;
                string outcome;
                try
                {
                    outcome = await StageForReviewAsync(inbox, feed, scope, account, now, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Statement pickup {Id} failed ({Type}).", feed.Id, ex.GetType().Name);
                    outcome = "Pickup failed. Check source access, credentials and transport availability.";
                }
                await inbox.RecordStatusAsync(scope, new(feed.Id, feed.Owner, now, outcome), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Do not write source information into a scope whose ownership could not be established.
                logger.LogWarning("Statement pickup {Id} could not verify ownership or save progress ({Type}).", feed.Id, ex.GetType().Name);
            }
        }
    }

    private async Task<AccountSummaryDto> ResolvePickupAsync(StatementPickup feed, CancellationToken ct)
    {
        var account = await _fundAccountService.GetAccountAsync(feed.AccountId, ct).ConfigureAwait(false);
        if (account is not { IsActive: true, OperationalStatus: AccountOperationalStatusDto.Active, FundId: { } fund } ||
            fund == Guid.Empty || account.AccountId != feed.AccountId ||
            account.AccountType is not (AccountTypeDto.Bank or AccountTypeDto.Custody) ||
            feed.ExternalAccount != account.AccountCode || feed.Institution != StatementInbox.Institution(account) ||
            _tenancy is null || _profiles is null || (account.AccountType == AccountTypeDto.Bank && _statements is null))
            throw new UnauthorizedAccessException();
        var owner = await _tenancy.ResolveAsync(fund.ToString("D"), ct).ConfigureAwait(false);
        if (owner is null || !owner.IsHeldBy(feed.Tenant) || owner.CompanyId != feed.Company)
            throw new UnauthorizedAccessException();
        return account;
    }

    private async Task<string> StageForReviewAsync(StatementInbox inbox, StatementPickup feed, string scope,
        AccountSummaryDto account, DateTimeOffset now, CancellationToken ct)
    {
        var source = feed.Source;
        var reader = _sourceReaders.Single(reader => reader.Kind == source.Kind);
        var files = await reader.ListFilesAsync(source, ct).ConfigureAwait(false);
        var expected = feed.ExpectedName?.Replace("{yyyyMMdd}", now.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
        var errors = new HashSet<string>();
        var found = false;
        var added = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var stem = Path.GetFileNameWithoutExtension(file.Name);
            var separator = stem.LastIndexOf('.');
            if (separator <= 0 || !Sha256Digest.IsCanonical(stem[(separator + 1)..]))
            {
                errors.Add("Waiting for a completed CSV with a checksum.");
                continue;
            }
            var label = stem[..separator];
            if (expected is { Length: > 0 } && label != expected)
                continue;
            found = true;
            var digest = stem[(separator + 1)..];
            if (file.SizeBytes <= 0 || file.SizeBytes > StatementIngressLimits.Default.MaxDocumentBytes ||
                (source.Kind == EtlSourceKind.Local && new FileInfo(file.Path).LinkTarget is not null))
            {
                errors.Add("Empty, oversized or linked file refused.");
                continue;
            }
            var previous = await inbox.FileAsync(scope, feed.Id, label, ct).ConfigureAwait(false);
            if (previous is not null && previous.Id != digest)
            {
                errors.Add("A delivery changed. Review the correction under a new name and revision.");
                continue;
            }
            byte[] bytes;
            try
            {
                bytes = await ReadDeliveryAsync(reader, source, file, scope, feed.Id, digest, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                errors.Add("Incomplete, inaccessible or changed file. Verify the checksum and access.");
                continue;
            }
            if (previous is not null)
                continue;
            var bank = account.AccountType == AccountTypeDto.Bank;
            var profile = bank ? StatementBuiltInProfiles.BankCsvV1ProfileId : StatementMappingProfileRegistry.CanonicalCsvV1ProfileId;
            var parsed = await new CsvStatementConnector(_profiles!).ParseAsync(
                new(file.Name, bytes, profile, account.AccountCode) { ExpectedBankCurrency = bank ? account.BaseCurrency : null }, ct).ConfigureAwait(false);
            if (parsed.HasErrors || parsed.Records.Count == 0 ||
                !parsed.ColumnMappings.Any(m => m.CanonicalField == StatementCanonicalField.Account) ||
                parsed.Records.Any(r => r.Account != account.AccountCode ||
                (bank ? r.Currency != account.BaseCurrency : r.Kind != StatementRecordKind.Position || string.IsNullOrWhiteSpace(r.Currency))))
            {
                errors.Add("Review the account, currency and required statement columns.");
                continue;
            }
            if (scope != StatementInbox.Scope(await ResolvePickupAsync(feed, ct).ConfigureAwait(false), feed.Tenant, feed.Company))
                throw new UnauthorizedAccessException();
            var item = new StatementInboxItem(digest, label, source.Kind.ToString(), profile, now, feed.Id, feed.Owner,
                file.LastModifiedUtc, file.SizeBytes);
            if (await inbox.RetainAsync(scope, item, bytes, ct).ConfigureAwait(false))
                added++;
        }
        if (!found)
            errors.Add("Expected file missing.");
        return $"{added} new for review. " + string.Join(" ", errors);
    }

    private static async Task<byte[]> ReadDeliveryAsync(IEtlSourceReader reader, EtlSourceDefinition source,
        EtlRemoteFile file, string scope, string schedule, string digest, CancellationToken ct)
    {
        // Each schedule is serialized by the account lease. Reuse one fixed staging slot even if
        // the host exits during a download. Never post-process or delete the source file.
        var job = "statement-" + Sha256Digest.ComputeUtf8(scope + "/" + schedule);
        const string slot = "transfer.tmp";
        var staged = await reader.StageFileAsync(job, source, new EtlRemoteFile
        {
            Name = slot,
            Path = file.Path,
            SizeBytes = file.SizeBytes,
            LastModifiedUtc = file.LastModifiedUtc,
            ByteLimit = file.SizeBytes
        }, ct).ConfigureAwait(false);
        var info = new FileInfo(staged.StagedPath);
        try
        {
            if (staged.SizeBytes != file.SizeBytes || !Sha256Digest.FixedEquals(staged.ChecksumSha256, digest) ||
                info.Length != file.SizeBytes)
                throw new InvalidDataException("The downloaded file is incomplete.");
            var bytes = await File.ReadAllBytesAsync(staged.StagedPath, ct).ConfigureAwait(false);
            if (Sha256Digest.Compute(bytes) != digest)
                throw new InvalidDataException("The staged content changed.");
            return bytes;
        }
        finally
        {
            if (info.Name == slot && info.Directory?.Name == job && info.Directory.Parent?.Name == "staging" &&
                !string.Equals(info.FullName, file.Path, StringComparison.OrdinalIgnoreCase))
                info.Delete();
        }
    }
}

using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

internal sealed record RefreshOwner(string Tenant, string Company, string Actor);

/// <summary>
/// A daily read belongs to one explicit broker link and one user. Claim the day before
/// dispatch so a crash or a second host cannot repeat an uncertain read.
/// </summary>
internal sealed class BrokerageRefreshSchedule(BrokeragePortfolioSyncOptions options, IBrokerageRefreshSource source,
    IAccountQueryService? accounts, IFundProfileTenancyRegistry? tenancy, IUserAccountStore? users,
    IScopedAuthorizationService? grants, TimeProvider clock, ILogger<BrokerageRefreshSchedule> logger)
{
    private sealed record Schedule(Guid Revision, RefreshOwner Owner, DateTimeOffset UserCreatedAt,
        Guid FundId, WorkstationBrokerageAccountLinkDto Link, TimeOnly? UtcTime, DateTimeOffset ChangedAt,
        DateTimeOffset? AttemptedAt = null, string? Outcome = null);

    private string DirectoryPath => Path.Combine(options.RootDirectory, "daily-refresh");

    private string Location(RefreshOwner owner, Guid accountId) => Path.Combine(DirectoryPath,
        Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { owner.Tenant, owner.Company, accountId })) + ".json");

    private static async Task<Schedule?> ReadAsync(string path, CancellationToken ct) => File.Exists(path)
        ? JsonSerializer.Deserialize<Schedule>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false))
            ?? throw new InvalidDataException("The account schedule cannot be read.")
        : null;

    private static Task WriteAsync(string path, Schedule schedule, CancellationToken ct) =>
        AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(schedule), ct);

    private static Task<FileStream> LockAsync(string path, CancellationToken ct) =>
        CrossProcessFileLock.AcquireAsync(path + ".lock", TimeSpan.FromSeconds(5), ct);

    private static DateTimeOffset Today(DateTimeOffset now, TimeOnly time) =>
        new(DateOnly.FromDateTime(now.UtcDateTime).ToDateTime(time, DateTimeKind.Utc));

    private static bool SameOwner(Schedule record, RefreshOwner owner, Guid id) =>
        record.Owner.Tenant == owner.Tenant && record.Owner.Company == owner.Company && record.Link.FundAccountId == id;

    internal async Task<BrokerageRefreshStatus> DescribeAsync(RefreshOwner caller, WorkstationBrokerageAccountLinkDto link,
        CancellationToken ct)
    {
        var record = await ReadAsync(Location(caller, link.FundAccountId), ct).ConfigureAwait(false);
        if (record is null)
            return new(null, null, true, null, null, null, null);
        if (!SameOwner(record, caller, link.FundAccountId))
            throw new UnauthorizedAccessException();
        if (record.Link != link)
            return new(record.Revision, null, false, null, null, null, "Link changed. Review the replacement before scheduling.");
        var now = clock.GetUtcNow();
        DateTimeOffset? next = null;
        if (record.UtcTime is { } time)
        {
            next = Today(now, time);
            if (next < record.ChangedAt || record.AttemptedAt?.UtcDateTime.Date >= now.UtcDateTime.Date)
                next = next.Value.AddDays(1);
        }
        return new(record.Revision, record.UtcTime?.ToString("HH:mm", CultureInfo.InvariantCulture), true,
            record.Owner.Actor, next, record.AttemptedAt, record.Outcome);
    }

    internal async Task<AccountSummaryDto?> AccountAsync(Guid id, RefreshOwner owner, CancellationToken ct)
    {
        if (accounts is null || tenancy is null || id == Guid.Empty || string.IsNullOrWhiteSpace(owner.Actor) ||
            string.IsNullOrWhiteSpace(owner.Tenant) || string.IsNullOrWhiteSpace(owner.Company))
            return null;
        var account = await accounts.GetAccountAsync(id, ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        if (account is not { IsActive: true, OperationalStatus: AccountOperationalStatusDto.Active, FundId: { } fund } ||
            fund == Guid.Empty || account.AccountId != id || account.EffectiveFrom > now || account.EffectiveTo <= now ||
            account.AccountType is not (AccountTypeDto.Brokerage or AccountTypeDto.Custody or AccountTypeDto.Margin or AccountTypeDto.PrimeBroker))
            return null;
        var scoped = await tenancy.ResolveAsync(fund.ToString("D"), ct).ConfigureAwait(false);
        return scoped is not null && scoped.IsHeldBy(owner.Tenant) && scoped.CompanyId == owner.Company &&
            Guid.TryParse(scoped.FundProfileId, out var verified) && verified == fund ? account : null;
    }

    internal async Task<DateTimeOffset?> AuthorizedUserAsync(RefreshOwner caller, Guid accountId, CancellationToken ct)
    {
        if (users is null || string.IsNullOrWhiteSpace(caller.Actor) || string.IsNullOrWhiteSpace(caller.Company))
            return null;
        var matching = (await users.GetAccountsAsync(ct).ConfigureAwait(false))
            .Where(u => u.Username.Equals(caller.Actor, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matching is not [{ IsDisabled: false, PasswordResetRequired: false } user] || user.CompanyId != caller.Company ||
            user.CreatedAtUtc == default)
            return null;
        var rights = (UserPermission)user.PermissionMask;
        if (!rights.HasFlag(UserPermission.ViewTrades) ||
            (rights & (UserPermission.ExecuteTrades | UserPermission.ManageOrders)) == 0 ||
            (rights & (UserPermission.AdminMaintenance | UserPermission.ManageDirectLending)) == 0)
            return null;
        if (rights.HasFlag(UserPermission.AdminMaintenance))
            return user.CreatedAtUtc;
        var required = rights.HasFlag(UserPermission.ExecuteTrades) ? UserPermission.ExecuteTrades : UserPermission.ManageOrders;
        if (grants is null)
            return null;
        foreach (var permission in new[] { UserPermission.ViewTrades, required })
        {
            var decision = await grants.AuthorizeAsync(caller.Actor, permission, AccessScopeKindDto.Account,
                accountId, rights, ct).ConfigureAwait(false);
            if (!decision.IsAllowed)
                return null;
        }
        return user.CreatedAtUtc;
    }

    internal async Task<BrokerageRefreshStatus> ChangeAsync(RefreshOwner caller, Guid id, BrokerageRefreshChange change,
        CancellationToken ct)
    {
        var path = Location(caller, id);
        await using var lease = await LockAsync(path, ct).ConfigureAwait(false);
        var current = await ReadAsync(path, ct).ConfigureAwait(false);
        var account = await AccountAsync(id, caller, ct).ConfigureAwait(false);
        var link = await source.CurrentAsync(id, ct).ConfigureAwait(false);
        if (account?.FundId is not Guid fund || link is null || link.FundAccountId != id || change.LinkId == Guid.Empty ||
            !BrokeragePortfolioSyncService.MatchesLinkOwner(link, caller.Tenant, caller.Company) ||
            link.LinkId != change.LinkId || current?.Revision != change.ExpectedRevision ||
            (current is not null && !SameOwner(current, caller, id)))
            throw new InvalidOperationException("Check the current link and schedule before saving.");
        TimeOnly? time = null;
        DateTimeOffset created = default;
        if (change.UtcTime is { } value)
        {
            if (!TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                throw new ArgumentException("Use a UTC time in HH:mm format.");
            time = parsed;
            created = await AuthorizedUserAsync(caller, id, ct).ConfigureAwait(false) ?? throw new UnauthorizedAccessException();
        }
        // A manager with current write access can turn off a schedule after its original owner's access lapses.
        var same = current?.Link == link;
        await WriteAsync(path, new(Guid.NewGuid(), caller, created, fund, link, time, clock.GetUtcNow(),
            same ? current!.AttemptedAt : null, same ? current!.Outcome : null), ct).ConfigureAwait(false);
        return await DescribeAsync(caller, link, ct).ConfigureAwait(false);
    }

    internal async Task RunDueAsync(CancellationToken ct)
    {
        if (!Directory.Exists(DirectoryPath))
            return;
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var lease = await LockAsync(path, ct).ConfigureAwait(false);
                var record = await ReadAsync(path, ct).ConfigureAwait(false);
                if (record is not { UtcTime: { } time })
                    continue;
                var now = clock.GetUtcNow();
                var due = Today(now, time);
                if (due > now || due < record.ChangedAt || record.AttemptedAt?.UtcDateTime.Date >= now.UtcDateTime.Date)
                    continue;
                var id = record.Link.FundAccountId;
                if (path != Location(record.Owner, id) || record.Link.LinkId is null || record.Link.LinkId == Guid.Empty ||
                    record.UserCreatedAt == default || record.FundId == Guid.Empty)
                    throw new InvalidDataException("Invalid account schedule.");
                using var authority = FundScopeTenantAuthority.Enter(record.Owner.Tenant, "brokerage-refresh:" + record.Revision.ToString("N"));
                async Task<bool> Authorized(CancellationToken token) =>
                    BrokeragePortfolioSyncService.MatchesLinkOwner(record.Link, record.Owner.Tenant, record.Owner.Company) &&
                    (await AccountAsync(id, record.Owner, token).ConfigureAwait(false))?.FundId == record.FundId &&
                    await AuthorizedUserAsync(record.Owner, id, token).ConfigureAwait(false) == record.UserCreatedAt &&
                    await source.CurrentAsync(id, token).ConfigureAwait(false) == record.Link;
                var allowed = await Authorized(ct).ConfigureAwait(false);
                var claimed = record with
                {
                    AttemptedAt = now,
                    Revision = Guid.NewGuid(),
                    Outcome = allowed ? "Started. Completion unconfirmed." : "Blocked. Verify the owner, scope and active account link."
                };
                await WriteAsync(path, claimed, ct).ConfigureAwait(false);
                if (!allowed)
                    continue;
                var result = await source.RefreshAsync(record.Link, record.Owner.Tenant, record.Owner.Company, record.Owner.Actor,
                    Authorized, ct).ConfigureAwait(false);
                var outcome = result.FundAccountId == id && result.LinkId == record.Link.LinkId
                    ? result.Health.ToString() : "The active account link changed.";
                await WriteAsync(path, claimed with { Outcome = outcome }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("A daily account read could not be confirmed ({Failure}). Check the account schedule.", ex.GetType().Name);
            }
        }
    }
}

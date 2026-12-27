using FluentAssertions;
using Meridian.Application.SecurityMaster.CorporateActions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Storage;

/// <summary>
/// The lot read asks for retained book authority even though it only reads. Against the strict store, a
/// caller who holds nothing but the owning tenant can still use the preview, and another tenant cannot.
/// </summary>
[Trait("Category", "Integration")]
public sealed class CorporateActionImpactPreviewPostgresTests
{
    [LedgerDatabaseFact]
    public async Task StrictTenantReader_SeesItsLotsAndJournals_AndNoOtherTenants()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var registry = new PostgresFundProfileTenancyRegistry(database.Options);
        await registry.BindAsync("fund-alpha", "tenant-alpha", "company-alpha");
        await registry.BindAsync("fund-beta", "tenant-beta", "company-beta");
        var now = new DateTimeOffset(2026, 5, 15, 12, 0, 0, TimeSpan.Zero);
        var exDate = new DateOnly(2026, 5, 15);
        var security = Guid.NewGuid();
        var positionId = Guid.NewGuid();
        var alpha = await database.JournalStore.SaveLedgerBookAsync(new(Guid.NewGuid(), "fund-alpha", Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Alpha", "USD", now, now));
        var beta = await database.JournalStore.SaveLedgerBookAsync(alpha with { LedgerBookId = Guid.NewGuid(), FundProfileId = "fund-beta", DisplayName = "Beta" });
        foreach (var book in new[] { alpha, beta })
        {
            await database.JournalStore.SaveTaxLotAsync(new(Guid.NewGuid(), book.LedgerBookId, new("Investments", LedgerAccountType.Asset),
                "LOT-" + book.DisplayName, new(2026, 1, 5), 10m, 10m, 20m, "USD", now, now, SecurityId: security, BookPositionId: positionId));
            var period = await database.JournalStore.SavePeriodAsync(new(Guid.NewGuid(), book.LedgerBookId, 2026, 5, "May 2026",
                new(2026, 5, 1), new(2026, 5, 31), "Open", now, null, 0), 0);
            // One entry before the ex-date and one on it; only the second is in range.
            foreach (var effective in new[] { exDate.AddDays(-1), exDate })
            {
                var id = Guid.NewGuid();
                var description = $"{book.DisplayName} {effective:yyyy-MM-dd}";
                var journal = new JournalEntry(id, now, description,
                [
                    new(Guid.NewGuid(), id, now, new("Dividends receivable", LedgerAccountType.Asset), 24m, 0m, description, new(InstrumentId: security)),
                    new(Guid.NewGuid(), id, now, new("Dividend income", LedgerAccountType.Revenue), 0m, 24m, description),
                ], new(EffectiveDate: effective));
                await database.JournalStore.AppendAsync(new LedgerJournalEntryWrite(journal, book.LedgerBookId, period.PeriodId, LedgerBookId: book.LedgerBookId));
            }
        }

        var strict = new PostgresLedgerJournalStore(database.Options, new AmbientTenant(), TenantScopeEnforcementOptions.FailClosed);
        var accepted = Dividend(0.24m);
        var parent = Source(accepted, null) with { AcceptedCorporateActionId = accepted.CorpActId };
        var proposal = Source(Dividend(0.26m), parent.ProposalId);
        var operations = Substitute.For<ICorporateActionOperationsService>();
        operations.GetSourceProposalAsync(parent.ProposalId, Arg.Any<CancellationToken>()).Returns(parent);
        operations.GetSourceProposalAsync(proposal.ProposalId, Arg.Any<CancellationToken>()).Returns(proposal);
        operations.ListCasesAsync(default!, default!, default, default, default, default).ReturnsForAnyArgs([]);
        var securities = Substitute.For<ISecurityMasterQueryService>();
        securities.GetCorporateActionsAsync(security, Arg.Any<CancellationToken>()).Returns([accepted]);
        securities.GetByIdAsync(security, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(
            security, "Equity", SecurityStatusDto.Active, "Acme", "USD", default, default,
            [new(SecurityIdentifierKind.Ticker, "ACME", true, now.AddYears(-5))], [], 1, now, null));
        var positions = Substitute.For<IInstrumentPositionProjectionStore>();
        positions.GetAsOfAsync(default, default, default, default).ReturnsForAnyArgs(call => new InstrumentPositionProjectionSnapshot(security, [],
            [new BookPositionDto(positionId, security, Guid.NewGuid(), new AccountingBookContextDto(call.ArgAt<Guid>(1), "fund", Guid.NewGuid(),
                FundStructureNodeKindDto.Fund, "Fund", "USD", default, "policy", "v1"), BookPositionSides.Long, "Active", new(2026, 1, 5))], [], []));
        var service = new CorporateActionImpactPreviewService(operations, securities, positions, strict, registry,
            static (books, _) => Task.FromResult<IReadOnlySet<Guid>>(books.Select(static book => book.LedgerBookId).ToHashSet()),
            NullLogger<CorporateActionImpactPreviewService>.Instance);

        foreach (var (tenant, company, name) in new[] { ("tenant-alpha", "company-alpha", "Alpha"), ("tenant-beta", "company-beta", "Beta") })
        {
            using var authority = FundScopeTenantAuthority.Enter(tenant, "read-only preview");
            var preview = (await service.GetAsync(proposal.ProposalId, tenant, company))!;

            preview.Lots.Should().ContainSingle().Which.LotId.Should().Be("LOT-" + name);
            preview.Lots[0].CostBasis.Should().BeNull("a lot saved without acquisition evidence has no canonical cost");
            preview.SearchedBookCount.Should().Be(1);
            var journal = preview.Journals.Should().ContainSingle().Subject;
            journal.Description.Should().Be($"{name} 2026-05-15");
            journal.LinkReason.Should().Be(CorporateActionImpactLinkReasons.SecurityOnLine);
            journal.PeriodStatus.Should().Be("Open");
            preview.IsReadComplete.Should().BeTrue();
        }

        // A legacy lot with no security identity is reported to its owner only.
        await database.JournalStore.SaveTaxLotAsync(new(Guid.NewGuid(), alpha.LedgerBookId, new("Investments", LedgerAccountType.Asset, Symbol: "ACME"),
            "LEGACY", new(2026, 1, 5), 10m, 10m, 20m, "USD", now, now));
        foreach (var (tenant, company, reported) in new[] { ("tenant-alpha", "company-alpha", true), ("tenant-beta", "company-beta", false) })
        {
            using var authority = FundScopeTenantAuthority.Enter(tenant, "read-only preview");
            var preview = (await service.GetAsync(proposal.ProposalId, tenant, company))!;
            preview.Issues.Any(static issue => issue.Code == CorporateActionImpactIssueCodes.UnidentifiedLots).Should().Be(reported);
            preview.IsReadComplete.Should().Be(!reported);
        }

        // Nothing bought after the last date, and nothing closed before the first one, is reported.
        (await strict.ListUnidentifiedTaxLotGroupsAsync([alpha.LedgerBookId], exDate, new(2026, 1, 4))).Should().BeEmpty();
        (await strict.ListUnidentifiedTaxLotGroupsAsync([alpha.LedgerBookId], exDate, exDate)).Should().Equal(
            new LedgerUnidentifiedLotGroup(alpha.LedgerBookId, "ACME", null));

        CorporateActionDto Dividend(decimal amount) => new(Guid.NewGuid(), security, CorporateActionEventTypes.Dividend, exDate, null, amount, "USD",
            null, null, null, null, null, null, null);
        CorporateActionSourceProposalDto Source(CorporateActionDto action, Guid? parentId) => new(Guid.NewGuid(), security,
            new CorporateActionProviderEventIdentityDto("provider-a", "event-1", "v1", now), action, action.PayloadSchemaVersion, "fingerprint",
            CorporateActionSourceProposalStates.Observed, 1, parentId, null, null, "ingest", now, now);
    }

    private sealed class AmbientTenant : IFundScopeTenantAccessor
    {
        public string? ResolveCallerTenant() => FundScopeTenantAuthority.CurrentTenantId;
    }
}

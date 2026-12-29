using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingSystem;
using Meridian.ProviderSdk.AccountingSystem;

namespace Meridian.Tests.Ui;

public sealed class ExternalGlReviewHistoryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "meridian-gl-history-" + Guid.NewGuid().ToString("N"));
    private readonly ReviewProvider _provider = new();
    private readonly ExternalGlReviewScope _scope = new("synthetic", "fund", Guid.NewGuid(), "tenant", "company");

    private AccountingSystemIntegrationService Service()
        => new([_provider], stateStore: new AccountingSystemIntegrationStateStore(_directory));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task History_BindsSubCentLineChangesEvenWhenAccountAndReceiptTotalsAreUnchanged()
    {
        var service = Service();
        var request = _provider.Request(_scope);
        var at = DateTimeOffset.UtcNow;
        var split = 50.001m;
        _provider.Transform = detail =>
        {
            var journal = detail.JournalEntries.Single();
            var debit = journal.Lines[0];
            var lines = new[] { debit with { Debit = split },
                debit with { ExternalLineId = "split", Debit = debit.Debit - split }, journal.Lines[1] };
            return detail with
            {
                Summary = detail.Summary with { ImportedAtUtc = at },
                JournalEntries = [journal with { Lines = lines }]
            };
        };

        var original = await service.ImportAsync(request);
        split = 50.002m;
        var revised = await service.ImportAsync(request);
        revised.Summary.JournalCoverage.Should().Be(original.Summary.JournalCoverage);
        revised.Summary.ContentHash.Should().NotBe(original.Summary.ContentHash);
        (await service.ImportAsync(request)).Summary.ContentHash.Should().Be(revised.Summary.ContentHash);
    }

    [Fact]
    public async Task History_PreservesEarlierContentByRevisionAfterProviderReusesAnIdentifier()
    {
        var service = Service();
        var request = _provider.Request(_scope);
        var first = await service.ImportAsync(request);
        var revision = service.ReviewHistory(_scope).Revisions.Single();
        _provider.Amount++;
        var next = await service.ImportAsync(request);
        first.Summary.ImportId.Should().Be(next.Summary.ImportId);
        next.Summary.ContentHash.Should().NotBe(first.Summary.ContentHash);
        await service.ImportAsync(request with { PersistPreview = false });
        var restarted = Service();
        var history = restarted.ReviewHistory(_scope, limit: 1);
        history.Total.Should().Be(2);
        history.Revisions.Single().Sequence.Should().Be(2);
        restarted.ReviewHistory(_scope, offset: 1).Revisions.Should().ContainSingle().Which.Should().Be(revision);
        restarted.ReviewHistory(_scope, start: request.PeriodEnd!.Value.AddDays(1)).Total.Should().Be(0);
        restarted.ReviewRevision(_scope, revision.RevisionId)!.Import.Should().BeEquivalentTo(first);
        foreach (var other in new[]
        {
            _scope with { TenantId = "other" }, _scope with { CompanyId = "other" },
            _scope with { FundProfileId = "other" }, _scope with { LedgerBookId = Guid.NewGuid() },
            _scope with { ProviderId = "other" }
        })
            restarted.ReviewRevision(other, revision.RevisionId).Should().BeNull();
        _provider.Calls.Should().Be(3, "retained reads must not call the provider");
    }

    [Fact]
    public async Task History_RefusesChangedConnectionAndSeparatesProviderCompaniesWithoutStoringMetadata()
    {
        var service = Service();
        await service.ImportAsync(_provider.Request(_scope));
        var first = service.ReviewHistory(_scope).Revisions.Single();
        _provider.ExternalCompany = "external-b";
        await service.ImportAsync(_provider.Request(_scope));
        service.ReviewHistory(_scope, connectionId: first.ConnectionId).Revisions.Should().Equal(first);
        _provider.SwitchDuringRead = true;
        var read = () => service.ImportAsync(_provider.Request(_scope));
        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*company changed*");
        service.ReviewHistory(_scope).Total.Should().Be(2);
        foreach (var file in Directory.EnumerateFiles(_directory, "*.json", SearchOption.AllDirectories))
            File.ReadAllText(file).Should().NotContain("sensitive-provider-status").And.NotContain("external-b");
    }

    [Fact]
    public async Task History_RetainsMappingDraftAndRevisionWithOriginalEvidence()
    {
        var service = Service();
        var draft = new ExternalGlMappingProfileDto("profile", _scope.ProviderId, "Test mapping", DateTimeOffset.UtcNow,
            [], new Dictionary<string, string> { ["Cash"] = "100" });
        var request = new AccountingSystemMappingProfileUpsertRequestDto(draft, "maker", _scope.ProviderId,
            _scope.FundProfileId, _scope.LedgerBookId, EvidenceLinks: ["approval:review-1"],
            TenantId: _scope.TenantId, CompanyId: _scope.CompanyId);
        await service.UpsertMappingProfileAsync(request);
        var revision = service.ReviewHistory(_scope).Revisions.Single();
        await service.UpsertMappingProfileAsync(request with { Profile = draft with { DisplayName = "Revised" } });
        var retained = Service().ReviewRevision(_scope, revision.RevisionId)!;
        retained.Mapping!.DisplayName.Should().Be("Test mapping");
        retained.MappingEvidence.Should().Contain("approval:review-1");
        service.ReviewHistory(_scope).Total.Should().Be(2);
    }

    [Fact]
    public async Task History_MigratesLegacyOnlyOnSuccessfulWriteAndDetectsCorruptHistoricalDocuments()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "latest-imports.json");
        const string legacy = "{\"scope\":\"original\"}";
        await File.WriteAllTextAsync(path, legacy);
        var store = new AccountingSystemIntegrationStateStore(_directory);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var original = store.History<string>("latest-imports", _ => true, options).Single();
        File.ReadAllText(path).Should().Be(legacy);
        var cache = new ConcurrentDictionary<string, string>(store.Load<string>("latest-imports", options));
        await store.RetainAsync("latest-imports", cache, "scope", "second", options, default);
        await store.RetainAsync("latest-imports", cache, "scope", "second", options, default);
        store.History<string>("latest-imports", _ => true, options).Should().HaveCount(2).And.Contain(original);
        var old = Directory.GetFiles(Path.Combine(_directory, "revisions")).Single(file => File.ReadAllText(file).Contains("original"));
        await File.WriteAllTextAsync(old, "\"changed\"");
        var read = () => store.History<string>("latest-imports", _ => true, options, original.RevisionId);
        read.Should().Throw<InvalidOperationException>().WithMessage("*cannot be read*");
    }
}

/// <summary>Two-sided, no network or financial credentials. Used by review and multi-period tests.</summary>
internal sealed class ReviewProvider : IAccountingSystemProvider, IAccountingSystemConnectionMetadataProvider
{
    public string ProviderId => "synthetic";
    public string DisplayName => "Local GL";
    public AccountingSystemProviderCapabilities Capabilities { get; } = new(true, true, true, false, [])
    { JournalPopulationSource = "test:all-postings:v1" };
    public bool ProvideCoverage { get; set; } = true;
    public int Calls { get; private set; }
    public decimal Amount { get; set; } = 125.34m;
    public string ExternalCompany { get; set; } = "external-a";
    public bool SwitchDuringRead { get; set; }
    public DateOnly? FailOn { get; set; }
    public Func<AccountingSystemImportDetailDto, AccountingSystemImportDetailDto>? Transform { get; set; }

    public Task<AccountingSystemConnectionMetadataDto> GetConnectionMetadataAsync(CancellationToken ct = default)
        => Task.FromResult(new AccountingSystemConnectionMetadataDto(ProviderId, "test", ExternalCompany, "Example",
            true, false, null, "Test", "sensitive-provider-status", []));

    public AccountingSystemImportRequestDto Request(ExternalGlReviewScope scope)
        => new(ProviderId, scope.FundProfileId, scope.LedgerBookId, new(2026, 1, 1), new(2026, 1, 31),
            true, scope.TenantId, scope.CompanyId);

    public Task<AccountingSystemImportDetailDto> ImportAsync(AccountingSystemImportRequestDto request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Calls++;
        if (SwitchDuringRead)
            ExternalCompany = "replacement";
        if (FailOn is not null && FailOn == request.PeriodStart)
            throw new IOException("sensitive-provider-status");
        var start = request.PeriodStart!.Value;
        var end = request.PeriodEnd!.Value;
        var summary = new AccountingSystemImportSummaryDto("import", ProviderId, DisplayName,
            request.FundProfileId!, request.LedgerBookId, AccountingSystemImportStateDto.Previewed,
            start, end, DateTimeOffset.UtcNow, 2, 1, 2, ["test:statement"], []);
        var detail = new AccountingSystemImportDetailDto(summary,
            [new("100", "100", "Cash", "Asset", "USD", true), new("200", "200", "Capital", "Equity", "USD", true)],
            [new("journal-1", start, "Capital transfer", "USD", Amount, Amount,
                [new("one", "100", "100", "Cash", Amount, 0m, "USD"), new("two", "200", "200", "Capital", 0m, Amount, "USD")])],
            [new("100", "100", "Cash", "Asset", Amount, 0m, "USD", end),
                new("200", "200", "Capital", "Equity", 0m, Amount, "USD", end)]);
        detail = Transform?.Invoke(detail) ?? detail;
        return Task.FromResult(detail with
        {
            Summary = detail.Summary with
            {
                JournalCoverage = ProvideCoverage ? AccountingSystemJournalCoverageDto.FromRead(
                    Capabilities.JournalPopulationSource!, start, end, "USD", detail.JournalEntries) : null
            }
        });
    }
}

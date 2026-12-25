using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger.Exchange;

namespace Meridian.Tests.FinancialOperations.Exchange;

/// <summary>Journal import profiles as append-only revisions, and receipts, isolated per tenant, company and fund.</summary>
public sealed class JournalFileImportRegistryTests : IDisposable
{
    private static readonly JournalFileImportScope Scope = new("tenant-a", "company-a", "fund-a");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-journal-registry-" + Guid.NewGuid().ToString("N"));

    private static JournalFileImportProfileDto Profile(params JournalFileAccountMappingDto[] mappings) => new(
        "acme-gl", 99, "acme-gl", "je_id", "posting_date", "gl_account", JournalFileAmountConventionDto.DebitCreditColumns,
        ["yyyy-MM-dd"], mappings, DebitColumn: "debit", CreditColumn: "credit", CurrencyColumn: "ccy");

    [Fact]
    public async Task Revisions_AreNumberedByTheServer_AndEarlierOnesStayReadable()
    {
        var registry = new JournalFileImportRegistry(_root);
        var first = await registry.SaveProfileAsync(Scope, Profile(new JournalFileAccountMappingDto(" 1000 ", "Assets:Cash")), 0, "maker");
        var second = await registry.SaveProfileAsync(Scope, Profile(new("1000", "Assets:Cash"), new("1200", "Assets:Investments")), 1, "maker");

        // A new instance reads only what was retained on disk, as after a restart.
        var restarted = new JournalFileImportRegistry(_root);
        (first.Profile.Revision, second.Profile.Revision).Should().Be((1, 2));
        first.Profile.AccountMappings.Should().Equal(new JournalFileAccountMappingDto("1000", "Assets:Cash"));
        (await restarted.GetProfileAsync(Scope, "acme-gl"))!.ProfileFingerprint.Should().Be(second.ProfileFingerprint);
        (await restarted.GetProfileAsync(Scope, "acme-gl", 1))!.ProfileFingerprint.Should().Be(first.ProfileFingerprint);
        (await restarted.GetProfileAsync(Scope, "acme-gl", 3)).Should().BeNull();
        (await restarted.ListProfilesAsync(Scope)).Profiles.Should().ContainSingle().Which.Profile.Revision.Should().Be(2);
    }

    [Fact]
    public async Task SavingUnchangedContent_AddsNoRevision_AndAStaleChangeIsRefused()
    {
        var registry = new JournalFileImportRegistry(_root);
        await registry.SaveProfileAsync(Scope, Profile(new JournalFileAccountMappingDto("1000", "Assets:Cash")), 0, "maker");

        (await registry.SaveProfileAsync(Scope, Profile(new JournalFileAccountMappingDto("1000", "Assets:Cash")), 1, "other")).SavedBy.Should().Be("maker");
        await registry.SaveProfileAsync(Scope, Profile(new JournalFileAccountMappingDto("1000", "Assets:Bank")), 1, "maker");
        var stale = () => registry.SaveProfileAsync(Scope, Profile(new JournalFileAccountMappingDto("1000", "Assets:Broker")), 1, "other");

        await stale.Should().ThrowAsync<InvalidOperationException>().WithMessage("*revision 2*");
    }

    [Fact]
    public async Task ConcurrentSavesFromOneRevision_KeepExactlyOneChange()
    {
        await new JournalFileImportRegistry(_root).SaveProfileAsync(Scope, Profile(), 0, "maker");

        // Separate instances share only the files, as two host processes would.
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            try
            {
                await new JournalFileImportRegistry(_root).SaveProfileAsync(Scope, Profile(new JournalFileAccountMappingDto("1000", $"Assets:Cash{i}")), 1, "maker");
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }));

        outcomes.Count(saved => saved).Should().Be(1);
        (await new JournalFileImportRegistry(_root).GetProfileAsync(Scope, "acme-gl"))!.Profile.Revision.Should().Be(2);
    }

    [Fact]
    public async Task SourceNamespace_CannotChange_BecauseImportedJournalsWouldLookNew()
    {
        var registry = new JournalFileImportRegistry(_root);
        await registry.SaveProfileAsync(Scope, Profile(), 0, "maker");

        var rename = () => registry.SaveProfileAsync(Scope, Profile() with { SourceNamespace = "acme-ledger" }, 1, "maker");

        await rename.Should().ThrowAsync<InvalidOperationException>().WithMessage("*look new*");
    }

    [Theory]
    [InlineData("meridian.general-ledger.v1", "yyyy-MM-dd", "*reserved*")]
    [InlineData("general-ledger-v1", "yyyy-MM-dd", "*reserved*")]
    [InlineData("../escape", "yyyy-MM-dd", "*profile id*")]
    [InlineData("Upper", "yyyy-MM-dd", "*profile id*")]
    [InlineData("acme-gl", "MM/yyyy", "*day, a month and a year*")]
    public async Task UnusableProfiles_AreRefusedWhenSaved(string id, string dateFormat, string message)
    {
        var save = () => new JournalFileImportRegistry(_root).SaveProfileAsync(Scope, Profile() with { ProfileId = id, DateFormats = [dateFormat] }, 0, "maker");

        await save.Should().ThrowAsync<ArgumentException>().WithMessage(message);
        Directory.Exists(_root).Should().BeFalse("nothing is written for a refused profile");
    }

    [Theory]
    [InlineData("tenant-b", "company-a", "fund-a")]
    [InlineData("tenant-a", "company-b", "fund-a")]
    [InlineData("tenant-a", "company-a", "fund-b")]
    [InlineData(null, "tenant-a\ncompany-a", "fund-a")]
    public async Task AnotherScope_SeesNothing(string? tenant, string company, string fund)
    {
        var registry = new JournalFileImportRegistry(_root);
        await registry.SaveProfileAsync(Scope, Profile(), 0, "maker");

        var other = new JournalFileImportScope(tenant, company, fund);

        (await registry.GetProfileAsync(other, "acme-gl")).Should().BeNull();
        (await registry.ListProfilesAsync(other)).Profiles.Should().BeEmpty();
    }

    [Fact]
    public async Task AlteredHistory_IsNotOffered_AndIsReportedAsUnreadable()
    {
        var registry = new JournalFileImportRegistry(_root);
        await registry.SaveProfileAsync(Scope, Profile(new JournalFileAccountMappingDto("1000", "Assets:Cash")), 0, "maker");
        var file = Directory.GetFiles(_root, "p-acme-gl.json", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Replace("Assets:Cash", "Assets:Else"));

        var list = await registry.ListProfilesAsync(Scope);

        (list.Profiles.Count, list.Unreadable).Should().Be((0, 1));
        await FluentActions.Awaiting(() => registry.GetProfileAsync(Scope, "acme-gl")).Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData("[{\"profile\":")]
    [InlineData("[{}]")]
    [InlineData("[null]")]
    public async Task DamagedHistory_IsReported_WithoutHidingOtherProfiles(string content)
    {
        var registry = new JournalFileImportRegistry(_root);
        await registry.SaveProfileAsync(Scope, Profile(), 0, "maker");
        await registry.SaveProfileAsync(Scope, Profile() with { ProfileId = "other-gl" }, 0, "maker");
        await File.WriteAllTextAsync(Directory.GetFiles(_root, "p-acme-gl.json", SearchOption.AllDirectories).Single(), content);

        var list = await registry.ListProfilesAsync(Scope);

        (list.Profiles.Single().Profile.ProfileId, list.Unreadable).Should().Be(("other-gl", 1));
        await FluentActions.Awaiting(() => registry.GetProfileAsync(Scope, "acme-gl")).Should().ThrowAsync<InvalidDataException>();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}

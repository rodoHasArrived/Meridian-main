using FluentAssertions;
using Meridian.Application.SecurityMaster;

namespace Meridian.Tests.SecurityMaster;

/// <summary>Finding retained cash-flow calculations by the security version they used.</summary>
public sealed class SecurityCashFlowReceiptSearchTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cash-flow-search-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Search_ReturnsOnlyVerifiedReceiptsOfThatVersion_AndSaysWhenItIsIncomplete()
    {
        var store = new FileSecurityCashFlowReceiptStore(_directory);
        (await store.FindBySecurityVersionAsync(Guid.NewGuid(), 1, 10))!.Complete.Should().BeTrue("nothing has been retained");
        var receipt = SecurityCashFlowReceiptDiffTests.Synthetic(("2027-01-01", 25m, 0m));
        var used = await RetainAsync(3);
        await RetainAsync(4);

        var search = (await store.FindBySecurityVersionAsync(receipt.Security.SecurityId, 3, 10))!;

        search.Complete.Should().BeTrue();
        search.Matches.Should().ContainSingle().Which.ContentSha256.Should().Be(used);
        (await store.FindBySecurityVersionAsync(Guid.NewGuid(), 3, 10))!.Matches.Should().BeEmpty();
        (await store.FindBySecurityVersionAsync(receipt.Security.SecurityId, 3, 1))!.Complete.Should().BeFalse("one older receipt was not read");

        await File.AppendAllTextAsync(Path.Combine(_directory, used + ".json"), " tampered");
        var tampered = (await store.FindBySecurityVersionAsync(receipt.Security.SecurityId, 3, 10))!;
        tampered.Matches.Should().BeEmpty();
        tampered.Complete.Should().BeFalse();

        async Task<string> RetainAsync(long version)
        {
            var versioned = receipt with { Security = receipt.Security with { Version = version } };
            versioned = versioned with { ContentSha256 = SecurityMasterCashFlowService.ReceiptHash(versioned) };
            await store.RetainAsync(versioned);
            return versioned.ContentSha256;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}

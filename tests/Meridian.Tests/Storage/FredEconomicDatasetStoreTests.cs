using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.ReferenceRates;
using Meridian.Storage.Backfill;

namespace Meridian.Tests.Storage;

[Trait("Category", "Unit")]
public sealed class FredEconomicDatasetStoreTests
{
    private static readonly FredEconomicConnectorBinding Binding =
        new("connection-" + new string('a', 24), "runtime-" + new string('b', 24), "Production");
    [Fact]
    public async Task RetainedReceipts_AreImmutableScopedAndCorruptionFailsClosed()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-fred-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileFredEconomicDatasetStore(root);
            var first = await store.RetainAsync("tenant-a", "company-a", "operator-a", Dataset(5m), Binding);
            var same = await store.RetainAsync("tenant-a", "company-a", "operator-a", Dataset(5m), Binding);
            var next = await store.RetainAsync("tenant-a", "company-a", "operator-a", Dataset(4m), Binding);
            same.ReceiptSha256.Should().Be(first.ReceiptSha256);
            next.ReceiptSha256.Should().NotBe(first.ReceiptSha256);
            var rotated = await store.RetainAsync("tenant-a", "company-a", "operator-a", Dataset(5m),
                Binding with { RuntimeRevision = "runtime-" + new string('c', 24) });
            rotated.ReceiptSha256.Should().NotBe(first.ReceiptSha256);
            var concurrent = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
                new FileFredEconomicDatasetStore(root).RetainAsync("tenant-a", "company-a", "operator-a", Dataset(5m), Binding)));
            concurrent.Should().OnlyContain(item => item.ReceiptSha256 == first.ReceiptSha256);
            Func<Task> invalid = () => store.RetainAsync("tenant-a", "company-a", "operator-a", Dataset(5m),
                Binding with { RuntimeRevision = "" });
            await invalid.Should().ThrowAsync<ArgumentException>();
            (await store.ReadAsync("tenant-b", "company-a", first.ReceiptSha256)).Should().BeNull();
            (await store.ReadAsync("tenant-a", "company-b", first.ReceiptSha256)).Should().BeNull();
            var replay = await new FileFredEconomicDatasetStore(root).ReadAsync("tenant-a", "company-a", first.ReceiptSha256);
            replay!.Receipt.ConnectorRevision.Should().Be(Binding.RuntimeRevision);
            replay.Receipt.HasBoundConnector.Should().BeTrue();
            replay.Receipt.Connector.Should().Be(Binding);
            replay.Receipt.Dataset.Slices.Single().Observations.Single().Value.Should().Be(5m);
            var path = Directory.EnumerateFiles(root, first.ReceiptSha256 + ".json", SearchOption.AllDirectories).Single();
            await File.WriteAllTextAsync(path, "{}");
            Func<Task> read = () => store.ReadAsync("tenant-a", "company-a", first.ReceiptSha256);
            await read.Should().ThrowAsync<InvalidDataException>();
            Func<Task> retain = () => store.RetainAsync("tenant-a", "company-a", "operator-a", Dataset(5m), Binding);
            await retain.Should().ThrowAsync<InvalidDataException>();
            (await store.ReadAsync("tenant-a", "company-a", next.ReceiptSha256)).Should().NotBeNull();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static FredEconomicDataset Dataset(decimal value)
    {
        var from = new DateOnly(2020, 1, 1);
        var day = new DateOnly(2020, 2, 28);
        var raw = FormattableString.Invariant($"{{\"value\":\"{value}\"}}");
        var evidence = new FredEconomicEvidence(raw, Sha256Digest.ComputeUtf8(raw));
        return new(new("DFF", from, day, FredEconomicAcquisitionMode.HistoricalAsOf, day),
            new DateTimeOffset(2020, 3, 1, 0, 0, 0, TimeSpan.Zero),
            [new(day, day, 1, "Percent", "Daily", "Not Seasonally Adjusted",
                [new(from, day, day, value.ToString(System.Globalization.CultureInfo.InvariantCulture), value)],
                evidence, [evidence])]);
    }
}

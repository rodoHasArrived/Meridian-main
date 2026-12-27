using FluentAssertions;
using Meridian.Storage.Archival;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Xunit;

namespace Meridian.Tests.Reconciliation;

/// <summary>The one-pass duplicate lookup reports the same key as asking for each key in turn.</summary>
public sealed class RetainedDuplicateKeyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-duplicate-key-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task FindRetainedDuplicateKeyAsync_ReturnsTheFirstRetainedCandidateInRequestOrder()
    {
        var store = new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter());
        (await store.FindRetainedDuplicateKeyAsync(["key-a"])).Should().BeNull();
        foreach (var key in new[] { "key-a", "key-b", "key-c" })
        {
            await store.SaveImportAsync(new CanonicalStatementImport($"import-{key}", "synthetic", new DateOnly(2026, 6, 30),
                DateTimeOffset.UnixEpoch, "synthetic.csv", $"checksum-{key}", 0, 0)
            { DuplicateKey = key }, []);
        }

        string[][] requests =
        [
            ["key-a"], ["key-c", "key-a"], ["missing", "key-b", "key-a"], ["KEY-A", "missing"], ["missing"], []
        ];
        foreach (var request in requests)
        {
            string? expected = null;
            foreach (var key in request)
                expected ??= await store.ImportExistsByDuplicateKeyAsync(key) ? key : null;

            (await store.FindRetainedDuplicateKeyAsync(request)).Should().Be(expected);
        }
        (await store.FindRetainedDuplicateKeyAsync(["missing", "key-b", "key-a"])).Should().Be("key-b");
    }
}

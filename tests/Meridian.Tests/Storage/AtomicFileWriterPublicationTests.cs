using FluentAssertions;
using Meridian.Storage.Archival;
using Meridian.Tests.Infrastructure;
using Xunit;

namespace Meridian.Tests.Storage;

public sealed class AtomicFileWriterPublicationTests : TempDirectoryTestBase
{
    [Fact]
    public void PublishNew_AbsentDestination_PublishesTheBytesAndRemovesTheSource()
    {
        var source = Path.Combine(TestDataRoot, "run.staging");
        var destination = Path.Combine(TestDataRoot, "run.json");
        File.WriteAllText(source, "complete");

        AtomicFileWriter.PublishNew(source, destination);

        File.ReadAllText(destination).Should().Be("complete");
        File.Exists(source).Should().BeFalse();
    }

    [Fact]
    public void PublishNew_ExistingDestination_RefusesAndPreservesBothFiles()
    {
        var source = Path.Combine(TestDataRoot, "run.staging");
        var destination = Path.Combine(TestDataRoot, "run.json");
        File.WriteAllText(destination, "retained");
        File.WriteAllText(source, "replacement");

        var act = () => AtomicFileWriter.PublishNew(source, destination);

        act.Should().Throw<IOException>();
        File.ReadAllText(destination).Should().Be("retained");
        File.ReadAllText(source).Should().Be("replacement");
    }

    // File.Move(overwrite: false) checks then renames on Unix: in a local probe of 5,000 such
    // pairs, both moves succeeded 1,019 times. Every one of these pairs must have one winner.
    [Fact]
    public async Task PublishNew_ConcurrentPublishersOfOneName_ExactlyOneWinsAndItsBytesAreRetained()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        for (var pair = 0; pair < 300; pair++)
        {
            var destination = Path.Combine(TestDataRoot, $"run-{pair}.json");
            var sources = new[] { "first", "second" }
                .Select(name =>
                {
                    var path = Path.Combine(TestDataRoot, $"run-{pair}.{name}.staging");
                    File.WriteAllText(path, name);
                    return (Name: name, Path: path);
                })
                .ToArray();
            using var start = new Barrier(sources.Length);

            var outcomes = await Task.WhenAll(sources.Select(source => Task.Run(() =>
            {
                start.SignalAndWait(timeout.Token);
                try
                {
                    AtomicFileWriter.PublishNew(source.Path, destination);
                    return (source.Name, Published: true);
                }
                catch (IOException)
                {
                    return (source.Name, Published: false);
                }
            }, timeout.Token))).WaitAsync(timeout.Token);

            outcomes.Count(outcome => outcome.Published).Should().Be(1, $"pair {pair} publishes one name once");
            File.ReadAllText(destination).Should().Be(outcomes.Single(outcome => outcome.Published).Name);
            File.Exists(sources.Single(source => source.Name != outcomes.Single(o => o.Published).Name).Path)
                .Should().BeTrue("a refused publisher keeps its own staging file for the caller to discard");
        }
    }
}

using FluentAssertions;
using Meridian.Core.IO;
using Meridian.Tests.Infrastructure;

namespace Meridian.Tests.Storage;

public sealed class ExclusiveFilePublisherTests : TempDirectoryTestBase
{
    [Theory]
    [InlineData(null)]
    [InlineData(95)] // EOPNOTSUPP: a filesystem without hard links still serializes this process.
    public async Task PublishNew_AlignedWriters_AcceptsExactlyOneAndKeepsItsContent(int? linkErrno)
    {
        const int Writers = 4;
        for (var round = 0; round < 250; round++)
        {
            var destination = Path.Combine(TestDataRoot, $"record-{round}.json");
            using var gate = new Barrier(Writers);
            var won = await Task.WhenAll(Enumerable.Range(0, Writers).Select(writer => Task.Factory.StartNew(() =>
            {
                ExclusiveFilePublisher.LinkFaultInjector.Value = linkErrno;
                var staged = $"{destination}.{writer}.tmp";
                File.WriteAllText(staged, $"writer-{writer}");
                gate.SignalAndWait(TimeSpan.FromSeconds(10));
                try
                {
                    ExclusiveFilePublisher.PublishNew(staged, destination);
                    return true;
                }
                catch (IOException)
                {
                    File.Exists(staged).Should().BeTrue("a refused writer keeps its own copy");
                    return false;
                }
            }, TaskCreationOptions.LongRunning)));

            won.Count(value => value).Should().Be(1, "round {0} has one winner", round);
            (await File.ReadAllTextAsync(destination)).Should().Be($"writer-{Array.IndexOf(won, true)}");
        }
    }

    [Fact]
    public void PublishNew_FreePath_MovesTheFile()
    {
        var staged = Path.Combine(TestDataRoot, "staged é.tmp");
        var destination = Path.Combine(TestDataRoot, "record é.json");
        File.WriteAllText(staged, "content");

        ExclusiveFilePublisher.PublishNew(staged, destination);

        File.Exists(staged).Should().BeFalse();
        File.ReadAllText(destination).Should().Be("content");
    }

    [Fact]
    public void PublishNew_MissingSource_FailsAsAMoveWould()
    {
        var act = () => ExclusiveFilePublisher.PublishNew(
            Path.Combine(TestDataRoot, "absent.tmp"), Path.Combine(TestDataRoot, "record.json"));

        act.Should().Throw<FileNotFoundException>();
        Directory.GetFiles(TestDataRoot).Should().BeEmpty();
    }
}

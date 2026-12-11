using System.Text;
using FluentAssertions;
using Meridian.Storage.Archival;

namespace Meridian.Tests.Storage;

public sealed class CapturedReadStreamTests : IDisposable
{
    private const string TruncationMessage = "Synthetic captured input was truncated.";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"captured-read-{Guid.NewGuid():N}");

    public CapturedReadStreamTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_AppendedFileSuffix_StopsAtCapturedLength(bool useArrayOverload)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var path = Path.Combine(_root, "growing.log");
        await File.WriteAllTextAsync(path, "first\n", new UTF8Encoding(false), timeout.Token);
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
        using var captured = new CapturedReadStream(source, source.Length, TruncationMessage);
        await File.AppendAllTextAsync(path, "later\n", timeout.Token);
        var buffer = new byte[32];

        var read = useArrayOverload
            ? await captured.ReadAsync(buffer, 0, buffer.Length, timeout.Token).WaitAsync(timeout.Token)
            : await captured.ReadAsync(buffer.AsMemory(), timeout.Token).AsTask().WaitAsync(timeout.Token);

        Encoding.UTF8.GetString(buffer, 0, read).Should().Be("first\n");
        captured.Length.Should().Be(6);
        captured.Position.Should().Be(6);
        (await captured.ReadAsync(buffer.AsMemory(), timeout.Token)).Should().Be(0);
        (await File.ReadAllTextAsync(path, timeout.Token)).Should().Be("first\nlater\n");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_TruncatedCapturedFile_ThrowsInsteadOfAcceptingPrefix(bool asynchronous)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var path = Path.Combine(_root, "truncated.log");
        await File.WriteAllTextAsync(path, "complete", timeout.Token);
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
        using var captured = new CapturedReadStream(source, source.Length, TruncationMessage);
        using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            writer.SetLength(3);
        var buffer = new byte[16];

        var prefixLength = asynchronous
            ? await captured.ReadAsync(buffer.AsMemory(), timeout.Token)
            : captured.Read(buffer, 0, buffer.Length);
        prefixLength.Should().Be(3);
        Encoding.UTF8.GetString(buffer, 0, prefixLength).Should().Be("com");
        captured.Position.Should().Be(3);

        if (asynchronous)
        {
            Func<Task> readRemainder = () => captured.ReadAsync(buffer.AsMemory(), timeout.Token).AsTask().WaitAsync(timeout.Token);
            await readRemainder.Should().ThrowAsync<IOException>().WithMessage(TruncationMessage);
        }
        else
        {
            Func<int> readRemainder = () => captured.Read(buffer, 0, buffer.Length);
            readRemainder.Should().Throw<IOException>().WithMessage(TruncationMessage);
        }
    }

    [Fact]
    public async Task Read_EmptyBuffers_DoNotConsumeOrReportTruncation()
    {
        using var source = new MemoryStream("x"u8.ToArray());
        using var captured = new CapturedReadStream(source, 1, TruncationMessage);

        captured.Read(Array.Empty<byte>(), 0, 0).Should().Be(0);
        (await captured.ReadAsync(Memory<byte>.Empty)).Should().Be(0);
        captured.Position.Should().Be(0);
        source.Position.Should().Be(0);
        var buffer = new byte[1];
        captured.Read(buffer, 0, 1).Should().Be(1);
        buffer.Should().Equal((byte)'x');
        captured.Read(buffer, 0, 1).Should().Be(0);
    }

    [Fact]
    public async Task ReadAsync_CancelledWhileInnerReadIsPending_PropagatesCancellation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource();
        using var source = new WaitingReadStream();
        using var captured = new CapturedReadStream(source, 1, TruncationMessage);
        var pending = captured.ReadAsync(new byte[1].AsMemory(), cancellation.Token).AsTask();
        try
        {
            await source.ReadStarted.Task.WaitAsync(timeout.Token);
            await cancellation.CancelAsync();

            Func<Task> finish = () => pending.WaitAsync(timeout.Token);
            await finish.Should().ThrowAsync<OperationCanceledException>();
            captured.Position.Should().Be(0);
        }
        finally
        {
            await cancellation.CancelAsync();
        }
    }

    [Fact]
    public async Task ReadAsync_CancelledAtCapturedEnd_RemainsAnInterruption()
    {
        using var source = new MemoryStream();
        using var captured = new CapturedReadStream(source, 0, TruncationMessage);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        Func<Task> read = () => captured.ReadAsync(new byte[1].AsMemory(), cancellation.Token).AsTask();

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Dispose_DefaultOwnership_LeavesSourceAvailableToCaller()
    {
        using var source = new MemoryStream("retained"u8.ToArray());
        using (var captured = new CapturedReadStream(source, source.Length, TruncationMessage))
            captured.ReadByte().Should().Be((byte)'r');

        source.CanRead.Should().BeTrue();
        source.ReadByte().Should().Be((byte)'e');
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_OwnedSource_ClosesSource(bool asynchronous)
    {
        using var source = new MemoryStream("retained"u8.ToArray());
        var captured = new CapturedReadStream(source, source.Length, TruncationMessage, leaveOpen: false);

        if (asynchronous)
            await captured.DisposeAsync();
        else
            captured.Dispose();

        source.CanRead.Should().BeFalse();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class WaitingReadStream : Stream
    {
        internal TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 1;
        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

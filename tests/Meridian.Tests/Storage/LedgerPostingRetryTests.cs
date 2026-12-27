using FluentAssertions;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.Tests.Storage;

public sealed class LedgerPostingRetryTests
{
    [Theory]
    [InlineData(PostgresErrorCodes.SerializationFailure)]
    [InlineData(PostgresErrorCodes.DeadlockDetected)]
    public async Task TransientConflict_IsRepeatedUntilItSucceeds(string sqlState)
    {
        var attempts = 0;

        var result = await LedgerPostingRetry.RunAsync(
            _ => ++attempts < 3 ? throw Error(sqlState) : Task.FromResult("posted"), CancellationToken.None);

        result.Should().Be("posted");
        attempts.Should().Be(3);
    }

    [Fact]
    public async Task ConflictThatNeverClears_ReachesTheCallerUnchanged()
    {
        var attempts = 0;
        var error = Error(PostgresErrorCodes.SerializationFailure);

        var act = () => LedgerPostingRetry.RunAsync<bool>(_ => { attempts++; throw error; }, CancellationToken.None);

        (await act.Should().ThrowAsync<PostgresException>()).Which.Should().BeSameAs(error);
        attempts.Should().Be(LedgerPostingRetry.MaximumAttempts);
    }

    [Fact]
    public async Task OtherFailures_AreNotRepeated()
    {
        foreach (var error in new Exception[] { Error(PostgresErrorCodes.UniqueViolation), new LedgerValidationException("refused") })
        {
            var attempts = 0;
            var act = () => LedgerPostingRetry.RunAsync<bool>(_ => { attempts++; throw error; }, CancellationToken.None);

            (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(error);
            attempts.Should().Be(1);
        }
    }

    [Fact]
    public async Task Cancellation_StopsTheRepeats()
    {
        using var source = new CancellationTokenSource();
        var attempts = 0;

        var act = () => LedgerPostingRetry.RunAsync<bool>(_ =>
        {
            attempts++;
            source.Cancel();
            throw Error(PostgresErrorCodes.SerializationFailure);
        }, source.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        attempts.Should().Be(1);
    }

    private static PostgresException Error(string sqlState) => new("synthetic", "ERROR", "ERROR", sqlState);
}

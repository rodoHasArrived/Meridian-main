using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Services;
using Meridian.Contracts.Workstation;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Application.Services;

public sealed class RecoveryReceiptReaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-recovery-receipts-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task NoReceipts_MeansNeverRecordedAndUnproven_WhileAMissingRootIsUnavailable()
    {
        var status = await ReadAsync();
        status.Available.Should().BeTrue();
        status.LastBackup.Should().BeNull();
        status.LastDrill.Should().BeNull();
        status.RecoveryPoint.Should().Be(new RecoveryObjectiveDto(RecoveryObjectiveStateDto.Unproven));

        (await RecoveryReceiptReader.ReadAsync(Path.Combine(_root, "gone"), NullLogger.Instance)).Available.Should().BeFalse();
    }

    [Fact]
    public async Task ReadsTheLastBackupAndDrill_AndNeverRepeatsPathsOrErrors()
    {
        Write("a", "Backup", "passed", day: 1, backup: "2026-12-01T01:05:00Z");
        Write("b", "Backup", "failed", day: 3, extra: new() { ["error"] = "secret failure", ["backupPath"] = "/mnt/secret-backups" });
        Write("c", "Drill", "passed", day: 2, backup: "2026-11-20T01:05:00Z");

        var status = await ReadAsync();
        status.LastBackup!.CompletedAtUtc.Should().Be(new DateTimeOffset(2026, 12, 1, 1, 5, 0, TimeSpan.Zero), "the drill restored a kept backup and made none");
        status.LastBackupFailedAtUtc.Should().Be(new DateTimeOffset(2026, 12, 3, 2, 0, 0, TimeSpan.Zero));
        status.LastDrill!.Passed.Should().BeTrue();
        status.RecoveryTime.State.Should().Be(RecoveryObjectiveStateDto.Unproven);
        JsonSerializer.Serialize(status).Should().NotContain("secret").And.NotContain(_root);
    }

    [Fact]
    public async Task ObjectivesComeOnlyFromAnEvaluatedCopyOfTheLastDrill()
    {
        Write("old", "Drill", "passed", day: 1, extra: Evaluated(60, "proven", 100, "proven"));
        Write("new", "Drill", "passed", day: 2);
        (await ReadAsync()).RecoveryPoint.State.Should().Be(RecoveryObjectiveStateDto.Unproven, "an older drill does not prove the latest one");

        // Same drill, saved again by the validator.
        Write("new-evaluated", "Drill", "passed", day: 2, extra: Evaluated(120, "proven", 9000, "breached"));
        var status = await ReadAsync();
        status.RecoveryPoint.Should().Be(new RecoveryObjectiveDto(RecoveryObjectiveStateDto.Proven, 120, 3600));
        status.RecoveryTime.Should().Be(new RecoveryObjectiveDto(RecoveryObjectiveStateDto.Breached, 9000, 7200));
    }

    [Fact]
    public async Task AReceiptThatContradictsItselfProvesNothing_AndDamagedFilesAreCounted()
    {
        Write("drill", "Drill", "passed", day: 1, extra: Evaluated(9999, "proven", 100, "breached"));
        File.WriteAllText(Path.Combine(_root, RecoveryReceiptReader.FolderName, "damaged.json"), "{");
        File.WriteAllText(Path.Combine(_root, RecoveryReceiptReader.FolderName, "other.json"), """{"schemaVersion":1,"mode":"Backup"}""");
        var status = await ReadAsync();
        status.RecoveryPoint.State.Should().Be(RecoveryObjectiveStateDto.Unproven);
        status.RecoveryTime.State.Should().Be(RecoveryObjectiveStateDto.Unproven);
        status.UnreadableReceipts.Should().Be(2);
    }

    private Task<RecoveryStatusDto> ReadAsync() => RecoveryReceiptReader.ReadAsync(_root, NullLogger.Instance);

    private static Dictionary<string, object?> Evaluated(double rpo, string rpoStatus, double rto, string rtoStatus) => new()
    {
        ["rpoStatus"] = rpoStatus,
        ["measuredRpoSeconds"] = rpo,
        ["effectiveMaximumRpoSeconds"] = 3600,
        ["rtoStatus"] = rtoStatus,
        ["measuredRtoSeconds"] = rto,
        ["effectiveMaximumRtoSeconds"] = 7200
    };

    private void Write(string name, string mode, string status, int day, string? backup = null, Dictionary<string, object?>? extra = null)
    {
        var receipt = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 2,
            ["mode"] = mode,
            ["status"] = status,
            ["startedAtUtc"] = $"2026-12-0{day}T01:00:00.0000000+00:00",
            ["completedAtUtc"] = $"2026-12-0{day}T02:00:00.0000000+00:00",
            ["backupCompletedAtUtc"] = backup,
            ["rpoStatus"] = "unproven",
            ["rtoStatus"] = "unproven"
        };
        foreach (var (key, value) in extra ?? [])
            receipt[key] = value;
        var folder = Directory.CreateDirectory(Path.Combine(_root, RecoveryReceiptReader.FolderName)).FullName;
        File.WriteAllText(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(receipt));
    }
}

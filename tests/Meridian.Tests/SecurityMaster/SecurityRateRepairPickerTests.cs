using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Tests.Ui;
using Microsoft.AspNetCore.TestHost;
using Npgsql;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class SecurityRateRepairPickerTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    private static SecurityRateRepairManifest Manifest(int index, int size, string company, string tenant = "picker")
    {
        var items = Enumerable.Range(1, size).Select(i => new SecurityRateRepairFrozenItem(
            Guid.NewGuid(), i, $"Synthetic CD {i}", "CertificateOfDeposit", "5.25")).ToArray();
        var created = DateTimeOffset.UnixEpoch.AddDays(20000).AddSeconds(index).AddTicks(7);
        var request = new CreateSecurityRateRepairBatchRequest(Guid.NewGuid(),
            new(Guid.NewGuid(), Guid.NewGuid(), "synthetic-fund", Guid.NewGuid().ToString("D")),
            new($"synthetic-vendor-{index}", "assetSpecificTerms.couponRate", "v1", "AnnualRate"),
            items.Select(i => new SecurityRateRepairSelectionDto(i.SecurityId, i.BaseVersion)).ToArray(),
            "Percent", created, "ev-0123456789abcdef0123456789abcdef", "Vendor definition.", true);
        return new(tenant, company, "maker", created, new string('a', 64), new string('b', 64), request, items);
    }

    [SecurityMasterDatabaseFact]
    public async Task PickerMatchesRetainedListAcrossCompanies()
    {
        var store = new PostgresSecurityRateRepairStore(fixture.Options);
        var service = SecurityRateRepairEndpointsTests.Service(store);
        var output = Environment.GetEnvironmentVariable("MERIDIAN_PICKER_OUTPUT");
        var actor = new SecurityRateRepairActor("picker", "company-test", "maker", true);
        var oldest = Manifest(0, 1, "company-test");
        await store.CreateAsync(oldest);
        await store.CreateAsync(Manifest(201, 1, "company-test", "foreign"));
        for (int i = 1; i <= 200; i++)
            await store.CreateAsync(Manifest(i, output is null ? 1 : 500, i % 4 == 0 ? "company-test" : $"company-{i % 4}"));

        var retained = await service.ListAsync(actor);
        var summaries = await service.ListSummariesAsync(actor);
        summaries.Should().Equal(retained.Select(b => new SecurityRateRepairSummaryDto(
            b.BatchId, b.CreatedAtUtc, b.Cohort.SourceSystem, b.Items.Count)));
        summaries.Should().HaveCount(50);
        summaries.First().SourceSystem.Should().Be("synthetic-vendor-200");
        summaries.Last().SourceSystem.Should().Be("synthetic-vendor-4");
        (await service.ListSummariesAsync(actor with { CompanyId = "absent" })).Should().BeEmpty();
        var detail = await service.GetAsync(oldest.Request.RequestId, actor);
        detail!.EvidenceSha256.Should().Be(oldest.EvidenceSha256);
        detail.EvidenceId.Should().Be(oldest.Request.EvidenceId);
        detail.Items.Single().RawValue.Should().Be("5.25");
        (await service.GetAsync(oldest.Request.RequestId, actor with { CompanyId = "company-1" })).Should().BeNull();
        if (output is null)
            return;

        Directory.CreateDirectory(output);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await MeasureQueryAsync(connection, store.ListSql, "full", output, json);
        await MeasureQueryAsync(connection, store.SummarySql, "summary", output, json);
        await using var app = await SecurityRateRepairEndpointsTests.AppAsync(service, UserPermission.ViewSecurityMaster, actor.TenantId);
        using var client = app.GetTestClient();
        await File.WriteAllTextAsync(Path.Combine(output, "runs.jsonl"), "");
        for (int run = 0; run < 7; run++)
        {
            foreach (var summary in run % 2 == 0 ? new[] { false, true } : new[] { true, false })
            {
                var name = summary ? "summary" : "full";
                var timer = Stopwatch.StartNew();
                var body = await client.GetByteArrayAsync("/api/security-master/rate-repairs" + (summary ? "?summary=true" : ""));
                var elapsed = timer.Elapsed.TotalMilliseconds;
                await File.AppendAllTextAsync(Path.Combine(output, "runs.jsonl"),
                    JsonSerializer.Serialize(new { name, run, elapsed, length = body.Length }) + "\n");
                if (run == 0)
                    await File.WriteAllBytesAsync(Path.Combine(output, name + ".json"), body);
            }
        }
    }

    private static async Task MeasureQueryAsync(NpgsqlConnection connection, string sql, string name,
        string output, JsonSerializerOptions json)
    {
        await using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("tenant", "picker");
        command.Parameters.AddWithValue("company", "company-test");
        command.CommandText = "explain (analyze, buffers, format json) " + sql;
        await File.WriteAllTextAsync(Path.Combine(output, name + "-plan.json"), (string)(await command.ExecuteScalarAsync())!);
        command.CommandText = sql;
        var timer = Stopwatch.StartNew();
        await using var reader = await command.ExecuteReaderAsync();
        long payload = 0, allocations = 0;
        while (await reader.ReadAsync())
        {
            // Npgsql binary fields, excluding protocol framing. Isolate synchronous JSON parsing
            // from transport, string decoding, async continuations and DTO construction.
            if (name == "full")
            {
                var manifest = reader.GetString(0);
                var progress = reader.GetString(2);
                payload += Encoding.UTF8.GetByteCount(manifest) + sizeof(long) + Encoding.UTF8.GetByteCount(progress);
                timer.Stop();
                var before = GC.GetAllocatedBytesForCurrentThread();
                _ = JsonSerializer.Deserialize<SecurityRateRepairManifest>(manifest, json);
                _ = JsonSerializer.Deserialize<SecurityRateRepairProgress[]>(progress, json);
                allocations += GC.GetAllocatedBytesForCurrentThread() - before;
                timer.Start();
            }
            else
            {
                payload += 16 + Encoding.UTF8.GetByteCount(reader.GetString(1)) + Encoding.UTF8.GetByteCount(reader.GetString(2))
                    + sizeof(int) + sizeof(bool);
            }
        }
        await File.WriteAllTextAsync(Path.Combine(output, name + "-query.json"),
            JsonSerializer.Serialize(new { payload, allocations, durationMs = timer.Elapsed.TotalMilliseconds }));
    }

    [SecurityMasterDatabaseFact]
    public async Task IncompleteProgressCannotLookLikeACompleteBatch()
    {
        var store = new PostgresSecurityRateRepairStore(fixture.Options);
        var service = SecurityRateRepairEndpointsTests.Service(store);
        var actor = new SecurityRateRepairActor("incomplete", "company", "maker", true);
        var manifest = Manifest(1, 2, "company", actor.TenantId);
        await store.CreateAsync(manifest);
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            update {fixture.Options.Schema}.security_rate_repair_state
            set state_json = state_json || state_json where batch_id = @id
            """;
        command.Parameters.AddWithValue("id", manifest.Request.RequestId);
        await command.ExecuteNonQueryAsync();
        await AssertIncompleteAsync();
        command.CommandText = $"""
            update {fixture.Options.Schema}.security_rate_repair_state
            set state_json = jsonb_build_array(state_json -> 0) where batch_id = @id
            """;
        await command.ExecuteNonQueryAsync();
        await AssertIncompleteAsync();

        async Task AssertIncompleteAsync()
        {
            await service.Invoking(s => s.ListAsync(actor)).Should().ThrowAsync<InvalidOperationException>();
            await service.Invoking(s => s.ListSummariesAsync(actor)).Should().ThrowAsync<InvalidOperationException>();
        }
    }
}

using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Instruments.AssetOperations;
using Meridian.Storage.AssetOperations;
using Meridian.TestSupport;
using Npgsql;

namespace Meridian.Tests.AssetOperations;

public sealed class InMemoryInstrumentPositionProjectionStoreTests
{
    [Fact]
    public Task SameDayEconomicStateRevision_MatchSharedHistoryContract()
        => AssertSameDayEconomicStateRevisionAsync(new InMemoryAssetOperationsProjectionStore());

    internal static async Task AssertSameDayEconomicStateRevisionAsync(IInstrumentPositionProjectionStore store)
    {
        var initial = InstrumentPositionProjectionFixture.CreateStrict();
        await store.UpsertAsync(initial.Role, initial.Position, initial.State, 0,
            InstrumentPositionProjectionFixture.Approval);
        var advanced = InstrumentPositionProjectionFixture.AdvanceStrict(initial);
        var source = advanced.State.SourceEvent! with { EffectiveDate = initial.State.AsOfDate };
        var lineage = advanced.State.ProjectionLineage! with
        {
            ProjectionAsOfDate = initial.State.AsOfDate,
            TriggerEvent = source
        };
        var revisedState = advanced.State with
        {
            AsOfDate = initial.State.AsOfDate,
            SourceEvent = source,
            ProjectionLineage = lineage
        };
        var revisedPosition = advanced.Position with
        {
            CurrentEconomicState = revisedState,
            ProjectionLineage = lineage
        };
        await store.UpsertAsync(advanced.Role, revisedPosition, revisedState, initial.Position.Version,
            InstrumentPositionProjectionFixture.Approval);

        var bookId = initial.Position.BookContext.LedgerBookId;
        var previousDay = await store.GetAsOfAsync(initial.Position.SecurityId, bookId, initial.State.AsOfDate.AddDays(-1));
        previousDay.PositionEconomicStates.Should().BeEmpty();
        var sameDay = await store.GetAsOfAsync(initial.Position.SecurityId, bookId, initial.State.AsOfDate);
        sameDay.PositionEconomicStates.Should().HaveCount(2);
        sameDay.BookPositions.Should().ContainSingle().Which.CurrentEconomicState!.EconomicStateId
            .Should().Be(revisedState.EconomicStateId);
        var book = await store.GetBookAsync(bookId, initial.State.AsOfDate);
        book.Should().ContainSingle().Which.BookPositions.Should().ContainSingle().Which.CurrentEconomicState!.EconomicStateId
            .Should().Be(revisedState.EconomicStateId);
        var current = await store.GetSecurityAsync(initial.Position.SecurityId);
        current.PositionEconomicStates.Should().HaveCount(2);
        current.BookPositions.Should().ContainSingle().Which.CurrentEconomicState!.EconomicStateId
            .Should().Be(revisedState.EconomicStateId);
    }

    [Fact]
    public Task RoleAndPositionTransitions_MatchSharedContract()
        => AssertRoleAndPositionTransitionsAsync(new InMemoryAssetOperationsProjectionStore());

    internal static async Task AssertRoleAndPositionTransitionsAsync(IInstrumentPositionProjectionStore store)
    {
        var initial = InstrumentPositionProjectionFixture.CreateStrict();
        await store.UpsertAsync(initial.Role, initial.Position, initial.State, 0,
            InstrumentPositionProjectionFixture.Approval);
        var advanced = InstrumentPositionProjectionFixture.AdvanceStrict(initial);

        var skippedRole = () => store.UpsertAsync(initial.Role with { Version = initial.Role.Version + 2 },
            advanced.Position, advanced.State, initial.Position.Version, InstrumentPositionProjectionFixture.Approval);
        await skippedRole.Should().ThrowAsync<InvalidOperationException>().WithMessage("*stale*");

        var changedRole = () => store.UpsertAsync(initial.Role with
        {
            RoleKind = initial.Role.RoleKind + "-different",
            Version = initial.Role.Version + 1
        }, advanced.Position, advanced.State, initial.Position.Version, InstrumentPositionProjectionFixture.Approval);
        await changedRole.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot change*");

        var skippedPosition = () => store.UpsertAsync(initial.Role, advanced.Position with
        {
            Version = advanced.Position.Version + 1,
            CurrentEconomicState = null
        }, null, initial.Position.Version, InstrumentPositionProjectionFixture.Approval);
        await skippedPosition.Should().ThrowAsync<InvalidOperationException>().WithMessage("*stale*");
        (await store.GetBookPositionAsync(initial.Position.PositionId))!.Version.Should().Be(initial.Position.Version);

        var saved = await store.UpsertAsync(advanced.Role, advanced.Position, advanced.State,
            initial.Position.Version, InstrumentPositionProjectionFixture.Approval);
        saved.Version.Should().Be(2);
        var bookId = initial.Position.BookContext.LedgerBookId;
        var before = await store.GetAsOfAsync(initial.Position.SecurityId, bookId, new DateOnly(2026, 5, 1));
        before.BookPositions.Should().ContainSingle().Which.CurrentEconomicState.Should().BeNull();
        before.ProjectionLineages.Should().BeEmpty();
        var atMay = await store.GetAsOfAsync(initial.Position.SecurityId, bookId, new DateOnly(2026, 5, 31));
        atMay.BookPositions.Should().ContainSingle().Which.CurrentEconomicState.Should().BeEquivalentTo(initial.State);
        atMay.PositionEconomicStates.Should().ContainSingle().Which.EconomicStateId.Should().Be(initial.State.EconomicStateId);
        (await store.GetBookAsync(bookId, new DateOnly(2026, 5, 31))).Should().ContainSingle().Which.Should().BeEquivalentTo(atMay);
        var current = await store.GetSecurityAsync(initial.Position.SecurityId);
        current.BookPositions.Should().ContainSingle().Which.CurrentEconomicState.Should().BeEquivalentTo(advanced.State);
        current.PositionEconomicStates.Should().HaveCount(2);
        current.ProjectionLineages.Should().HaveCount(2);
    }

    [Fact]
    public Task SuccessiveStandaloneLineages_MatchSharedHistoryContract()
    {
        var store = new InMemoryAssetOperationsProjectionStore();
        return AssertStandaloneLineageHistoryAsync(store, store);
    }

    internal static async Task AssertStandaloneLineageHistoryAsync(
        IAssetOperationsProjectionStore writer,
        IInstrumentPositionProjectionStore reader)
    {
        var projection = InstrumentPositionProjectionFixture.Create();
        await writer.UpsertAsync(projection, InstrumentPositionProjectionFixture.Approval);
        var position = projection.BookPositions.Single();
        var source = position.ProjectionLineage!;
        var retained = new List<ProjectionLineageDto> { source };
        for (var i = 1; i <= 2; i++)
        {
            var date = source.ProjectionAsOfDate.AddDays(i);
            var lineage = source with
            {
                ProjectionRunId = Guid.NewGuid(),
                ProjectionAsOfDate = date,
                GeneratedAtUtc = source.GeneratedAtUtc.AddDays(i),
                TriggerEvent = source.TriggerEvent with { EventId = Guid.NewGuid(), EffectiveDate = date }
            };
            retained.Add(lineage);
            await reader.UpsertAsync(projection.InstrumentRoles.Single(), position with
            {
                Version = position.Version + i,
                CurrentEconomicState = null,
                ProjectionLineage = lineage
            }, null, position.Version + i - 1, InstrumentPositionProjectionFixture.Approval);
        }

        var snapshot = await reader.GetSecurityAsync(position.SecurityId);
        snapshot.ProjectionLineages.Should().BeEquivalentTo(retained);
        snapshot.BookPositions.Single().ProjectionLineage.Should().BeEquivalentTo(source,
            "a standalone preparation lineage must not replace the current economic state's provenance");
        var asOf = await reader.GetAsOfAsync(position.SecurityId, position.BookContext.LedgerBookId,
            retained[1].ProjectionAsOfDate);
        asOf.ProjectionLineages.Should().BeEquivalentTo(retained.Take(2));
        var book = await reader.GetBookAsync(position.BookContext.LedgerBookId, retained[1].ProjectionAsOfDate);
        book.Should().ContainSingle().Which.ProjectionLineages.Should().BeEquivalentTo(retained.Take(2));

        var conflicting = retained[1] with { ModelVersion = retained[1].ModelVersion + "-changed" };
        var write = () => reader.UpsertAsync(projection.InstrumentRoles.Single(), position with
        {
            Version = position.Version + 3,
            CurrentEconomicState = null,
            ProjectionLineage = conflicting
        }, null, position.Version + 2, InstrumentPositionProjectionFixture.Approval);
        await write.Should().ThrowAsync<InvalidOperationException>();
        (await reader.GetSecurityAsync(position.SecurityId)).ProjectionLineages.Should().BeEquivalentTo(retained);
    }

    [Fact]
    public Task EmptySubjectIdentity_MatchesSharedContract()
        => AssertEmptySubjectRejectedAsync(new InMemoryAssetOperationsProjectionStore());

    internal static async Task AssertEmptySubjectRejectedAsync(IAssetOperationsProjectionStore store)
    {
        var original = InstrumentPositionProjectionFixture.Create();
        var invalid = original with
        {
            Subject = original.Subject with { SecurityId = Guid.Empty },
            InstrumentRoles = [],
            BookPositions = [],
            PositionEconomicStates = [],
            ProjectionLineages = []
        };
        var write = () => store.UpsertAsync(invalid, InstrumentPositionProjectionFixture.Approval);
        await write.Should().ThrowAsync<ArgumentException>().WithParameterName("projection");
        (await store.GetAsync(Guid.Empty)).Should().BeNull();
    }

    [Fact]
    public Task ChangedLineagePayload_MatchesSharedContract()
        => AssertChangedLineageRejectedAsync(new InMemoryAssetOperationsProjectionStore());

    [Fact]
    public Task EquivalentDecimalStateReplay_MatchesSharedContract()
        => AssertEquivalentDecimalStateReplayAsync(new InMemoryAssetOperationsProjectionStore());

    internal static async Task AssertEquivalentDecimalStateReplayAsync(IAssetOperationsProjectionStore store)
    {
        var projection = InstrumentPositionProjectionFixture.Create();
        await store.UpsertAsync(projection, InstrumentPositionProjectionFixture.Approval);
        var state = projection.PositionEconomicStates.Single();
        await store.UpsertAsync(projection with
        {
            InstrumentRoles = [],
            BookPositions = [],
            PositionEconomicStates = [state with { CurrentFactor = state.CurrentFactor * 1.0m }],
            ProjectionLineages = []
        }, InstrumentPositionProjectionFixture.Approval);
        (await store.GetAsync(projection.Subject.SecurityId))!.PositionEconomicStates.Should().ContainSingle();
    }

    internal static async Task AssertChangedLineageRejectedAsync(IAssetOperationsProjectionStore store)
    {
        var projection = InstrumentPositionProjectionFixture.Create();
        await store.UpsertAsync(projection, InstrumentPositionProjectionFixture.Approval);
        var original = projection.ProjectionLineages.Single();
        var changed = original with { ModelVersion = original.ModelVersion + "-changed" };
        var replacement = projection with
        {
            InstrumentRoles = [],
            BookPositions = [],
            PositionEconomicStates = [],
            ProjectionLineages = [changed]
        };
        var write = () => store.UpsertAsync(replacement, InstrumentPositionProjectionFixture.Approval);
        await write.Should().ThrowAsync<InvalidOperationException>();
        var retained = await store.GetAsync(projection.Subject.SecurityId);
        retained!.ProjectionLineages.Should().ContainSingle()
            .Which.ModelVersion.Should().Be(original.ModelVersion);
    }

    [Fact]
    public Task CompatibilityStateVersions_MatchSharedContract()
        => AssertCompatibilityStateVersionsAsync(() =>
            Task.FromResult<IAssetOperationsProjectionStore>(new InMemoryAssetOperationsProjectionStore()));

    internal static async Task AssertCompatibilityStateVersionsAsync(Func<Task<IAssetOperationsProjectionStore>> createStore)
    {
        foreach (var offset in new[] { -1, 0, 1, 2 })
        {
            var store = await createStore();
            var original = InstrumentPositionProjectionFixture.Create();
            var position = original.BookPositions.Single();
            var state = original.PositionEconomicStates.Single() with { Version = position.Version + offset };
            var projection = original with
            {
                BookPositions = [position with { CurrentEconomicState = state }],
                PositionEconomicStates = [state]
            };
            if (offset is 0 or 1)
            {
                await store.UpsertAsync(projection, InstrumentPositionProjectionFixture.Approval);
                var retained = await store.GetAsync(projection.Subject.SecurityId);
                retained!.PositionEconomicStates.Should().ContainSingle()
                    .Which.Version.Should().Be(state.Version);
            }
            else
            {
                var write = () => store.UpsertAsync(projection, InstrumentPositionProjectionFixture.Approval);
                await write.Should().ThrowAsync<InvalidOperationException>()
                    .WithMessage("*position version or its immediate successor*");
                (await store.GetAsync(projection.Subject.SecurityId)).Should().BeNull();
            }
        }
    }

    [Fact]
    public async Task UpsertAsync_ShouldPreserveTypedCollectionsAcrossLegacyWritesAndKeepStateHistoryAppendOnly()
    {
        var store = new InMemoryAssetOperationsProjectionStore();
        var projection = InstrumentPositionProjectionFixture.Create();

        await store.UpsertAsync(projection, InstrumentPositionProjectionFixture.Approval);
        await store.UpsertAsync(projection with
        {
            InstrumentRoles = [],
            BookPositions = [],
            PositionEconomicStates = [],
            ProjectionLineages = []
        }, InstrumentPositionProjectionFixture.Approval);
        var advanced = InstrumentPositionProjectionFixture.Advance(projection);
        var lineageOnlyState = advanced.PositionEconomicStates.Single() with { SourceEvent = null };
        var lineageOnlyPosition = advanced.BookPositions.Single() with
        {
            CurrentEconomicState = lineageOnlyState,
            ProjectionLineage = lineageOnlyState.ProjectionLineage
        };
        advanced = advanced with
        {
            BookPositions = [lineageOnlyPosition],
            PositionEconomicStates = [lineageOnlyState]
        };
        await store.UpsertAsync(advanced, InstrumentPositionProjectionFixture.Approval);

        var persisted = await store.GetAsync(InstrumentPositionProjectionFixture.SecurityId);
        persisted.Should().NotBeNull();
        persisted!.InstrumentRoles.Should().ContainSingle();
        persisted.BookPositions.Should().ContainSingle()
            .Which.Version.Should().Be(5);
        persisted.PositionEconomicStates.Should().HaveCount(2);
        persisted.ProjectionLineages.Should().HaveCount(2);
        persisted.PositionEconomicStates.Should().OnlyContain(state => state.ProjectionLineage != null);

        var conflicting = projection.PositionEconomicStates.Single() with { CurrentFactor = 0.95m };
        var act = () => store.UpsertAsync(projection with
        {
            InstrumentRoles = [],
            BookPositions = [],
            PositionEconomicStates = [conflicting],
            ProjectionLineages = []
        }, InstrumentPositionProjectionFixture.Approval);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*append-only*");
    }
}

[Trait("Category", "Integration")]
public sealed class PostgresInstrumentPositionProjectionStoreTests : IAsyncLifetime
{
    private const string ConnectionStringVariable = "MERIDIAN_ASSET_OPERATIONS_CONNECTION_STRING";
    private PostgresTestServer? _server;
    private AssetOperationsOptions _options = new();

    public async Task InitializeAsync()
    {
        _server = await PostgresTestServer.CreateAsync(ConnectionStringVariable).ConfigureAwait(false);
        _options = new AssetOperationsOptions
        {
            ConnectionString = _server.ConnectionString,
            Schema = _server.CreateSchemaName("asset_position")
        };
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync().ConfigureAwait(false);
        }
    }

    [AssetOperationsDatabaseFact]
    public async Task SameDayEconomicStateRevision_MatchSharedHistoryContract()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        await InMemoryInstrumentPositionProjectionStoreTests.AssertSameDayEconomicStateRevisionAsync(
            new PostgresAssetOperationsProjectionStore(_options));
    }

    [AssetOperationsDatabaseFact]
    public async Task RoleAndPositionTransitions_MatchSharedContract()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        await InMemoryInstrumentPositionProjectionStoreTests.AssertRoleAndPositionTransitionsAsync(
            new PostgresAssetOperationsProjectionStore(_options));
    }

    [AssetOperationsDatabaseFact]
    public async Task SuccessiveStandaloneLineages_MatchSharedHistoryContract()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        await InMemoryInstrumentPositionProjectionStoreTests.AssertStandaloneLineageHistoryAsync(
            new PostgresAssetOperationsProjectionStore(_options),
            new PostgresAssetOperationsProjectionStore(_options));
    }

    [AssetOperationsDatabaseFact]
    public async Task EmptySubjectIdentity_MatchesSharedContract()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        await InMemoryInstrumentPositionProjectionStoreTests.AssertEmptySubjectRejectedAsync(
            new PostgresAssetOperationsProjectionStore(_options));
    }

    [AssetOperationsDatabaseFact]
    public async Task EquivalentDecimalStateReplay_MatchesSharedContract()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        await InMemoryInstrumentPositionProjectionStoreTests.AssertEquivalentDecimalStateReplayAsync(
            new PostgresAssetOperationsProjectionStore(_options));
    }

    [AssetOperationsDatabaseFact]
    public async Task ChangedLineagePayload_MatchesSharedContract()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        await InMemoryInstrumentPositionProjectionStoreTests.AssertChangedLineageRejectedAsync(
            new PostgresAssetOperationsProjectionStore(_options));
    }

    [AssetOperationsDatabaseFact]
    public Task CompatibilityStateVersions_MatchSharedContract()
        => InMemoryInstrumentPositionProjectionStoreTests.AssertCompatibilityStateVersionsAsync(async () =>
        {
            var options = new AssetOperationsOptions
            {
                ConnectionString = _server!.ConnectionString,
                Schema = _server.CreateSchemaName("asset_version")
            };
            await new AssetOperationsMigrationRunner(options).EnsureMigratedAsync();
            return new PostgresAssetOperationsProjectionStore(options);
        });

    [AssetOperationsDatabaseFact]
    public async Task PreparedAccountingLineage_RemainsReadableBesideOlderEconomicStateAndRespectsHistoricalCutoff()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        var store = new PostgresAssetOperationsProjectionStore(_options);
        var projection = InstrumentPositionProjectionFixture.Create();
        await store.UpsertAsync(projection, InstrumentPositionProjectionFixture.Approval);
        var original = projection.BookPositions.Single();
        var source = original.ProjectionLineage!;
        var date = source.ProjectionAsOfDate.AddDays(10);
        var preparedEvent = source.TriggerEvent with { EventId = Guid.NewGuid(), EffectiveDate = date };
        var preparedLineage = source with
        {
            ProjectionRunId = Guid.NewGuid(),
            ProjectionAsOfDate = date,
            GeneratedAtUtc = source.GeneratedAtUtc.AddDays(10),
            TriggerEvent = preparedEvent
        };
        await store.UpsertAsync(projection.InstrumentRoles.Single(), original with
        {
            Version = original.Version + 1,
            CurrentEconomicState = null,
            ProjectionLineage = preparedLineage
        }, null, original.Version, InstrumentPositionProjectionFixture.Approval);

        var retained = await store.GetSecurityAsync(original.SecurityId);
        retained.ProjectionLineages.Should().Contain(item => item.ProjectionRunId == preparedLineage.ProjectionRunId);
        retained.PositionEconomicStates.Should().BeEquivalentTo(projection.PositionEconomicStates);
        retained.BookPositions.Single().OriginEvent.Should().BeEquivalentTo(original.OriginEvent);
        var historical = await store.GetAsOfAsync(original.SecurityId, original.BookContext.LedgerBookId, date.AddDays(-1));
        historical.ProjectionLineages.Should().NotContain(item => item.ProjectionRunId == preparedLineage.ProjectionRunId,
            "a later reviewed occurrence cannot leak through an earlier economic cutoff");
    }

    [AssetOperationsDatabaseFact]
    public async Task UpsertAsync_AppendsAnAppendOnlyWriteEventPerReplacement()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        var store = new PostgresAssetOperationsProjectionStore(_options);
        var projection = InstrumentPositionProjectionFixture.Create();

        await store.UpsertAsync(projection, InstrumentPositionProjectionFixture.Approval);
        await store.UpsertAsync(projection, InstrumentPositionProjectionFixture.Approval);

        await using var connection = new Npgsql.NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync();
        await using (var count = new Npgsql.NpgsqlCommand(
            $"select count(*), min(approval_actor) from \"{_options.Schema}\".asset_operations_write_events where security_id = @id",
            connection))
        {
            count.Parameters.AddWithValue("id", InstrumentPositionProjectionFixture.SecurityId);
            await using var reader = await count.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetInt64(0).Should().Be(2, "every wholesale replacement is recorded");
            reader.GetString(1).Should().Be(InstrumentPositionProjectionFixture.Approval.Actor);
        }

        foreach (var mutation in new[]
                 {
                     $"delete from \"{_options.Schema}\".asset_operations_write_events",
                     $"truncate \"{_options.Schema}\".asset_operations_write_events"
                 })
        {
            await using var refused = new Npgsql.NpgsqlCommand(mutation, connection);
            var act = () => refused.ExecuteNonQueryAsync();
            await act.Should().ThrowAsync<Npgsql.PostgresException>().Where(e => e.SqlState == "55000", mutation);
        }

        await using var retained = new Npgsql.NpgsqlCommand(
            $"select count(*) from \"{_options.Schema}\".asset_operations_write_events where security_id = @id", connection);
        retained.Parameters.AddWithValue("id", InstrumentPositionProjectionFixture.SecurityId);
        ((long)(await retained.ExecuteScalarAsync())!).Should().Be(2, "refused mutations leave the write events in place");
    }

    [AssetOperationsDatabaseFact]
    public async Task UpsertAsync_ShouldRoundTripTypedRolePositionStateAndLineageWithoutLegacyDeletion()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        var store = new PostgresAssetOperationsProjectionStore(_options);
        var projection = InstrumentPositionProjectionFixture.Create();

        await store.UpsertAsync(projection, InstrumentPositionProjectionFixture.Approval);
        await store.UpsertAsync(projection with
        {
            InstrumentRoles = [],
            BookPositions = [],
            PositionEconomicStates = [],
            ProjectionLineages = []
        }, InstrumentPositionProjectionFixture.Approval);
        var advanced = InstrumentPositionProjectionFixture.Advance(projection);
        var lineageOnlyState = advanced.PositionEconomicStates.Single() with { SourceEvent = null };
        var lineageOnlyPosition = advanced.BookPositions.Single() with
        {
            CurrentEconomicState = lineageOnlyState,
            ProjectionLineage = lineageOnlyState.ProjectionLineage
        };
        advanced = advanced with
        {
            BookPositions = [lineageOnlyPosition],
            PositionEconomicStates = [lineageOnlyState]
        };
        await store.UpsertAsync(advanced, InstrumentPositionProjectionFixture.Approval);

        var persisted = await store.GetAsync(InstrumentPositionProjectionFixture.SecurityId);
        persisted.Should().NotBeNull();
        persisted!.InstrumentRoles.Should().BeEquivalentTo(projection.InstrumentRoles);
        persisted.BookPositions.Should().BeEquivalentTo(advanced.BookPositions);
        persisted.PositionEconomicStates.Should().HaveCount(2);
        persisted.ProjectionLineages.Should().HaveCount(2);
        persisted.PositionEconomicStates.Should().OnlyContain(state => state.ProjectionLineage != null);

        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"select source_event_id from \"{_options.Schema}\".\"position_economic_state_projections\" where economic_state_id = @state_id;";
        command.Parameters.AddWithValue("state_id", lineageOnlyState.EconomicStateId);
        (await command.ExecuteScalarAsync()).Should().Be(lineageOnlyState.ProjectionLineage!.TriggerEvent.EventId);
    }

    [AssetOperationsDatabaseFact]
    public async Task UpsertAsync_ShouldRejectPositionOwnershipChangesPreserveReplayApprovalAndAllowSparseImports()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        var store = new PostgresAssetOperationsProjectionStore(_options);
        var projection = InstrumentPositionProjectionFixture.Create();
        await store.UpsertAsync(projection, InstrumentPositionProjectionFixture.Approval);

        var replayApproval = InstrumentPositionProjectionFixture.Approval with
        {
            Actor = "different-controller@meridian.local",
            ApprovalReference = "different-approval",
            ApprovedAt = InstrumentPositionProjectionFixture.Approval.ApprovedAt.AddHours(1)
        };
        await store.UpsertAsync(projection, replayApproval);

        await using (var connection = new NpgsqlConnection(_options.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"select approval_actor from \"{_options.Schema}\".\"book_position_projections\" where position_id = @position_id;";
            command.Parameters.AddWithValue("position_id", InstrumentPositionProjectionFixture.PositionId);
            (await command.ExecuteScalarAsync()).Should().Be(InstrumentPositionProjectionFixture.Approval.Actor);
        }

        var originalPosition = projection.BookPositions.Single();
        var conflictingLedgerBookId = Guid.NewGuid();
        var conflicting = projection with
        {
            BookPositions =
            [
                originalPosition with
                {
                    Version = originalPosition.Version + 1,
                    BookContext = originalPosition.BookContext with
                    {
                        LedgerBookId = conflictingLedgerBookId,
                        Dimensions = originalPosition.BookContext.Dimensions! with
                        {
                            BookId = conflictingLedgerBookId.ToString("D")
                        }
                    }
                }
            ],
            PositionEconomicStates = [],
            ProjectionLineages = []
        };

        var act = () => store.UpsertAsync(conflicting, InstrumentPositionProjectionFixture.Approval);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*immutable*");

        var jumpedPosition = originalPosition with
        {
            Version = originalPosition.Version + 2,
            CurrentEconomicState = null,
            ProjectionLineage = null
        };
        var jumped = projection with
        {
            InstrumentRoles = [projection.InstrumentRoles.Single() with { Version = 4 }],
            BookPositions = [jumpedPosition],
            PositionEconomicStates = [],
            ProjectionLineages = []
        };
        await store.UpsertAsync(jumped, InstrumentPositionProjectionFixture.Approval);
        var sparse = await store.GetBookPositionAsync(jumpedPosition.PositionId);
        sparse!.Version.Should().Be(jumpedPosition.Version);
        sparse.CurrentEconomicState!.EconomicStateId.Should()
            .Be(projection.PositionEconomicStates.Single().EconomicStateId);
        (await store.GetSecurityAsync(projection.Subject.SecurityId)).InstrumentRoles.Single().Version
            .Should().Be(4);
    }

    [AssetOperationsDatabaseFact]
    public async Task DedicatedStore_ShouldApplyExpectedVersionAndPreserveIdempotentReplay()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        var store = new PostgresAssetOperationsProjectionStore(_options);
        var initial = InstrumentPositionProjectionFixture.CreateStrict();

        var created = await store.UpsertAsync(
            initial.Role,
            initial.Position,
            initial.State,
            expectedVersion: 0,
            InstrumentPositionProjectionFixture.Approval);
        var replayed = await store.UpsertAsync(
            initial.Role,
            initial.Position,
            initial.State,
            expectedVersion: 0,
            InstrumentPositionProjectionFixture.Approval with
            {
                Actor = "replay-controller@meridian.local",
                ApprovalReference = "replay-approval"
            });

        await using (var replayConnection = new NpgsqlConnection(_options.ConnectionString))
        {
            await replayConnection.OpenAsync();
            await using var replayApproval = replayConnection.CreateCommand();
            replayApproval.CommandText =
                $"""
                select approval_actor = @actor
                   and approval_reference = @reference
                   and approval_rationale = @rationale
                   and approved_at = @approved_at
                from "{_options.Schema}"."book_position_projections"
                where position_id = @position_id;
                """;
            replayApproval.Parameters.AddWithValue("actor", InstrumentPositionProjectionFixture.Approval.Actor);
            replayApproval.Parameters.AddWithValue("reference", InstrumentPositionProjectionFixture.Approval.ApprovalReference);
            replayApproval.Parameters.AddWithValue("rationale", InstrumentPositionProjectionFixture.Approval.Rationale);
            replayApproval.Parameters.AddWithValue("approved_at", InstrumentPositionProjectionFixture.Approval.ApprovedAt);
            replayApproval.Parameters.AddWithValue("position_id", InstrumentPositionProjectionFixture.PositionId);
            (await replayApproval.ExecuteScalarAsync()).Should().Be(true);
        }

        var advanced = InstrumentPositionProjectionFixture.AdvanceStrict(initial);
        var updated = await store.UpsertAsync(
            advanced.Role,
            advanced.Position,
            advanced.State,
            expectedVersion: 1,
            InstrumentPositionProjectionFixture.Approval);

        created.Version.Should().Be(1);
        replayed.Should().BeEquivalentTo(created);
        updated.Version.Should().Be(2);
        updated.CurrentEconomicState.Should().BeEquivalentTo(advanced.State);

        var replayWithStaleExpectedVersion = () => store.UpsertAsync(
            advanced.Role,
            advanced.Position,
            advanced.State,
            expectedVersion: 0,
            InstrumentPositionProjectionFixture.Approval);
        await replayWithStaleExpectedVersion.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*stale*");

        var staleState = advanced.State with { Version = 3 };
        var stalePosition = advanced.Position with
        {
            Version = 3,
            CurrentEconomicState = staleState
        };
        var stale = () => store.UpsertAsync(
            advanced.Role,
            stalePosition,
            staleState,
            expectedVersion: 1,
            InstrumentPositionProjectionFixture.Approval);
        await stale.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*stale*");

        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"select approval_actor from \"{_options.Schema}\".\"book_position_projections\" where position_id = @position_id;";
        command.Parameters.AddWithValue("position_id", InstrumentPositionProjectionFixture.PositionId);
        (await command.ExecuteScalarAsync()).Should().Be(InstrumentPositionProjectionFixture.Approval.Actor);
    }

    [AssetOperationsDatabaseFact]
    public async Task DedicatedStore_ShouldRejectProjectionRunReuseWithConflictingRetainedLineage()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        var store = new PostgresAssetOperationsProjectionStore(_options);
        var initial = InstrumentPositionProjectionFixture.CreateStrict();
        await store.UpsertAsync(
            initial.Role,
            initial.Position,
            initial.State,
            expectedVersion: 0,
            InstrumentPositionProjectionFixture.Approval);
        var advanced = InstrumentPositionProjectionFixture.AdvanceStrict(initial);
        var conflictingLineage = advanced.State.ProjectionLineage! with
        {
            ProjectionRunId = initial.State.ProjectionLineage!.ProjectionRunId
        };
        var conflictingState = advanced.State with { ProjectionLineage = conflictingLineage };
        var conflictingPosition = advanced.Position with
        {
            CurrentEconomicState = conflictingState,
            ProjectionLineage = conflictingLineage
        };

        var act = () => store.UpsertAsync(
            advanced.Role,
            conflictingPosition,
            conflictingState,
            expectedVersion: 1,
            InstrumentPositionProjectionFixture.Approval);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*cannot be reused with conflicting lineage*");
        var persisted = await store.GetBookPositionAsync(initial.Position.PositionId);
        persisted!.Version.Should().Be(1);
        (await store.GetSecurityAsync(initial.Position.SecurityId))
            .PositionEconomicStates.Should().ContainSingle();
    }

    [AssetOperationsDatabaseFact]
    public async Task GetBookAsync_ShouldRetainExpiredHoldingsForUnpaidReceiptDiscoveryAfterRestart()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        var initial = InstrumentPositionProjectionFixture.CreateStrict();
        var position = initial.Position with { EffectiveTo = new DateOnly(2026, 6, 30), Status = "Matured" };
        await new PostgresAssetOperationsProjectionStore(_options).UpsertAsync(
            initial.Role, position, initial.State, 0, InstrumentPositionProjectionFixture.Approval);
        var restarted = new PostgresAssetOperationsProjectionStore(_options);

        var book = await restarted.GetBookAsync(position.BookContext.LedgerBookId, new DateOnly(2026, 7, 1));
        var active = await restarted.GetAsOfAsync(position.SecurityId, position.BookContext.LedgerBookId, new DateOnly(2026, 7, 1));

        active.BookPositions.Should().BeEmpty();
        book.Should().ContainSingle().Which.BookPositions.Should().ContainSingle().Which.PositionId.Should().Be(position.PositionId);
        book[0].PositionEconomicStates.Should().ContainSingle().Which.Should().BeEquivalentTo(initial.State);
    }

    [AssetOperationsDatabaseFact]
    public async Task DedicatedStore_ShouldQueryEffectiveBookStateAfterRestartAndRejectOverlap()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        var writer = new PostgresAssetOperationsProjectionStore(_options);
        var initial = InstrumentPositionProjectionFixture.CreateStrict();
        await writer.UpsertAsync(
            initial.Role,
            initial.Position,
            initial.State,
            expectedVersion: 0,
            InstrumentPositionProjectionFixture.Approval);
        var advanced = InstrumentPositionProjectionFixture.AdvanceStrict(initial);
        await writer.UpsertAsync(
            advanced.Role,
            advanced.Position,
            advanced.State,
            expectedVersion: 1,
            InstrumentPositionProjectionFixture.Approval);

        var restarted = new PostgresAssetOperationsProjectionStore(_options);
        var asOf = await restarted.GetAsOfAsync(
            InstrumentPositionProjectionFixture.SecurityId,
            InstrumentPositionProjectionFixture.LedgerBookId,
            new DateOnly(2026, 5, 31));
        var beforeFirstProjection = await restarted.GetAsOfAsync(
            InstrumentPositionProjectionFixture.SecurityId,
            InstrumentPositionProjectionFixture.LedgerBookId,
            new DateOnly(2026, 5, 1));
        var byId = await restarted.GetBookPositionAsync(InstrumentPositionProjectionFixture.PositionId);
        var history = await restarted.GetSecurityAsync(InstrumentPositionProjectionFixture.SecurityId);
        var book = await restarted.GetBookAsync(
            InstrumentPositionProjectionFixture.LedgerBookId, new DateOnly(2026, 5, 31));

        asOf.BookPositions.Should().ContainSingle();
        book.Should().ContainSingle().Which.Should().BeEquivalentTo(asOf);
        (await restarted.GetBookAsync(Guid.NewGuid(), new DateOnly(2026, 5, 31))).Should().BeEmpty();
        asOf.PositionEconomicStates.Should().ContainSingle()
            .Which.EconomicStateId.Should().Be(initial.State.EconomicStateId);
        asOf.BookPositions.Single().CurrentEconomicState.Should().BeEquivalentTo(initial.State);
        beforeFirstProjection.BookPositions.Should().ContainSingle();
        beforeFirstProjection.BookPositions.Single().CurrentEconomicState.Should().BeNull();
        beforeFirstProjection.BookPositions.Single().ProjectionLineage.Should().BeNull();
        beforeFirstProjection.PositionEconomicStates.Should().BeEmpty();
        beforeFirstProjection.ProjectionLineages.Should().BeEmpty();
        byId.Should().NotBeNull();
        byId!.CurrentEconomicState.Should().BeEquivalentTo(advanced.State);
        history.PositionEconomicStates.Should().HaveCount(2);
        history.ProjectionLineages.Should().HaveCount(2);

        var overlapping = initial.Position with
        {
            PositionId = Guid.Parse("a3000000-aaaa-4000-8000-000000000099"),
            Version = 1,
            PositionSide = $"{initial.Position.PositionSide} ",
            CurrentEconomicState = null,
            OriginEvent = initial.Position.OriginEvent! with
            {
                EventId = Guid.NewGuid(),
                BookPositionId = Guid.Parse("a3000000-aaaa-4000-8000-000000000099")
            },
            ProjectionLineage = null,
            BookContext = initial.Position.BookContext with
            {
                Dimensions = initial.Position.BookContext.Dimensions! with
                {
                    PositionId = Guid.Parse("a3000000-aaaa-4000-8000-000000000099")
                }
            }
        };
        var overlapWrite = () => restarted.UpsertAsync(
            initial.Role,
            overlapping,
            null,
            expectedVersion: 0,
            InstrumentPositionProjectionFixture.Approval);
        await overlapWrite.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*overlaps active position*");

        var closedPosition = overlapping with
        {
            PositionId = Guid.Parse("a3000000-aaaa-4000-8000-000000000098"),
            Status = "Closed",
            OriginEvent = overlapping.OriginEvent! with
            {
                EventId = Guid.NewGuid(),
                BookPositionId = Guid.Parse("a3000000-aaaa-4000-8000-000000000098")
            },
            BookContext = overlapping.BookContext with
            {
                Dimensions = overlapping.BookContext.Dimensions! with
                {
                    PositionId = Guid.Parse("a3000000-aaaa-4000-8000-000000000098")
                }
            }
        };
        await restarted.UpsertAsync(
            initial.Role,
            closedPosition,
            null,
            expectedVersion: 0,
            InstrumentPositionProjectionFixture.Approval);
        (await restarted.GetSecurityAsync(InstrumentPositionProjectionFixture.SecurityId))
            .BookPositions.Should().HaveCount(2);
    }

    [AssetOperationsDatabaseFact]
    public async Task GenericStore_DuplicateEconomicStateVersion_ShouldRollBackPositionAndApprovalChanges()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        var store = new PostgresAssetOperationsProjectionStore(_options);
        var projection = InstrumentPositionProjectionFixture.Create();
        await store.UpsertAsync(projection, InstrumentPositionProjectionFixture.Approval);
        var persistedPosition = projection.BookPositions.Single();
        var persistedState = projection.PositionEconomicStates.Single();
        var conflictingState = persistedState with
        {
            EconomicStateId = Guid.NewGuid(),
            CurrentFactor = persistedState.CurrentFactor - 0.001m
        };
        var conflictingPosition = persistedPosition with
        {
            Version = persistedPosition.Version + 1,
            CurrentEconomicState = conflictingState,
            ProjectionLineage = conflictingState.ProjectionLineage
        };
        var conflictingApproval = InstrumentPositionProjectionFixture.Approval with
        {
            Actor = "other-controller@meridian.local",
            ApprovalReference = "approval-that-must-roll-back"
        };

        var act = () => store.UpsertAsync(
            projection with
            {
                BookPositions = [conflictingPosition],
                PositionEconomicStates = [conflictingState]
            },
            conflictingApproval);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*already has economic state version*");
        var persisted = await store.GetBookPositionAsync(persistedPosition.PositionId);
        persisted!.Version.Should().Be(persistedPosition.Version);
        persisted.CurrentEconomicState!.EconomicStateId.Should().Be(persistedState.EconomicStateId);
        var snapshot = await store.GetSecurityAsync(projection.Subject.SecurityId);
        snapshot.PositionEconomicStates.Should().ContainSingle();

        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync();
        await using var approval = connection.CreateCommand();
        approval.CommandText =
            $"select approval_reference from \"{_options.Schema}\".\"book_position_projections\" where position_id = @position_id;";
        approval.Parameters.AddWithValue("position_id", persistedPosition.PositionId);
        (await approval.ExecuteScalarAsync()).Should().Be(InstrumentPositionProjectionFixture.Approval.ApprovalReference);
    }

    [AssetOperationsDatabaseFact]
    public async Task DedicatedStore_ConcurrentOverlappingCreates_CommitAtMostOnePosition()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        var left = InstrumentPositionProjectionFixture.CreateStrict();
        var right = InstrumentPositionProjectionFixture.ReidentifyStrict(left, Guid.NewGuid());
        var leftStore = new PostgresAssetOperationsProjectionStore(_options);
        var rightStore = new PostgresAssetOperationsProjectionStore(_options);

        var writes = await Task.WhenAll(
            Record.ExceptionAsync(() => leftStore.UpsertAsync(
                left.Role,
                left.Position,
                left.State,
                expectedVersion: 0,
                InstrumentPositionProjectionFixture.Approval)),
            Record.ExceptionAsync(() => rightStore.UpsertAsync(
                right.Role,
                right.Position,
                right.State,
                expectedVersion: 0,
                InstrumentPositionProjectionFixture.Approval)));

        writes.Count(error => error is null).Should().Be(1);
        writes.Count(error => error is not null).Should().Be(1);
        var snapshot = await leftStore.GetSecurityAsync(InstrumentPositionProjectionFixture.SecurityId);
        snapshot.BookPositions.Should().ContainSingle();
        snapshot.PositionEconomicStates.Should().ContainSingle();
    }

    [AssetOperationsDatabaseFact]
    public async Task DedicatedStore_ConcurrentSamePositionUpdates_ShouldCommitExactlyOneVersion()
    {
        await new AssetOperationsMigrationRunner(_options).EnsureMigratedAsync();
        var initial = InstrumentPositionProjectionFixture.CreateStrict();
        var seedStore = new PostgresAssetOperationsProjectionStore(_options);
        await seedStore.UpsertAsync(
            initial.Role,
            initial.Position,
            initial.State,
            expectedVersion: 0,
            InstrumentPositionProjectionFixture.Approval);
        var left = InstrumentPositionProjectionFixture.AdvanceStrict(initial);
        var rightSource = left.State.SourceEvent! with
        {
            EventId = Guid.NewGuid(),
            SourceEntityId = "factor-row-concurrent-right",
            SourceContentHash = "sha256:factor-row-concurrent-right"
        };
        var rightLineage = left.State.ProjectionLineage! with
        {
            ProjectionRunId = Guid.NewGuid(),
            ProjectionEventId = Guid.NewGuid(),
            TriggerEvent = rightSource,
            SourceEntityId = rightSource.SourceEntityId,
            TermsHash = rightSource.SourceContentHash
        };
        var rightState = left.State with
        {
            EconomicStateId = Guid.NewGuid(),
            CurrentFactor = left.State.CurrentFactor - 0.001m,
            SourceEvent = rightSource,
            ProjectionLineage = rightLineage
        };
        var right = left with
        {
            Position = left.Position with
            {
                CurrentEconomicState = rightState,
                ProjectionLineage = rightLineage
            },
            State = rightState
        };
        var leftStore = new PostgresAssetOperationsProjectionStore(_options);
        var rightStore = new PostgresAssetOperationsProjectionStore(_options);

        var writes = await Task.WhenAll(
            Record.ExceptionAsync(() => leftStore.UpsertAsync(
                left.Role,
                left.Position,
                left.State,
                expectedVersion: 1,
                InstrumentPositionProjectionFixture.Approval)),
            Record.ExceptionAsync(() => rightStore.UpsertAsync(
                right.Role,
                right.Position,
                right.State,
                expectedVersion: 1,
                InstrumentPositionProjectionFixture.Approval)));

        writes.Count(error => error is null).Should().Be(1);
        writes.Count(error => error is not null).Should().Be(1);
        var restarted = new PostgresAssetOperationsProjectionStore(_options);
        var persisted = await restarted.GetBookPositionAsync(initial.Position.PositionId);
        persisted!.Version.Should().Be(2);
        new[] { left.State.EconomicStateId, right.State.EconomicStateId }
            .Should().Contain(persisted.CurrentEconomicState!.EconomicStateId);
        (await restarted.GetSecurityAsync(initial.Position.SecurityId))
            .PositionEconomicStates.Should().HaveCount(2);
    }
}

internal static class InstrumentPositionProjectionFixture
{
    internal static readonly Guid SecurityId = Guid.Parse("a3000000-aaaa-4000-8000-000000000001");
    private static readonly Guid RoleId = Guid.Parse("a3000000-aaaa-4000-8000-000000000002");
    internal static readonly Guid PositionId = Guid.Parse("a3000000-aaaa-4000-8000-000000000003");
    internal static readonly Guid LedgerBookId = Guid.Parse("a3000000-aaaa-4000-8000-000000000004");

    internal static AssetOperationsWriteApprovalDto Approval { get; } = new(
        "controller@meridian.local",
        "approval-factor-position-1",
        "Approved retained MBS role and position projection.",
        DateTimeOffset.Parse("2026-05-26T12:00:00Z"));

    internal static AssetOperationsProjectionDto Create()
    {
        var factor = new FactorPaydownProjectionService().Project(new FactorPaydownProjectionRequest(
            SecurityId,
            PositionId,
            4,
            4,
            100_000m,
            0.9800m,
            0.9625m,
            "USD",
            new DateOnly(2026, 5, 25),
            DateTimeOffset.Parse("2026-05-25T00:00:00Z"),
            "SecurityMaster",
            "factor-row-2026-05",
            "sha256:factor-row-2026-05",
            ["evidence://factor/2026-05"]));
        var dimensions = new LedgerDimensionSetDto("fund-alpha", "entity-alpha", InstrumentId: SecurityId, BookId: LedgerBookId.ToString("D"))
        {
            PositionId = PositionId
        };
        var bookContext = new AccountingBookContextDto(
            LedgerBookId,
            "fund-alpha",
            Guid.Parse("a3000000-aaaa-4000-8000-000000000005"),
            FundStructureNodeKindDto.Fund,
            "Fund Alpha GAAP",
            "USD",
            AccountingBasisKindDto.Gaap,
            "gaap-mbs-v1",
            "v1",
            Dimensions: dimensions);
        var role = new InstrumentRoleDto(
            RoleId,
            SecurityId,
            "fund-alpha",
            "Fund",
            InstrumentRoleKinds.Holder,
            InstrumentAccountingSides.Debit,
            InstrumentEconomicSides.Asset,
            new DateOnly(2026, 1, 1),
            Version: 2,
            OriginEvent: factor.EconomicState!.SourceEvent,
            EvidenceLinks: ["evidence://position/holder"]);
        var position = new BookPositionDto(
            PositionId,
            SecurityId,
            RoleId,
            bookContext,
            BookPositionSides.Long,
            "Active",
            new DateOnly(2026, 1, 1),
            Version: 4,
            PrimaryAccountId: "Securities",
            CurrentEconomicState: factor.EconomicState,
            OriginEvent: factor.EconomicState!.SourceEvent,
            ProjectionLineage: factor.Lineage,
            EvidenceLinks: ["evidence://position/holder"]);
        var subject = new AssetOperationSubjectDto(
            SecurityId,
            "MortgageBackedSecurity",
            "Agency MBS Pool",
            "FNPOOL1",
            ["FactorProcessing"]);
        var readiness = new AssetOperationsReadinessDto(
            SecurityId,
            "Ready",
            [],
            [],
            [],
            [],
            DateTimeOffset.Parse("2026-05-26T12:00:00Z"),
            "AssetOperations",
            PositionId.ToString("D"));

        return new AssetOperationsProjectionDto(subject, [], [], [], [], [], [], [], [], readiness, [])
        {
            InstrumentRoles = [role],
            BookPositions = [position],
            PositionEconomicStates = [factor.EconomicState!],
            ProjectionLineages = [factor.Lineage!]
        };
    }

    internal static AssetOperationsProjectionDto Advance(AssetOperationsProjectionDto projection)
    {
        var factor = new FactorPaydownProjectionService().Project(new FactorPaydownProjectionRequest(
            SecurityId,
            PositionId,
            5,
            5,
            100_000m,
            0.9625m,
            0.9500m,
            "USD",
            new DateOnly(2026, 6, 25),
            DateTimeOffset.Parse("2026-06-25T00:00:00Z"),
            "SecurityMaster",
            "factor-row-2026-06",
            "sha256:factor-row-2026-06",
            ["evidence://factor/2026-06"]));
        var position = projection.BookPositions.Single() with
        {
            Version = 5,
            CurrentEconomicState = factor.EconomicState,
            ProjectionLineage = factor.Lineage
        };

        return projection with
        {
            BookPositions = [position],
            PositionEconomicStates = [factor.EconomicState!],
            ProjectionLineages = [factor.Lineage!]
        };
    }

    internal static StrictProjection CreateStrict()
    {
        var projection = Create();
        var state = projection.PositionEconomicStates.Single() with { Version = 1 };
        var role = projection.InstrumentRoles.Single() with { Version = 1 };
        var position = projection.BookPositions.Single() with
        {
            Version = 1,
            CurrentEconomicState = state,
            ProjectionLineage = state.ProjectionLineage
        };
        return new StrictProjection(role, position, state);
    }

    internal static StrictProjection AdvanceStrict(StrictProjection current)
    {
        var projection = Create() with
        {
            InstrumentRoles = [current.Role],
            BookPositions = [current.Position],
            PositionEconomicStates = [current.State],
            ProjectionLineages = current.State.ProjectionLineage is null ? [] : [current.State.ProjectionLineage!]
        };
        var advanced = Advance(projection);
        var state = advanced.PositionEconomicStates.Single() with { Version = 2 };
        var position = advanced.BookPositions.Single() with
        {
            Version = 2,
            CurrentEconomicState = state,
            ProjectionLineage = state.ProjectionLineage
        };
        return new StrictProjection(current.Role, position, state);
    }

    internal static StrictProjection ReidentifyStrict(StrictProjection source, Guid positionId)
    {
        var sourceEvent = source.State.SourceEvent! with
        {
            EventId = Guid.NewGuid(),
            BookPositionId = positionId
        };
        var lineage = source.State.ProjectionLineage! with
        {
            ProjectionRunId = Guid.NewGuid(),
            ProjectionEventId = Guid.NewGuid(),
            TriggerEvent = sourceEvent,
            BookPositionId = positionId
        };
        var state = source.State with
        {
            EconomicStateId = Guid.NewGuid(),
            PositionId = positionId,
            SourceEvent = sourceEvent,
            ProjectionLineage = lineage
        };
        var position = source.Position with
        {
            PositionId = positionId,
            BookContext = source.Position.BookContext with
            {
                Dimensions = source.Position.BookContext.Dimensions! with { PositionId = positionId }
            },
            CurrentEconomicState = state,
            OriginEvent = sourceEvent,
            ProjectionLineage = lineage
        };
        return new StrictProjection(source.Role, position, state);
    }

    internal sealed record StrictProjection(
        InstrumentRoleDto Role,
        BookPositionDto Position,
        PositionEconomicStateDto State);
}

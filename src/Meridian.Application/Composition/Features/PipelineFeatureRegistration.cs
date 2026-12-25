using Meridian.Core.Config;
using Meridian.Core.Logging;
using Meridian.Application.Monitoring;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Application.Pipeline;
using Meridian.Application.UI;
using Meridian.Core.Performance;
using Meridian.DataIntegration.Canonicalization;
using Meridian.Domain.Events;
using Meridian.Platform.Tracing;
using Meridian.Storage;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Policies;
using Meridian.Storage.Sinks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog;
using Meridian.Contracts.Monitoring;
using Meridian.Core.Monitoring;
using Meridian.Core.Pipeline;
using Meridian.Application.DataQuality;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Services;

namespace Meridian.Application.Composition.Features;

/// <summary>
/// Registers event pipeline and storage sink services.
/// </summary>
internal sealed class PipelineFeatureRegistration : IServiceFeatureRegistration
{
    public IServiceCollection Register(IServiceCollection services, CompositionOptions options)
    {
        var workload = options.PipelineWorkload;
        // IEventMetrics - injectable metrics for pipeline and publisher.
        // The live registration also feeds the mdc_processing_latency_microseconds histogram;
        // backfill runs use run-scoped metrics and never reach it.
        if (options.EnableOpenTelemetry)
        {
            services.AddSingleton<IEventMetrics>(sp =>
                new TracedEventMetrics(new ProcessingLatencyHistogramEventMetrics(new DefaultEventMetrics())));
        }
        else
        {
            services.AddSingleton<IEventMetrics>(sp =>
                new ProcessingLatencyHistogramEventMetrics(new DefaultEventMetrics()));
        }

        // IReconnectionMetrics - injectable metrics for WebSocket reconnection tracking.
        services.AddSingleton<IReconnectionMetrics, PrometheusReconnectionMetrics>();

        // DataQualityMonitoringService - orchestrates all quality monitoring components
        services.AddSingleton<DataQualityMonitoringService>(sp =>
        {
            var eventMetrics = sp.GetRequiredService<IEventMetrics>();
            var configStore = sp.GetRequiredService<ConfigStore>();
            var appConfig = configStore.Load();
            var reportOutputDirectory = Path.Combine(configStore.GetDataRoot(appConfig), "reports");
            var symbolRegistry = sp.GetService<ISymbolRegistryService>();
            var service = new DataQualityMonitoringService(
                new DataQualityMonitoringConfig
                {
                    ReportOutputDirectory = reportOutputDirectory,
                    DiscrepancyHistoryDirectory = Path.Combine(configStore.GetDataRoot(appConfig), "_quality", "provider-discrepancies"),
                    CrossProviderPolicy = ResolveCrossProviderPolicy(appConfig),
                    AssetClassResolver = CrossProviderToleranceResolver.FromSymbolRegistry(symbolRegistry)
                },
                eventMetrics);

            // Tolerance edits saved from the workstation apply to this running instance.
            CrossProviderPolicyApplier.Attach(configStore.ConfigPath, service.CrossProvider);

            // Live discrepancies were held only in a capped in-memory list; retain them durably.
            sp.GetRequiredService<JsonlProviderDiscrepancyStore>().Attach(service.CrossProvider);
            return service;
        });

        // Bounded JSONL retention of live provider discrepancies under the data root.
        services.AddSingleton<JsonlProviderDiscrepancyStore>(sp =>
        {
            var configStore = sp.GetRequiredService<ConfigStore>();
            var root = Path.Combine(configStore.GetDataRoot(configStore.Load()), "_status", "provider-discrepancies");
            return new JsonlProviderDiscrepancyStore(
                root,
                ResolveDiscrepancyRetentionOptions(sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>()),
                sp.GetService<TimeProvider>());
        });

        // Display-only dispute query for the order path. Execution consumes the Contracts seam.
        services.TryAddSingleton<Meridian.Contracts.DataQuality.IProviderDisagreementSource>(sp =>
            new ProviderDisagreementMonitor(
                sp.GetRequiredService<JsonlProviderDiscrepancyStore>(),
                sp.GetRequiredService<DataQualityMonitoringService>().CrossProvider));
        services.AddSingleton<ICompositeDataQualityReadService>(sp =>
            new CompositeDataQualityReadService(
                sp.GetRequiredService<DataQualityMonitoringService>(),
                sp.GetService<IDataQualityScoringService>(),
                sp.GetService<DataQualityMonitor>(),
                sp.GetService<ISymbolRegistryService>(),
                sp.GetService<Microsoft.Extensions.Logging.ILogger<CompositeDataQualityReadService>>()));

        // DataFreshnessSlaMonitor - monitors data freshness SLA compliance
        services.AddSingleton<DataFreshnessSlaMonitor>(sp =>
        {
            // The trading calendar keeps the SLA window on the exchange's regular session through
            // daylight saving, holidays and early closes; a fixed UTC window drifts by an hour
            // every winter and pages on holidays.
            var monitor = new DataFreshnessSlaMonitor(
                sp.GetService<SlaConfig>(),
                sp.GetService<TimeProvider>(),
                sp.GetService<Meridian.Contracts.Services.IOperationalTradingCalendar>() ?? new Meridian.Platform.Scheduling.TradingCalendar());
            // Configuration is not evidence of an active feed. In desktop mode the UI
            // and collector have separate containers; only a monitor observing ingress
            // or subscription attempts may publish into the process-wide SLA gauges.
            var publishedScope = false;
            monitor.OnSnapshot += snapshot =>
            {
                if (snapshot.TotalSymbols > 0 || publishedScope)
                {
                    publishedScope = true;
                    PrometheusMetrics.UpdateSlaMetrics(snapshot);
                }
            };
            return monitor;
        });

        // JsonlStoragePolicy - controls file path generation
        services.AddSingleton<JsonlStoragePolicy>(sp =>
        {
            var storageOptions = sp.GetRequiredService<StorageOptions>();
            return new JsonlStoragePolicy(storageOptions);
        });

        // JsonlStorageSink - writes events to JSONL files (always registered)
        services.AddSingleton<JsonlStorageSink>(sp =>
        {
            var storageOptions = sp.GetRequiredService<StorageOptions>();
            var policy = sp.GetRequiredService<JsonlStoragePolicy>();
            // Pass the logger: without it the sink falls back to NullLogger and its flush and
            // retention failures never reach the host's log file.
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<JsonlStorageSink>>();
            return new JsonlStorageSink(
                storageOptions,
                policy,
                JsonlBatchOptions.Default,
                logger,
                sp.GetService<MarketDataDispositionAssessor>(),
                PipelineDurabilityPaths.SinkCheckpointPath(storageOptions.RootPath, workload),
                sp.GetService<IFileMaintenanceService>() is { } maintenance
                    ? (files, ct) => CompressClosedFilesAsync(maintenance, files, logger, ct)
                    : null);
        });

        // ParquetStorageSink - writes events to Parquet files (optional). Shares the same
        // JsonlStoragePolicy as the JSONL sink so a composite configuration writes both formats
        // under one directory layout for every naming convention.
        services.AddSingleton<ParquetStorageSink>(sp =>
        {
            var storageOptions = sp.GetRequiredService<StorageOptions>();
            var policy = sp.GetRequiredService<JsonlStoragePolicy>();
            return new ParquetStorageSink(storageOptions, parquetOptions: null, policy);
        });

        // StorageSinkRegistry - discovers storage sink plugins decorated with [StorageSink]
        services.AddSingleton<StorageSinkRegistry>(sp =>
        {
            var registry = new StorageSinkRegistry();
            registry.DiscoverFromAssemblies(typeof(JsonlStorageSink).Assembly);
            return registry;
        });

        // IStorageSink - dynamically composed from the configured ActiveSinks list when set;
        // falls back to the legacy EnableParquetSink flag for backward compatibility.
        services.AddSingleton<IStorageSink>(sp =>
        {
            var storageOptions = sp.GetRequiredService<StorageOptions>();
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<CompositeSink>>();
            // The pipeline commits its WAL once a flush succeeds, so events one sink missed must be
            // recorded before then or they are gone.
            var backlogDirectory = PipelineDurabilityPaths.SinkBacklogDirectory(storageOptions.RootPath, workload);

            // New plugin-based path: build composite from the configured sink list.
            if (storageOptions.ActiveSinks is { Count: > 0 })
            {
                var registry = sp.GetRequiredService<StorageSinkRegistry>();
                var sinks = BuildSinksFromRegistry(storageOptions.ActiveSinks, registry, sp);
                return sinks.Count == 1 ? sinks[0] : new CompositeSink(sinks, logger, backlogDirectory: backlogDirectory);
            }

            // Legacy path: EnableParquetSink flag (retained for backward compatibility).
            var jsonlSink = sp.GetRequiredService<JsonlStorageSink>();
            if (storageOptions.EnableParquetSink)
            {
                var parquetSink = sp.GetRequiredService<ParquetStorageSink>();
                return new CompositeSink(new IStorageSink[] { jsonlSink, parquetSink }, logger, backlogDirectory: backlogDirectory);
            }

            return jsonlSink;
        });

        // WriteAheadLog - crash-safe durability for the event pipeline
        services.AddSingleton<Storage.Archival.WriteAheadLog>(sp =>
        {
            var storageOptions = sp.GetRequiredService<StorageOptions>();
            var walDir = PipelineDurabilityPaths.WalDirectory(storageOptions.RootPath, workload);
            return new Storage.Archival.WriteAheadLog(walDir, new Storage.Archival.WalOptions
            {
                SyncMode = Storage.Archival.WalSyncMode.BatchedSync,
                SyncBatchSize = 1000,
                MaxFlushDelay = TimeSpan.FromSeconds(1),
                ArchiveRetention = storageOptions.WalArchiveRetentionDays is > 0 and var days ? TimeSpan.FromDays(days) : null,
                ArchiveMaxBytes = storageOptions.WalArchiveMaxBytes is > 0 and var maxBytes ? maxBytes : null,
                IsPayloadReadable = IsMarketEventPayload,
                LegacySegmentDirectory = PipelineDurabilityPaths.AdoptsLegacyState(workload)
                    ? PipelineDurabilityPaths.LegacyWalDirectory(storageOptions.RootPath)
                    : null
            });
        });

        // DroppedEventAuditTrail - records events dropped due to backpressure
        services.AddSingleton<Pipeline.DroppedEventAuditTrail>(sp =>
        {
            var storageOptions = sp.GetRequiredService<StorageOptions>();
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<Pipeline.DroppedEventAuditTrail>>();
            return new Pipeline.DroppedEventAuditTrail(storageOptions.RootPath, logger);
        });

        // DeadLetterSink - persists validation-rejected events to a separate JSONL file
        services.AddSingleton<Pipeline.DeadLetterSink>(sp =>
        {
            var storageOptions = sp.GetRequiredService<StorageOptions>();
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<Pipeline.DeadLetterSink>>();
            return new Pipeline.DeadLetterSink(storageOptions.RootPath, logger);
        });

        // FSharpEventValidator - optional F# validation stage
        services.AddSingleton<Pipeline.FSharpEventValidator>(sp =>
        {
            var configStore = sp.GetRequiredService<ConfigStore>();
            var config = configStore.Load();
            var validationConfig = config.Validation;
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<Pipeline.FSharpEventValidator>>();
            return new Pipeline.FSharpEventValidator(
                symbolConfigs: config.Symbols,
                useRealTimeMode: validationConfig?.UseRealTimeMode ?? false,
                logger: logger);
        });

        services.AddSingleton<PersistentDedupLedger>(sp =>
        {
            var storageOptions = sp.GetRequiredService<StorageOptions>();
            var ledger = new PersistentDedupLedger(
                PipelineDurabilityPaths.DedupDirectory(storageOptions.RootPath, workload),
                legacyLedgerDirectory: PipelineDurabilityPaths.AdoptsLegacyState(workload)
                    ? PipelineDurabilityPaths.LegacyDedupDirectory(storageOptions.RootPath)
                    : null);
            // A DI factory cannot await, so load with synchronous I/O rather than blocking on
            // the asynchronous load. The ledger must be loaded before the pipeline starts.
            ledger.Initialize();
            return ledger;
        });

        // SymbolTable - shared symbol interning for hot-path trade/quote routing.
        services.AddSingleton<SymbolTable>();

        // EventPipeline - bounded channel event routing with WAL for durability.
        // Use a no-eviction streaming policy so overload surfaces as explicit
        // backpressure instead of silently replacing already-queued market events.
        services.AddSingleton<EventPipeline>(sp =>
        {
            var sink = sp.GetRequiredService<IStorageSink>();
            var metrics = sp.GetRequiredService<IEventMetrics>();
            var wal = sp.GetService<Storage.Archival.WriteAheadLog>();
            var auditTrail = sp.GetService<Pipeline.DroppedEventAuditTrail>();
            var dedupLedger = sp.GetService<PersistentDedupLedger>();
            // Without a logger the pipeline falls back to NullLogger, losing its backpressure,
            // flush-failure and consumer-fault logs together with their correlation scope.
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<EventPipeline>>();

            var configStore = sp.GetRequiredService<ConfigStore>();
            var config = configStore.Load();
            Pipeline.IEventValidator? validator = null;
            Pipeline.DeadLetterSink? deadLetterSink = null;

            if (config.Validation is { Enabled: true })
            {
                validator = sp.GetRequiredService<Pipeline.FSharpEventValidator>();
                deadLetterSink = sp.GetRequiredService<Pipeline.DeadLetterSink>();

                Log.ForContext<EventPipeline>().Information(
                    "F# validation pipeline enabled (realTimeMode={RealTimeMode})",
                    config.Validation.UseRealTimeMode);
            }

            // Flush timeouts are operator-tunable via the Pipeline config section; unset or
            // non-positive values fall back to the pipeline's built-in defaults (30s / 60s).
            var finalFlushTimeout = ToPositiveTimeout(config.Pipeline?.FinalFlushTimeoutSeconds);
            var sinkFlushTimeout = ToPositiveTimeout(config.Pipeline?.SinkFlushTimeoutSeconds);
            // Zero or a negative value restores a flush and commit for every batch.
            var checkpointInterval = TimeSpan.FromMilliseconds(config.Pipeline?.CheckpointIntervalMilliseconds ?? 1_000);

            return new EventPipeline(
                sink,
                EventPipelinePolicy.DurableStreaming,
                logger: logger,
                metrics: metrics,
                wal: wal,
                auditTrail: auditTrail,
                finalFlushTimeout: finalFlushTimeout,
                sinkFlushTimeout: sinkFlushTimeout,
                validator: validator,
                deadLetterSink: deadLetterSink,
                dedupLedger: dedupLedger,
                consumerCount: wal is null && validator is null && dedupLedger is null && Environment.ProcessorCount > 2 ? 2 : 1,
                checkpointInterval: checkpointInterval);
        });

        services.AddSingleton<DualPathEventPipeline>(sp =>
        {
            var slowPath = sp.GetRequiredService<EventPipeline>();
            var symbolTable = sp.GetRequiredService<SymbolTable>();
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<DualPathEventPipeline>>();
            return new DualPathEventPipeline(slowPath, symbolTable, logger: logger);
        });

        // IMarketEventPublisher - facade for publishing events. The composed publisher is
        // wrapped with QualityMonitoringPublisher so live trade/quote ingress feeds the
        // data-quality monitoring suite (dashboards, gap analysis, anomaly detection).
        // Provider latency, fed from a sample of live trades and quotes by the quality publisher.
        // A 2,000-sample window per provider keeps percentile maintenance cheap (the default
        // 50,000 makes each record shift a large list once the window is full).
        services.AddSingleton(_ => new Meridian.DataIntegration.Monitoring.ProviderLatencyService(
            new Meridian.DataIntegration.Monitoring.ProviderLatencyConfig { MaxSamplesPerProvider = 2_000 }));

        services.AddSingleton<IMarketEventPublisher>(sp =>
        {
            var publisher = BuildCorePublisher(sp);
            return new QualityMonitoringPublisher(
                publisher,
                sp.GetRequiredService<DataQualityMonitoringService>(),
                sp.GetService<Microsoft.Extensions.Logging.ILogger<QualityMonitoringPublisher>>(),
                freshness: sp.GetRequiredService<DataFreshnessSlaMonitor>(),
                latency: sp.GetRequiredService<Meridian.DataIntegration.Monitoring.ProviderLatencyService>());
        });

        return services;
    }

    /// <summary>
    /// Gzips the live sink's own data files whose partition period closed at least an hour ago. The hour lets late events
    /// arrive while the file is still plain; one that arrives later is appended to the archive. A file
    /// whose name carries no period may still be growing, so it stays plain. The source is deleted only
    /// after its archive is verified, so no second backup copy is kept.
    /// </summary>
    private static async Task CompressClosedFilesAsync(
        IFileMaintenanceService maintenance, IReadOnlyList<string> files, Microsoft.Extensions.Logging.ILogger? logger, CancellationToken ct)
    {
        var result = await maintenance.CompressAsync(new FileCompressionOptions(
            BackupBeforeCompression: false,
            Paths: [.. files],
            MinimumQuietPeriod: TimeSpan.FromHours(1),
            OnlyClosedPeriods: true,
            RequireDatedPeriod: true), ct).ConfigureAwait(false);
        if (logger is null)
            return;
        if (result.Errors.Count > 0)
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger,
                "Compressed {CompressedCount} closed data files; {ErrorCount} stayed plain. First reason: {Reason}",
                result.FilesCompressed, result.Errors.Count, result.Errors[0]);
        }
        else if (result.FilesCompressed > 0)
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(logger,
                "Compressed {CompressedCount} closed data files from {BytesBefore} to {BytesAfter} bytes",
                result.FilesCompressed, result.BytesBefore, result.BytesAfter);
        }
    }

    private static bool IsMarketEventPayload(Storage.Archival.WalRecord record)
    {
        try
        {
            return record.DeserializePayload<Domain.Events.MarketEvent>() is not null;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Composes the pipeline-backed publisher chain (dual-path pipeline, metrics facade, and
    /// optional canonicalization) that <see cref="QualityMonitoringPublisher"/> decorates.
    /// </summary>
    private static IMarketEventPublisher BuildCorePublisher(IServiceProvider sp)
    {
        // Check if canonicalization should wrap the publisher
        var canonPublisher = sp.GetService<CanonicalizingPublisher>();
        if (canonPublisher is not null)
        {
            var configStore = sp.GetRequiredService<ConfigStore>();
            var config = configStore.Load();
            if (config.Canonicalization is { Enabled: true })
            {
                PrometheusMetrics.RegisterCanonicalizationSource(canonPublisher.GetMetricsSnapshot);
                return canonPublisher;
            }
        }

        var metrics = sp.GetRequiredService<IEventMetrics>();
        IMarketEventPublisher innerPublisher = sp.GetRequiredService<DualPathEventPipeline>();
        IMarketEventPublisher publisher = new PipelinePublisher(
            innerPublisher,
            metrics);

        var pipelineConfigStore = sp.GetRequiredService<ConfigStore>();
        var pipelineConfig = pipelineConfigStore.Load();

        if (pipelineConfig.Canonicalization is { Enabled: true })
        {
            var canonConfig = pipelineConfig.Canonicalization;
            var symbolRegistry = sp.GetService<Contracts.Catalog.ICanonicalSymbolRegistry>();
            if (symbolRegistry is null)
            {
                Log.ForContext<EventPipeline>().Warning(
                    "Canonicalization enabled but ICanonicalSymbolRegistry not registered; skipping");
                return publisher;
            }
            var conditionsPath = canonConfig.ConditionCodesPath
                ?? Path.Combine(AppContext.BaseDirectory, "config", "condition-codes.json");
            var conditions = ConditionCodeMapper.LoadFromFile(conditionsPath);
            var venuesPath = canonConfig.VenueMappingPath
                ?? Path.Combine(AppContext.BaseDirectory, "config", "venue-mapping.json");
            var venues = VenueMicMapper.LoadFromFile(venuesPath);
            var securityIdLookup = sp.GetService<ICanonicalSecurityIdLookup>();
            var canonicalizer = new EventCanonicalizer(
                symbolRegistry, conditions, venues, (byte)canonConfig.Version, securityIdLookup);

            CanonicalizationMetrics.SetActiveVersion(canonConfig.Version);

            var canonicalizing = new CanonicalizingPublisher(
                publisher, canonicalizer, canonConfig.PilotSymbols, canonConfig.EnableDualWrite);
            PrometheusMetrics.RegisterCanonicalizationSource(canonicalizing.GetMetricsSnapshot);
            publisher = canonicalizing;

            Log.ForContext<EventPipeline>().Information(
                "Canonicalization enabled (version={Version}, pilotSymbols={PilotCount}, dualWrite={DualWrite})",
                canonConfig.Version,
                canonConfig.PilotSymbols?.Length ?? 0,
                canonConfig.EnableDualWrite);
        }

        return publisher;
    }

    /// <summary>
    /// Converts an optional configured timeout (in seconds) to a <see cref="TimeSpan"/>, treating
    /// null or non-positive values as unset so the pipeline applies its built-in default.
    /// </summary>
    private static TimeSpan? ToPositiveTimeout(int? seconds)
        => seconds is > 0 ? TimeSpan.FromSeconds(seconds.Value) : null;

    /// <summary>
    /// Resolves each sink ID from the <paramref name="activeIds"/> list using the
    /// <paramref name="registry"/> and the DI service provider.
    /// </summary>
    private static IReadOnlyList<IStorageSink> BuildSinksFromRegistry(
        IReadOnlyList<string> activeIds,
        StorageSinkRegistry registry,
        IServiceProvider sp)
    {
        var sinks = new List<IStorageSink>(activeIds.Count);
        foreach (var id in activeIds)
        {
            if (!registry.TryGetSink(id, out var metadata) || metadata is null)
            {
                Log.Warning(
                    "StorageSink plugin '{SinkId}' is listed in Storage.Sinks but was not found " +
                    "in the StorageSinkRegistry — ensure the assembly containing the " +
                    "[StorageSink(\"{SinkId}\")] class is scanned at startup. Skipping.",
                    id, id);
                continue;
            }

            var instance = sp.GetService(metadata.ImplementationType) as IStorageSink
                ?? (IStorageSink)ActivatorUtilities.CreateInstance(sp, metadata.ImplementationType);

            sinks.Add(instance);
        }

        return sinks;
    }

    /// <summary>
    /// Configured discrepancy retention bounds, or the defaults when the section is absent or invalid.
    /// An invalid value is logged and ignored rather than stopping the host: retention is evidence,
    /// not a control.
    /// </summary>
    internal static ProviderDiscrepancyRetentionOptions ResolveDiscrepancyRetentionOptions(
        Microsoft.Extensions.Configuration.IConfiguration? configuration)
    {
        if (configuration is null)
            return ProviderDiscrepancyRetentionOptions.Default;
        try
        {
            return ProviderDiscrepancyRetentionOptions.Parse(key => configuration[key]);
        }
        catch (ArgumentException ex)
        {
            Log.ForContext<PipelineFeatureRegistration>().Warning(
                "{Section} is invalid ({Reason}); using default discrepancy retention",
                ProviderDiscrepancyRetentionOptions.SectionKey, ex.Message);
            return ProviderDiscrepancyRetentionOptions.Default;
        }
    }

    /// <summary>
    /// Saved tolerances, or the built-in defaults when the section is absent or out of bounds. An
    /// out-of-bounds file edit never widens tolerances silently; it is logged and ignored.
    /// </summary>
    internal static CrossProviderTolerancePolicy ResolveCrossProviderPolicy(AppConfig config)
    {
        var policy = CrossProviderTolerancePolicy.FromConfig(config);
        try
        {
            policy.Validate();
            return policy;
        }
        catch (ArgumentException ex)
        {
            Log.ForContext<PipelineFeatureRegistration>().Warning(
                "DataQuality.CrossProvider is outside supported bounds ({Reason}); using default cross-provider tolerances",
                ex.Message);
            return CrossProviderTolerancePolicy.Default;
        }
    }
}

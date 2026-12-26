using Meridian.Contracts.StrategyEngine;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

/// <summary>Describes the Designer strategy for discovery and run validation.</summary>
public sealed class DesignerStrategyDefinitionProvider(StrategyDesignService designService) : IStrategyEngineDefinitionProvider
{
    public IReadOnlyList<StrategyEngineDefinition> GetDefinitions()
        => designService.GetTemplates().Select(CreateDesignerDefinition).ToArray();

    private static StrategyEngineDefinition CreateDesignerDefinition(StrategyDesignTemplate template)
    {
        var document = template.Document;
        var fieldRefs = document.Cells
            .SelectMany(static cell => cell.FieldRefs ?? Array.Empty<string>())
            .Where(static field => !string.IsNullOrWhiteSpace(field))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static field => field, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new StrategyEngineDefinition(
            StrategyId: document.DocumentId,
            Version: document.Version,
            Name: document.Name,
            Type: StrategyEngineStrategyType.VisualDesigner,
            Description: document.Description,
            AssetUniverse: document.Universe,
            RequiredDataInputs:
            [
                new(
                    DependencyId: "designer-dataset",
                    Kind: StrategyEngineDataDependencyKind.PriceBars,
                    Description: document.DatasetReference,
                    Granularity: "strategy-designer",
                    MissingDataPolicy: StrategyEngineMissingDataPolicy.Block,
                    RequiredFields: fieldRefs)
            ],
            ParameterSchema:
            [
                new(
                    Name: "datasetFingerprint",
                    Type: StrategyEngineParameterType.String,
                    DefaultValue: null,
                    Description: "Fingerprint of dataset reference, universe, fields, and strategy version.",
                    DisplayLabel: "Dataset fingerprint",
                    IsRequired: false),
                new(
                    Name: "operatorNotes",
                    Type: StrategyEngineParameterType.String,
                    DefaultValue: null,
                    Description: "Operator rationale retained with the run request.",
                    DisplayLabel: "Operator notes",
                    IsRequired: false)
            ],
            SupportedModes:
            [
                StrategyEngineRunMode.Backtest,
                StrategyEngineRunMode.Replay,
                StrategyEngineRunMode.ReviewOnly,
                StrategyEngineRunMode.PaperValidation
            ],
            Owner: "Strategy Designer",
            Source: template.SourcePrototype,
            UiMetadata: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["route"] = "/workstation/strategy/designer",
                ["category"] = template.Category,
                ["tags"] = string.Join(",", template.Tags)
            });
    }
}

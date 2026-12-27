using FluentAssertions;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.Tests.Extensibility;

/// <summary>Supply a recognized source, an equivalent filename and the other registered formats.</summary>
internal static class StatementConnectorContract
{
    public static async Task VerifyAsync(IStatementConnector parser, StatementSourceDocument source,
        StatementSourceDocument renamed, params IStatementConnector[] others)
    {
        var id = parser.Descriptor.ConnectorId;
        parser.Descriptor.SupportsFileImport.Should().BeTrue();
        var first = new StatementConnectorRegistry([parser, .. others]);
        var last = new StatementConnectorRegistry([.. others.Reverse(), parser]);
        first.Resolve(id.ToUpperInvariant()).Should().BeSameAs(parser);
        first.Detect(source).Should().BeSameAs(parser);
        last.Detect(renamed).Should().BeSameAs(parser);
        var duplicate = () => new StatementConnectorRegistry([parser, parser]);
        duplicate.Should().Throw<InvalidOperationException>().WithMessage($"*{id}*");

        var parsed = await parser.ParseAsync(source);
        parsed.ConnectorId.Should().Be(id);
        parsed.HasErrors.Should().BeFalse();
        parsed.Records.Should().NotBeEmpty();
        var replay = await parser.ParseAsync(renamed);
        replay.Records.Should().BeEquivalentTo(parsed.Records, options => options.WithStrictOrdering());
        replay.ProfileId.Should().Be(parsed.ProfileId);
        replay.Fingerprint.Should().BeEquivalentTo(parsed.Fingerprint);
        replay.ExecutedMappingFingerprint.Should().Be(parsed.ExecutedMappingFingerprint);
    }
}

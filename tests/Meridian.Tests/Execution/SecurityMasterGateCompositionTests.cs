using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// The pre-trade identity gate is always composed. Observe-only is the default and leaves every order
/// as it was; enforcement is a configuration choice.
/// </summary>
public sealed class SecurityMasterGateCompositionTests
{
    private static readonly Guid Identity = Guid.NewGuid();

    [Fact]
    public async Task DefaultComposition_RegistersAnObservingGate_ThatChangesNoOrder()
    {
        var resolver = Resolver(SecurityResolutionStatus.Ambiguous);
        await using var provider = Compose(resolver);

        var gate = provider.GetRequiredService<ISecurityMasterGate>();
        var result = await gate.CheckAsync("DUP");

        gate.Should().BeOfType<ObserveOnlySecurityMasterGate>();
        result.Should().Be(new SecurityMasterGateResult(true));
        await resolver.Received(1).ResolveCanonicalAsync(
            Arg.Is<ResolveSecurityRequest>(request => request.IdentifierValue == "DUP"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Observing_AResolvedSymbol_DoesNotSupplyItsIdentity()
    {
        await using var provider = Compose(Resolver(SecurityResolutionStatus.Resolved));

        var result = await provider.GetRequiredService<ISecurityMasterGate>().CheckAsync("AAPL");

        result.IsApproved.Should().BeTrue();
        result.SecurityId.Should().BeNull("fills keep their current ledger accounts until the gate is enforced");
    }

    [Fact]
    public async Task Observing_AFailingSecurityMaster_DoesNotHoldTheOrder()
    {
        var resolver = Substitute.For<ISecurityResolver>();
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("database unavailable"));
        await using var provider = Compose(resolver);

        (await provider.GetRequiredService<ISecurityMasterGate>().CheckAsync("AAPL")).IsApproved.Should().BeTrue();
    }

    [Fact]
    public async Task Observing_ACancelledOrder_StaysCancelled()
    {
        await using var provider = Compose(Resolver(SecurityResolutionStatus.Resolved));

        var check = () => provider.GetRequiredService<ISecurityMasterGate>().CheckAsync("AAPL", new CancellationToken(canceled: true));

        await check.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Enforcing_CarriesTheIdentity_AndRefusesAnAmbiguousSymbol()
    {
        await using var resolved = Compose(Resolver(SecurityResolutionStatus.Resolved), SecurityMasterGateMode.Enforce);
        await using var ambiguous = Compose(Resolver(SecurityResolutionStatus.Ambiguous), SecurityMasterGateMode.Enforce);

        (await resolved.GetRequiredService<ISecurityMasterGate>().CheckAsync("AAPL")).SecurityId.Should().Be(Identity);
        (await ambiguous.GetRequiredService<ISecurityMasterGate>().CheckAsync("DUP")).IsApproved.Should().BeFalse();
    }

    [Theory]
    [InlineData(SecurityMasterGateMode.ObserveOnly, true)]
    [InlineData(SecurityMasterGateMode.Enforce, false)]
    public async Task WithoutASecurityMaster_OnlyEnforcementRefuses(SecurityMasterGateMode mode, bool approved)
    {
        await using var provider = Compose(resolver: null, mode);

        (await provider.GetRequiredService<ISecurityMasterGate>().CheckAsync("AAPL")).IsApproved.Should().Be(approved);
    }

    private static ISecurityResolver Resolver(SecurityResolutionStatus status)
    {
        var resolver = Substitute.For<ISecurityResolver>();
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>()).Returns(status switch
        {
            SecurityResolutionStatus.Resolved => SecurityCanonicalResolution.Resolve(Identity),
            _ => new SecurityCanonicalResolution(SecurityResolutionStatus.Ambiguous, null, [Identity, Guid.NewGuid()])
        });
        return resolver;
    }

    private static ServiceProvider Compose(ISecurityResolver? resolver, SecurityMasterGateMode? mode = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (resolver is not null)
            services.AddSingleton(resolver);
        services.AddBrokerageExecution(config => config.SecurityMasterGateMode = mode ?? config.SecurityMasterGateMode);
        return services.BuildServiceProvider();
    }
}

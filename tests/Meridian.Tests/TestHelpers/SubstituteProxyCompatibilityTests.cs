using FluentAssertions;
using NSubstitute;

namespace Meridian.Tests.TestHelpers;

/// <summary>
/// Guards the proxy library every substitute is built on. Castle.Core 5.2.x cannot invoke
/// interface default members (castleproject/Core#684): each call throws ArgumentNullException
/// ("Value cannot be null. (Parameter 'type')"). Moq 4.21 pulled that version in and broke
/// about 1,400 tests across the suite, so Moq was removed (ci-health-021). If this test fails,
/// a dependency has moved Castle.Core onto an affected version; pin or upgrade it before merging.
/// </summary>
public sealed class SubstituteProxyCompatibilityTests
{
    public interface IDefaultMemberProbe
    {
        int Required();

        int Derived() => Required() + 1;
    }

    [Fact]
    public void Substitute_ConfiguresAndCallsInterfaceDefaultMembers()
    {
        var probe = Substitute.For<IDefaultMemberProbe>();
        probe.Required().Returns(41);
        probe.Derived().Returns(42);

        probe.Derived().Should().Be(42, "a substitute must proxy interface default members");
        _ = probe.Received(1).Derived();
    }
}

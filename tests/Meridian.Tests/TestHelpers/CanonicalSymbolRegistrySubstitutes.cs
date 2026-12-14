using Meridian.Contracts.Catalog;
using NSubstitute;

namespace Meridian.Tests.TestHelpers;

internal static class CanonicalSymbolRegistrySubstitutes
{
    /// <summary>
    /// A registry substitute whose unconfigured symbol lookups return null (no mapping), as the
    /// Moq mocks these tests were written against did. NSubstitute would otherwise answer ""
    /// for every string, which the resolvers treat as a mapping. Configure hits on top.
    /// </summary>
    public static ICanonicalSymbolRegistry Unresolved()
    {
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        registry.ResolveToCanonical(Arg.Any<string>()).Returns((string?)null);
        registry.TryResolve(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        registry.TryResolveWithProvider(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        registry.GetProviderSymbol(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        return registry;
    }
}

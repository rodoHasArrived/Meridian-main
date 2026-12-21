using FluentAssertions;
using Meridian.Ui.Shared.Endpoints;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class PackagingDestinationTests
{
    [Fact]
    public void Import_RestrictsDestinationsToRootOrDedicatedSubdirectory()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            bool Allowed(string requested) => PackagingEndpoints.TryResolveImportDestination(requested, root.FullName, out _);

            Allowed("imports/a").Should().BeTrue();
            Allowed(root.FullName).Should().BeTrue();
            Allowed(".mdc").Should().BeFalse();
            Allowed("_wal").Should().BeFalse();
            Allowed("imports/../.mdc").Should().BeFalse();
            if (!OperatingSystem.IsWindows())
            {
                root.CreateSubdirectory(".mdc");
                Directory.CreateSymbolicLink(Path.Combine(root.FullName, "imports"), Path.Combine(root.FullName, ".mdc"));
                Allowed("imports/a").Should().BeFalse();
            }
        }
        finally
        {
            root.Delete(true);
        }
    }
}

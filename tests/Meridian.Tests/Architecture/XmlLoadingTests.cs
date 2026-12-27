using Mono.Cecil;
using Xunit;

namespace Meridian.Tests.Architecture;

public sealed class XmlLoadingTests
{
    [Fact]
    public void ProductionAssemblies_OnlyLoadXDocumentThroughXmlReader()
    {
        var violations = new List<string>();
        var paths = Directory.GetFiles(AppContext.BaseDirectory, "Meridian*.dll")
            .Where(path => !Path.GetFileName(path).Contains("Test", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(paths);
        foreach (var path in paths)
        {
            using var module = ModuleDefinition.ReadModule(path);
            foreach (var method in module.GetMemberReferences().OfType<MethodReference>())
            {
                if (method.DeclaringType.FullName == "System.Xml.Linq.XDocument" &&
                    (method.Name == "Parse" || (method.Name is "Load" or "LoadAsync" &&
                        method.Parameters[0].ParameterType.FullName != "System.Xml.XmlReader")))
                    violations.Add($"{module.Name} calls {method.FullName}");
            }
        }
        Assert.Empty(violations);
    }
}

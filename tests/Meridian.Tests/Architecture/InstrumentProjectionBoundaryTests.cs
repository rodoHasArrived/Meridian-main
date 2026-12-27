using Meridian.Instruments;
using Mono.Cecil;
using Xunit;

namespace Meridian.Tests.Architecture;

[Trait("Category", "Architecture")]
public sealed class InstrumentProjectionBoundaryTests
{
    private static readonly string[] ForbiddenReferences =
    [
        "Meridian.Storage.Ledger.", "Meridian.Ledger.", "Meridian.FinancialOperations.Ledger.",
        "System.IServiceProvider", "Microsoft.Extensions.DependencyInjection."
    ];

    [Fact]
    public void Calculators_HaveNoDirectPostingOrServiceLocationDependency()
    {
        var calculators = new List<string>();
        var violations = new List<string>();
        var contract = typeof(IInstrumentProjectionModule).FullName;
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "Meridian*.dll")
            .Where(path => !Path.GetFileName(path).Contains("Test", StringComparison.Ordinal)))
        {
            using var module = ModuleDefinition.ReadModule(path);
            if (!module.GetTypeReferences().Any(type => type.FullName == contract) &&
                module.GetType(contract) is null)
                continue;

            foreach (var type in module.GetTypes().Where(type => type.FullName == contract ||
                         type.FullName == typeof(InstrumentProjectionInput).FullName ||
                         type.Interfaces.Any(item => item.InterfaceType.FullName == contract)))
            {
                if (type.IsClass && type.Interfaces.Any(item => item.InterfaceType.FullName == contract))
                    calculators.Add(type.FullName);
                foreach (var dependency in DirectDependencies(type).Where(IsPostingDependency))
                    violations.Add($"{type.FullName} depends on {dependency}");
            }
        }

        Assert.Contains("Meridian.Application.SecurityMaster.CashFlow.BondInstrumentModule", calculators);
        Assert.Empty(violations);
    }

    [Theory]
    [InlineData("System.Threading.Tasks.Task Meridian.Storage.Ledger.ILedgerJournalStore::AppendAsync()")]
    [InlineData("System.IServiceProvider")]
    [InlineData("Meridian.Ledger.FundLedger")]
    public void Detector_RejectsPostingDependencies(string member) => Assert.True(IsPostingDependency(member));

    private static bool IsPostingDependency(string signature)
        => ForbiddenReferences.Any(part => signature.Contains(part, StringComparison.Ordinal));

    private static IEnumerable<string> DirectDependencies(TypeDefinition type)
    {
        foreach (var field in type.Fields)
            yield return field.FieldType.FullName;
        foreach (var method in type.Methods)
        {
            yield return method.FullName;
            if (!method.HasBody)
                continue;
            foreach (var instruction in method.Body.Instructions)
                if (instruction.Operand is MemberReference reference)
                    yield return reference.FullName;
        }
        foreach (var nested in type.NestedTypes)
            foreach (var reference in DirectDependencies(nested))
                yield return reference;
    }
}

using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Application.FundStructure;
using Meridian.Contracts.FundStructure;
using Meridian.Ui.Shared.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class FundStructureSetupViewModelTests
{
    [Fact]
    public async Task NewDraft_CannotPreviewOrCreateExampleRecords()
    {
        var viewModel = CreateViewModel();

        Assert.All(new[]
        {
            viewModel.OrganizationCode, viewModel.OrganizationName, viewModel.BusinessCode, viewModel.BusinessName,
            viewModel.ClientOrFundCode, viewModel.ClientOrFundName, viewModel.LegalEntityCode, viewModel.LegalEntityName,
            viewModel.BaseCurrency, viewModel.Jurisdiction, viewModel.RegistrationNumber, viewModel.BeneficialOwnerName,
            viewModel.BeneficialOwnerPercent, viewModel.InitialLifecycleEventSummary, viewModel.VehicleCode, viewModel.VehicleName,
            viewModel.PortfolioCode, viewModel.PortfolioName, viewModel.AccountCode, viewModel.AccountDisplayName,
            viewModel.Institution, viewModel.LedgerReference
        }, value => Assert.Empty(value));
        Assert.Null(viewModel.BusinessKind);
        Assert.Null(viewModel.CreateClient);
        Assert.Null(viewModel.AccountType);
        Assert.Null(viewModel.LegalEntityType);
        Assert.Null(viewModel.LegalEntityForm);
        Assert.Null(viewModel.LegalEntityLifecycleStatus);
        Assert.Null(viewModel.InitialLifecycleEventKind);
        Assert.Null(viewModel.IsControlPerson);
        Assert.True(viewModel.HasBlockingIssues);
        Assert.False(viewModel.CreateStructureCommand.CanExecute(null));
        Assert.Null(viewModel.BuildDraft());
        Assert.Empty(viewModel.PreviewNodes);
        await viewModel.CreateStructureCommand.ExecuteAsync(null);
        Assert.False(viewModel.HasResult);
    }

    [Fact]
    public void ExplicitChoices_EnablePreviewWithoutInventingOwnership()
    {
        var viewModel = CompleteDraft();

        Assert.False(viewModel.HasBlockingIssues);
        Assert.True(viewModel.CreateStructureCommand.CanExecute(null));
        Assert.Contains(viewModel.PreviewNodes, node => node.Kind == FundStructureNodeKindDto.InvestmentPortfolio);
        var draft = Assert.IsType<FundStructureSetupDraftDto>(viewModel.BuildDraft());
        Assert.Equal(BusinessKindDto.Hybrid, draft.BusinessLane.BusinessKind);
        Assert.Equal(AccountTypeDto.Custody, draft.AccountHandoff.AccountType);
        Assert.Null(draft.EffectiveFrom);
        Assert.Null(draft.LegalEntity.RegistrationNumber);
        Assert.Null(draft.LegalEntity.InitialLifecycleEventSummary);
        Assert.Empty(draft.LegalEntity.BeneficialOwners ?? []);
        Assert.Null(draft.AccountHandoff.Institution);
        Assert.Null(draft.AccountHandoff.LedgerReference);

        viewModel.LegalEntityLifecycleStatus = null;
        Assert.False(viewModel.CreateStructureCommand.CanExecute(null));
        Assert.Empty(viewModel.PreviewNodes);
        Assert.Equal("Example Holdings", viewModel.LegalEntityName);
    }

    [Fact]
    public void RequiredFieldChange_UpdatesValidationAndDisablesCreateCommand()
    {
        var viewModel = CompleteDraft();

        viewModel.OrganizationCode = string.Empty;

        Assert.True(viewModel.HasBlockingIssues);
        Assert.False(viewModel.CreateStructureCommand.CanExecute(null));
        Assert.Contains(viewModel.ValidationIssues, issue => issue.FieldPath == "organization.code");
    }

    [Fact]
    public async Task CreateStructureCommand_ValidDraft_CreatesResultSummary()
    {
        var viewModel = CompleteDraft();

        await viewModel.CreateStructureCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasResult);
        Assert.Contains("Income Portfolio", viewModel.ResultSummary, StringComparison.Ordinal);
        Assert.False(viewModel.CreateStructureCommand.CanExecute(null));
        Assert.False(viewModel.ValidateDraftCommand.CanExecute(null));
        Assert.Equal("Example Holdings", viewModel.LegalEntityName);
        viewModel.LegalEntityName = string.Empty;
        Assert.False(viewModel.HasResult);
        Assert.True(viewModel.ValidateDraftCommand.CanExecute(null));
        Assert.False(viewModel.CreateStructureCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    public async Task FreshDraft_AfterReload_PreservesRecordedOwnership(string? percent)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "structure.json");
            var original = CompleteDraft(path);
            original.RegistrationNumber = "ON-2721";
            original.BeneficialOwnerName = "Example Partner";
            original.BeneficialOwnerPercent = percent ?? string.Empty;
            original.IsControlPerson = false;
            await original.CreateStructureCommand.ExecuteAsync(null);
            Assert.True(original.HasResult);

            var reloaded = new InMemoryFundStructureService(new InMemoryFundAccountService(), path);
            var fresh = new FundStructureSetupViewModel(new FundStructureSetupWorkflowService(reloaded));
            Assert.Empty(fresh.RegistrationNumber);
            Assert.Empty(fresh.BeneficialOwnerName);
            fresh.OrganizationName = "A different organization";
            Assert.False(fresh.CreateStructureCommand.CanExecute(null));
            var graph = await reloaded.GetOrganizationStructureAsync(new OrganizationStructureQuery(ActiveOnly: false));
            var saved = Assert.Single(graph.Entities);
            Assert.Equal("ON-2721", saved.RegistrationNumber);
            var owner = Assert.Single(saved.BeneficialOwners!);
            Assert.Equal("Example Partner", owner.OwnerName);
            Assert.False(owner.IsControlPerson);
            Assert.Equal(percent is null ? (decimal?)null : 0m, owner.OwnershipPercent);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("25oops")]
    [InlineData("1,5")]
    [InlineData("-1")]
    [InlineData("101")]
    [InlineData("100.00000000000000000000000000001")]
    [InlineData("24.99999999999999999999999999999")]
    [InlineData("0.00000000000000000000000000001")]
    public void InvalidOwnership_CannotBeSilentlyDropped(string text)
    {
        var viewModel = CompleteDraft();
        viewModel.BeneficialOwnerPercent = "25";
        Assert.False(viewModel.CreateStructureCommand.CanExecute(null));
        viewModel.BeneficialOwnerName = "Example Partner";
        Assert.False(viewModel.CreateStructureCommand.CanExecute(null));
        viewModel.IsControlPerson = false;
        Assert.True(viewModel.CreateStructureCommand.CanExecute(null));
        viewModel.BeneficialOwnerPercent = text;
        Assert.False(viewModel.CreateStructureCommand.CanExecute(null));
        Assert.Empty(viewModel.PreviewNodes);
    }

    [Fact]
    public void Currency_RequiresThreeLettersBeforePreview()
    {
        var viewModel = CompleteDraft();
        viewModel.BaseCurrency = "123";
        Assert.False(viewModel.CreateStructureCommand.CanExecute(null));
        Assert.Empty(viewModel.PreviewNodes);
        viewModel.BaseCurrency = "cad";
        Assert.True(viewModel.CreateStructureCommand.CanExecute(null));
    }

    [Fact]
    public void UnknownOwnershipPercent_RemainsDistinctFromZero()
    {
        var viewModel = CompleteDraft();
        viewModel.BeneficialOwnerName = "Example Partner";
        viewModel.IsControlPerson = false;
        var unknown = Assert.Single(viewModel.BuildDraft()!.LegalEntity.BeneficialOwners!);
        Assert.Null(unknown.OwnershipPercent);
        Assert.False(unknown.IsControlPerson);
        viewModel.BeneficialOwnerPercent = "0";
        Assert.Equal(0m, Assert.Single(viewModel.BuildDraft()!.LegalEntity.BeneficialOwners!).OwnershipPercent);
        viewModel.BeneficialOwnerPercent = ".500";
        Assert.Equal(0.5m, Assert.Single(viewModel.BuildDraft()!.LegalEntity.BeneficialOwners!).OwnershipPercent);
    }

    [Fact]
    public void LegalEntityProfileChanges_UpdateDraftAndSummary()
    {
        var viewModel = CompleteDraft();

        viewModel.LegalEntityForm = LegalEntityFormDto.LimitedLiabilityCompany;
        viewModel.LegalEntityLifecycleStatus = LegalEntityLifecycleStatusDto.Restructuring;
        viewModel.RegistrationNumber = "DE-SPV-123";
        viewModel.BeneficialOwnerName = "Co-investor LLC";
        viewModel.BeneficialOwnerPercent = "25.5";
        viewModel.IsControlPerson = true;
        viewModel.InitialLifecycleEventKind = LegalEntityLifecycleEventKindDto.SpvRollup;

        var draft = Assert.IsType<FundStructureSetupDraftDto>(viewModel.BuildDraft());

        Assert.Equal(LegalEntityFormDto.LimitedLiabilityCompany, draft.LegalEntity.LegalForm);
        Assert.Equal(LegalEntityLifecycleStatusDto.Restructuring, draft.LegalEntity.LifecycleStatus);
        Assert.Equal("DE-SPV-123", draft.LegalEntity.RegistrationNumber);
        Assert.Contains(draft.LegalEntity.BeneficialOwners ?? [], owner => owner.OwnerName == "Co-investor LLC" && owner.OwnershipPercent == 25.5m && owner.IsControlPerson);
        Assert.Equal(LegalEntityLifecycleEventKindDto.SpvRollup, draft.LegalEntity.InitialLifecycleEventKind);
        Assert.Contains("LimitedLiabilityCompany", viewModel.LegalEntityProfileSummary, StringComparison.Ordinal);
    }

    private static FundStructureSetupViewModel CompleteDraft(string? path = null)
    {
        var model = CreateViewModel(path);
        model.OrganizationCode = "ORG-A";
        model.OrganizationName = "Example Group";
        model.BaseCurrency = "CAD";
        model.BusinessCode = "BUS-A";
        model.BusinessName = "Example Advisors";
        model.BusinessKind = BusinessKindDto.Hybrid;
        model.CreateClient = false;
        model.ClientOrFundCode = "FND-A";
        model.ClientOrFundName = "Example Income";
        model.LegalEntityType = LegalEntityTypeDto.Vehicle;
        model.LegalEntityForm = LegalEntityFormDto.Corporation;
        model.LegalEntityLifecycleStatus = LegalEntityLifecycleStatusDto.Restructuring;
        model.InitialLifecycleEventKind = LegalEntityLifecycleEventKindDto.Amendment;
        model.LegalEntityCode = "ENT-A";
        model.LegalEntityName = "Example Holdings";
        model.Jurisdiction = "CA-ON";
        model.VehicleCode = "VEH-A";
        model.VehicleName = "Example Vehicle";
        model.PortfolioCode = "PF-A";
        model.PortfolioName = "Income Portfolio";
        model.AccountCode = "CASH-A";
        model.AccountDisplayName = "Income Cash";
        model.AccountType = AccountTypeDto.Custody;
        return model;
    }

    private static FundStructureSetupViewModel CreateViewModel(string? path = null)
    {
        var accountService = new InMemoryFundAccountService();
        var structureService = new InMemoryFundStructureService(accountService, path);
        return new FundStructureSetupViewModel(new FundStructureSetupWorkflowService(structureService));
    }
}

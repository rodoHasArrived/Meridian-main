#if WINDOWS
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class StatementActionsViewModelTests
{
    [Fact]
    public async Task BankRecovery_BindsAccountVersionAndReasonAndClearsSession()
    {
        var account = new StatementImportAccountDto(Guid.NewGuid(), "BANK", "Synthetic") { SupportsBankPublication = true };
        var delivery = new StatementPublicationRun(Guid.NewGuid(), account.AccountId, new(2026, 1, 31), 1,
            "USD", "Upload", "bank-csv-v1", 1, "digest", StatementPublicationStatus.Retryable, 2,
            new(1, 1), DateTimeOffset.UtcNow);
        RetryStatementPublicationRequest? sent = null;
        using var api = new ApiClientService(new StubFactory(async request =>
        {
            request.RequestUri!.AbsolutePath.Should().Contain(account.AccountId.ToString("D"));
            if (request.Method == HttpMethod.Get)
                return Json(new[] { delivery });
            request.RequestUri.AbsolutePath.Should().EndWith($"/{delivery.RunId:D}/retry");
            sent = await request.Content!.ReadFromJsonAsync<RetryStatementPublicationRequest>();
            delivery = delivery with
            {
                Status = StatementPublicationStatus.Published, ReceiptId = Guid.NewGuid(), BatchId = Guid.NewGuid(), Version = 3
            };
            return Json(delivery);
        }));
        var vm = new StatementActionsViewModel(new(api), (_, _) => Task.CompletedTask) { Account = account };
        await vm.LoadDeliveriesCommand.ExecuteAsync(null);
        vm.Delivery = vm.Deliveries.Single();
        vm.CanRetryPublication.Should().BeFalse();
        vm.RetryReason = "  Recovered storage  ";
        vm.CanRetryPublication.Should().BeTrue();
        await vm.RetryPublicationCommand.ExecuteAsync(null);
        sent.Should().Be(new RetryStatementPublicationRequest(2, "Recovered storage"));
        vm.Deliveries.Single().Status.Should().Be(StatementPublicationStatus.Published);
        vm.ResetSession();
        vm.Deliveries.Should().BeEmpty();
        vm.RetryReason.Should().BeEmpty();
    }

    [Fact]
    public async Task ManualMatch_SubmitsWholeVersionedCasesAndShowsRetainedGroup()
    {
        StatementMatchCandidateDto[] members =
        [
            Candidate("pair", true, "120500"),
            Candidate("pair", false, "70000"),
            Candidate("other", false, "50500")
        ];
        StatementManualMatchRequestDto? submitted = null;
        var workspace = new StatementManualMatchWorkspaceDto("run-42", "account", "external", members, [], true);
        using var api = new ApiClientService(new StubFactory(async request =>
        {
            if (request.Method == HttpMethod.Get)
                return Json(workspace);
            submitted = await request.Content!.ReadFromJsonAsync<StatementManualMatchRequestDto>();
            return Json(workspace with
            {
                Candidates = [],
                Groups = [new("group-1", "operator", "Split settlement", DateTimeOffset.UnixEpoch, members)]
            });
        }));
        string? refreshed = null;
        var vm = new StatementActionsViewModel(new(api), (run, _) => { refreshed = run; return Task.CompletedTask; })
        {
            RunId = "run-42"
        };

        await vm.LoadCandidatesCommand.ExecuteAsync(null);
        vm.StatementLines.Should().ContainSingle(vm.Feedback);
        vm.StatementLines[0].Toggle.Selected = true;
        vm.LedgerLines[0].Toggle.Selected.Should().BeTrue();
        vm.SelectionText.Should().Contain("50500 USD");
        vm.CanMatch.Should().BeFalse();

        vm.LedgerLines[1].Toggle.Selected = true;
        vm.CanMatch.Should().BeFalse("rationale is mandatory even when the amount balances");
        vm.Reason = "Split settlement";
        vm.CanMatch.Should().BeTrue();
        await vm.MatchCommand.ExecuteAsync(null);

        submitted!.Selection.Should().BeEquivalentTo(new StatementMatchSelectionDto[] { new("pair", 7), new("other", 7) });
        submitted.Reason.Should().Be("Split settlement");
        refreshed.Should().Be("run-42");
        vm.Workspace!.Groups.Single().Actor.Should().Be("operator");
        vm.CanMatch.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, "USD", "0")]
    [InlineData(true, "CAD", "0")]
    [InlineData(true, "USD", "1")]
    public async Task ManualMatch_DisallowsReadOnlyAndIncompatibleSelections(bool mayMatch, string currency, string quantity)
    {
        var workspace = new StatementManualMatchWorkspaceDto("run", "account", "external",
            [Candidate("one", true, "500"), Candidate("two", false, "500") with { Currency = currency, Quantity = quantity }],
            [], mayMatch);
        using var api = new ApiClientService(new StubFactory(_ => Task.FromResult(Json(workspace))));
        var vm = new StatementActionsViewModel(new(api), NoRefresh) { RunId = "run" };

        await vm.LoadCandidatesCommand.ExecuteAsync(null);
        vm.StatementLines[0].Toggle.Selected = true;
        vm.LedgerLines[0].Toggle.Selected = true;
        vm.Reason = "Test selection";
        vm.CanMatch.Should().BeFalse();
        vm.RunId = "another run";
        vm.StatementLines.Should().BeEmpty();
        vm.LedgerLines.Should().BeEmpty();
        vm.Workspace.Should().BeNull();
        vm.Reason.Should().BeEmpty();
    }

    [Fact]
    public async Task BankReport_ResumesOnlyTheSelectedComparisonAndClearsOnRunChange()
    {
        var posts = 0;
        string? refreshed = null;
        using var api = new ApiClientService(new StubFactory(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                request.RequestUri!.AbsolutePath.Should().EndWith("/report-1/resume");
                posts++;
            }
            return Task.FromResult(Json(new StatementReconciliationReportWorkflowDto(
                WorkflowId: "report-1", StatementRunId: posts == 0 ? "first" : "second",
                Status: StatementReconciliationReportWorkflowStatusDto.Completed)));
        }));
        var vm = new StatementActionsViewModel(new(api), (id, _) =>
        {
            refreshed = id;
            return Task.CompletedTask;
        }) { RunId = "first" };
        vm.SetBankReport("report-1");
        vm.CanResumeBankReport.Should().BeTrue();
        await vm.ResumeBankReportCommand.ExecuteAsync(null);
        posts.Should().Be(1);
        refreshed.Should().Be("second");
        vm.RunId.Should().Be("second");
        vm.CanResumeBankReport.Should().BeFalse();
        vm.RunId = "first";
        vm.SetBankReport("report-1");
        await vm.ResumeBankReportCommand.ExecuteAsync(null);
        posts.Should().Be(1, "the earlier run must only navigate to its successor");
    }

    [Fact]
    public async Task Reconcile_ShowsReadOnlyPreviewWithoutClaimingTheRetainedRunChanged()
    {
        using var api = new ApiClientService(new StubFactory(_ => Task.FromResult(Json(new
        {
            runId = "run",
            matchingPreview = new StatementMatchingPreviewDto(3, 2, false)
        }))));
        var vm = new StatementActionsViewModel(new(api), NoRefresh) { RunId = "run" };
        await vm.ReconcileCommand.ExecuteAsync(null);
        vm.Feedback.Should().Contain("3 matches").And.Contain("2 breaks").And.Contain("unchanged");
    }

    [Fact]
    public async Task Quarantine_RequiresConfirmationUsesReviewedBytesAndCarriesTheRepairId()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "statement.csv");
            await File.WriteAllTextAsync(path, "original");
            var id = Guid.NewGuid();
            var forms = new List<Dictionary<string, string>>();
            using var api = new ApiClientService(new StubFactory(async request =>
            {
                if (request.RequestUri!.AbsolutePath == UiApiRoutes.ReconciliationStatementImportAccounts)
                    return Json(new[] { new StatementImportAccountDto(id, "ALPHA", "Custodian") });
                if (request.RequestUri.AbsolutePath == UiApiRoutes.ReconciliationStatementMappingProfiles)
                    return Json(Array.Empty<StatementMappingProfileDto>());
                var fields = new Dictionary<string, string>();
                foreach (var part in (MultipartFormDataContent)request.Content!)
                    fields.Add(part.Headers.ContentDisposition!.Name!.Trim('"'), await part.ReadAsStringAsync());
                forms.Add(fields);
                if (request.RequestUri.AbsolutePath == UiApiRoutes.ReconciliationStatementImportPreview)
                    return Json(new StatementImportPreviewDto("csv", "CSV", "mapping", "statement.csv", 8, [], [], 197, [],
                        [new("bad-mapping", "Error", 52, "activity", "Unknown activity")], [], "NeedsAttention")
                    {
                        ReviewId = "review-1", QuarantineToken = "signed-token", QuarantinedRows = [52, 53, 54],
                        BankStatement = new("bank", 2, "profile", "file", "normalized", new(2026, 5, 1), 1,
                            "USD", 200, 197, 0, 3, 200m, 15m, null, true)
                    });
                return Json(new StatementImportCommitResultDto("", false, 197, [], 0, 0, "source", "canonical",
                    "Quarantined", "Correct the mapping.") { ReviewId = "review-1", QuarantinedRows = [52, 53, 54] });
            }));
            var vm = new StatementActionsViewModel(new(api), NoRefresh);
            await vm.LoadAccountsCommand.ExecuteAsync(null);
            vm.Accounts.Should().ContainSingle(vm.Feedback);
            vm.Account = vm.Accounts[0];
            vm.FilePath = path;
            vm.ExternalAccount = "EXT";
            vm.Start = vm.End = new DateTime(2026, 5, 1);
            await vm.PreviewStatementCommand.ExecuteAsync(null);
            vm.HasQuarantine.Should().BeTrue(vm.Feedback);
            vm.BankSummary.Should().Contain("Received 200").And.Contain("Rejected 3").And.Contain("Bank columns changed");
            vm.CanCommit.Should().BeFalse();
            vm.ConfirmQuarantine = true;
            vm.CanCommit.Should().BeTrue();

            vm.End = new DateTime(2026, 5, 31);
            vm.BankSummary.Should().BeEmpty();
            vm.CanCommit.Should().BeFalse("changing scope invalidates the prior preview");
            await vm.PreviewStatementCommand.ExecuteAsync(null);
            vm.ConfirmQuarantine.Should().BeFalse();
            vm.ConfirmQuarantine = true;
            await File.WriteAllTextAsync(path, "changed");
            await vm.CommitCommand.ExecuteAsync(null);
            forms.Last()["file"].Should().Be("original");
            forms.Last()["reviewId"].Should().Be("review-1");
            forms.Last()["quarantineToken"].Should().Be("signed-token");
            vm.CanCommit.Should().BeFalse();
            vm.ReceiptText.Should().Contain("52, 53, 54");
            await vm.PreviewStatementCommand.ExecuteAsync(null);
            forms.Last()["retryReviewId"].Should().Be("review-1");
            vm.ResetSession();
            vm.Preview.Should().BeNull();
            vm.Accounts.Should().BeEmpty();
            vm.FilePath.Should().BeEmpty();
        }
        finally
        {
            folder.Delete(true);
        }
    }

    private static StatementMatchCandidateDto Candidate(string id, bool statement, string amount) =>
        new(id, 7, statement, "ref", amount, "USD", "Settlement", new DateOnly(2026, 5, 1), null, "0", $"{id}-{statement}");

    private static Task NoRefresh(string runId, CancellationToken ct) => Task.CompletedTask;

    private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload, JsonSerializerOptions.Web))
    };

    private sealed class StubFactory(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(handle));
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handle(request);
    }
}
#endif

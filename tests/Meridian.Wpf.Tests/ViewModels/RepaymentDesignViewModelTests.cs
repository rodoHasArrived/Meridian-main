using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Wpf.ViewModels.CashFlows;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class RepaymentDesignViewModelTests
{
    private sealed record Expected(string TotalPayments, string InterestDelta, RepaymentDesignPeriod[] Periods);
    private sealed record Fixture(RepaymentDesignDraft Draft, Expected Expected);

    private static Fixture ReadFixture() => JsonSerializer.Deserialize<Fixture>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "repayment-design.json")), JsonSerializerOptions.Web)!;

    private sealed class Files : IRepaymentDesignFiles
    {
        public string? Content { get; set; }
        public Task<string?> OpenAsync(CancellationToken ct) => Task.FromResult(Content);
        public Task<bool> SaveAsync(string filename, string content, CancellationToken ct)
        {
            Content = content;
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task Borrower_reopens_browser_packet_recalculates_and_exports_only_current_terms()
    {
        var fixture = ReadFixture();
        var packet = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "repayment-packet.json"));
        var files = new Files { Content = packet };
        var requests = new List<RepaymentDesignRequest>();
        var view = new RepaymentDesignViewModel((request, ct) =>
        {
            requests.Add(request);
            return Task.FromResult(ApiResponse<RepaymentDesignResponse>.Ok(RepaymentDesign.Evaluate(request, ct)));
        }, files);

        await view.RunCommand.ExecuteAsync("reopen");
        requests.Single().Should().Be(new RepaymentDesignRequest(Packet: packet));
        view.Editor.Snapshot().Should().BeEquivalentTo(fixture.Draft);
        await view.RunCommand.ExecuteAsync("calculate");
        requests.Last().Draft.Should().BeEquivalentTo(fixture.Draft);
        requests.Last().Packet.Should().BeNull();
        view.Result!.Periods.Should().Equal(fixture.Expected.Periods);
        view.Result.TotalPayments.Should().Be(fixture.Expected.TotalPayments);
        view.Result.InterestDelta.Should().Be(fixture.Expected.InterestDelta);
        await view.SaveCommand.ExecuteAsync("packet");
        files.Content.Should().Be(packet);
        await view.SaveCommand.ExecuteAsync("definition");
        files.Content.Should().Be(view.Result.DefinitionJson);
        view.Editor.Forecast[1].Available = "106124";
        view.Result.Should().BeNull();
        view.SaveCommand.CanExecute("packet").Should().BeFalse();
        await view.RunCommand.ExecuteAsync("calculate");
        view.Status.Should().Contain("MaturityUnfunded");
        view.Result.Should().BeNull();

        files.Content = packet.Replace("Budget-7", "Budget-8", StringComparison.Ordinal);
        await view.RunCommand.ExecuteAsync("reopen");
        view.Editor.Forecast[1].Available.Should().Be("106124");
        view.Result.Should().BeNull();
    }

    [Fact]
    public async Task Cancelled_verification_cannot_produce_a_saveable_packet()
    {
        var verified = RepaymentDesign.Evaluate(new(ReadFixture().Draft));
        var pending = new TaskCompletionSource<ApiResponse<RepaymentDesignResponse>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new RepaymentDesignViewModel((_, _) => pending.Task, new Files { Content = verified.Packet });
        var run = view.RunCommand.ExecuteAsync("reopen");
        view.RunCancelCommand.Execute(null);
        pending.SetResult(ApiResponse<RepaymentDesignResponse>.Ok(verified));
        await run;
        view.Result.Should().BeNull();
        view.IsIdle.Should().BeTrue();
        view.SaveCommand.CanExecute("packet").Should().BeFalse();
    }

    [Fact]
    public async Task Editing_during_verification_discards_delayed_response()
    {
        var verified = RepaymentDesign.Evaluate(new(ReadFixture().Draft));
        var pending = new TaskCompletionSource<ApiResponse<RepaymentDesignResponse>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new RepaymentDesignViewModel((_, _) => pending.Task, new Files { Content = verified.Packet });
        var run = view.RunCommand.ExecuteAsync("reopen");
        view.Editor.ForecastRevision = "Updated budget";
        pending.SetResult(ApiResponse<RepaymentDesignResponse>.Ok(verified));
        await run;
        view.Editor.ForecastRevision.Should().Be("Updated budget");
        view.Result.Should().BeNull();
        view.IsIdle.Should().BeTrue();
    }
}

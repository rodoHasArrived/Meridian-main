using Meridian.Platform.Results;

namespace Meridian.Application.Commands;

/// <summary>
/// Stops <c>--recommend-providers</c> with guidance instead of letting the host continue into normal
/// startup. The scored recommendation report was advertised but never implemented; the flag is kept
/// as a recognized command so an operator who passes it gets an explicit refusal and the commands
/// that do answer the question.
/// </summary>
internal sealed class RecommendProvidersCommand : ICliCommand
{
    internal const string Guidance =
        "--recommend-providers is not implemented. Use --detect-providers to see which providers are "
        + "available and configured, or --provider-capabilities [--instrument-type <type>] "
        + "[--capability <name>] to list what each provider family supports.";

    public IReadOnlyList<string> Triggers { get; } = ["--recommend-providers"];

    public bool CanHandle(string[] args) => CliArguments.MatchesAnyFlag(args, Triggers);

    public Task<CliResult> ExecuteAsync(string[] args, CancellationToken ct = default)
    {
        Console.Error.WriteLine(Guidance);
        return Task.FromResult(CliResult.Fail(ErrorCode.NotSupported));
    }
}

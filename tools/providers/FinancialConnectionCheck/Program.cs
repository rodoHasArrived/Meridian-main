using System.Text.Json;
using Meridian.Tools.FinancialConnectionCheck;

if (args is ["--help"])
{
    Console.WriteLine("Run with --check-config or --read-only and exactly one target:");
    Console.WriteLine(string.Join(Environment.NewLine, VerificationTarget.Names));
    Console.WriteLine("See docs/operators/verify-financial-connections.md for settings and limitations.");
    return 0;
}

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopping.Cancel();
};
var receipt = await ConnectionCheck.RunAsync(args, Environment.GetEnvironmentVariable, stopping.Token);
Console.WriteLine(JsonSerializer.Serialize(receipt, JsonSerializerOptions.Web));
return receipt.ExitCode;

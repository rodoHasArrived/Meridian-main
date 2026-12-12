using System.Reflection;
using System.Text.Json;
using Meridian.Contracts.Workstation;
using Microsoft.Extensions.Logging;

namespace Meridian.ProcessTestHelper;

internal static partial class Program
{
    private static async Task<int> PublishIntakeAndWaitAsync(IReadOnlyList<string> args)
    {
        RequireArgumentCount(args, 5);
        var request = JsonSerializer.Deserialize<EvidenceVaultIntakeRequestDto>(
            await File.ReadAllTextAsync(args[2]).ConfigureAwait(false))
            ?? throw new InvalidDataException("Synthetic intake request is missing.");
        // The parent supplies Meridian.Tests.deps.json, which already owns the UI Shared
        // dependency. Keep the helper's production project references unchanged.
        var storeType = Assembly.Load("Meridian.Ui.Shared")
            .GetType("Meridian.Ui.Shared.Evidence.FileEvidenceArtifactStore", throwOnError: true)!;
        var logger = Activator.CreateInstance(typeof(PublicationWaitLogger<>).MakeGenericType(storeType), args[4])!;
        var store = Activator.CreateInstance(storeType, args[1], logger)!;
        var retain = storeType.GetMethod("RetainIntakeOnceAsync")!;
        await ((Task)retain.Invoke(store, [request, args[3], CancellationToken.None])!).ConfigureAwait(false);
        throw new InvalidOperationException("The parent must terminate the writer at the publication boundary.");
    }

    private sealed class PublicationWaitLogger<T>(string readyPath) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!formatter(state, exception).StartsWith("Retained evidence vault intake ", StringComparison.Ordinal))
                return;
            // This callback runs after the real index-last publication and before intake returns
            // to complete its receipt. Only process termination releases the writer's lease.
            File.WriteAllText(readyPath, "published-with-pending-receipt");
            Thread.Sleep(Timeout.Infinite);
        }
    }
}

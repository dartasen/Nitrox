using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Nitrox.Server.Subnautica.Models.Resources.Core;

namespace Nitrox.Server.Subnautica.Services;

/// <summary>
///     Pre-warms Subnautica resources from files on server startup.
/// </summary>
internal class SubnauticaResourceLoaderService(IEnumerable<IGameResource> resources, MemoryService memoryService, ILogger<SubnauticaResourceLoaderService> logger) : IHostedService
{
    private static readonly TimeSpan stillLoadingInterval = TimeSpan.FromSeconds(10);

    private readonly ILogger<SubnauticaResourceLoaderService> logger = logger;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Stopwatch totalStopWatch = Stopwatch.StartNew();
        logger.ZLogInformation($"Loading game resources...");
        logger.ZLogDebug($"Loading {resources.Count():@ResourceCount} resources {string.Join(", ", resources.Select(r => r.GetType().Name).OrderBy(n => n)):@TypeNames}...");
        ConcurrentDictionary<string, byte> pendingResources = new(resources.Select(r => KeyValuePair.Create(r.GetType().Name, (byte)0)));
        await using Timer stillLoadingTimer = new(_ =>
        {
            string pending = string.Join(", ", pendingResources.Keys.Order());
            if (pending != "")
            {
                logger.ZLogInformation($"Still loading after {Math.Round(totalStopWatch.Elapsed.TotalSeconds):@Seconds} seconds: {pending:@TypeNames}");
            }
        }, null, stillLoadingInterval, stillLoadingInterval);
        await Parallel.ForEachAsync(resources, cancellationToken, async (resource, token) =>
        {
            string resourceName = resource.GetType().Name;

            Stopwatch stopwatch = Stopwatch.StartNew();
            await resource.LoadAsync(token);
            await resource.CleanupAsync();
            pendingResources.TryRemove(resourceName, out byte _);
            logger.ZLogDebug($"Resource {resourceName:@TypeName} loaded in {Math.Round(stopwatch.Elapsed.TotalSeconds, 3):@Seconds} seconds");
        });
        logger.ZLogInformation($"All game resources loaded in {Math.Round(totalStopWatch.Elapsed.TotalSeconds, 3):@Seconds} seconds");

        await memoryService.QueueActionAsync(MemoryService.ServiceAction.COMPACT_MEMORY, cancellationToken); // AssetsTools.NET holds open file handlers without a way to close them. We ask the GC to check and dealloc this memory for us.
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

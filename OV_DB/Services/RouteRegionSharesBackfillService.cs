using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OVDB_database.Database;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Services;

/// <summary>
/// Measures, once, the routes that got their regions before <c>RouteRegionShares</c> existed: how
/// much of each lies in each of its regions. New and edited routes are measured when their regions
/// are assigned; this only catches up the rest, a small batch at a time, and stops when done.
/// It reads and writes only this database.
/// </summary>
public class RouteRegionSharesBackfillService(IServiceProvider serviceProvider, ILogger<RouteRegionSharesBackfillService> logger) : BackgroundService
{
    private const int BatchSize = 25;
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan BetweenBatches = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, stoppingToken);
            var after = 0;
            var measured = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                using var scope = serviceProvider.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<OVDBDatabaseContext>();
                var regions = scope.ServiceProvider.GetRequiredService<IRouteRegionsService>();

                // By id, from where the last batch ended: a route that cannot be measured (no line,
                // a broken polygon) is passed once rather than picked up again for ever.
                var batch = await dbContext.Routes
                    .Where(r => r.RouteId > after && r.LineString != null && r.Regions.Any())
                    .Where(r => !dbContext.RouteRegionShares.Any(s => s.RouteId == r.RouteId))
                    .OrderBy(r => r.RouteId)
                    .Take(BatchSize)
                    .Include(r => r.Regions)
                    .ToListAsync(stoppingToken);
                if (batch.Count == 0)
                {
                    if (measured > 0)
                    {
                        logger.LogInformation("Measured {Count} routes per region", measured);
                    }
                    return;
                }
                foreach (var route in batch)
                {
                    await regions.MeasureSharesAsync(route);
                }
                await dbContext.SaveChangesAsync(stoppingToken);
                measured += batch.Count;
                after = batch[^1].RouteId;
                await Task.Delay(BetweenBatches, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down: the rest is measured next time.
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Measuring routes per region stopped");
        }
    }
}

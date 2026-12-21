#nullable disable
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OV_DB.Controllers;
using OV_DB.Hubs;
using OV_DB.Models;
using OV_DB.Services;
using OVDB_database.Database;
using OVDB_database.Models;

namespace OV_DB.Tests;

/// <summary>A station import says what it did, and says so when it did nothing.</summary>
public class StationImportResultTests
{
    private const string TwoStations = """
        {
          "osm3s": { "timestamp_osm_base": "2026-12-21T20:00:00Z" },
          "elements": [
            { "type": "node", "id": 100, "lat": 50.86, "lon": 6.18, "tags": { "name": "Alsdorf-Mariagrube", "railway": "halt" } },
            { "type": "node", "id": 101, "lat": 50.88, "lon": 6.21, "tags": { "name": "Alsdorf-Annapark", "railway": "halt" } },
            { "type": "node", "id": 102, "lat": 50.88, "lon": 6.21, "tags": { "railway": "halt" } }
          ]
        }
        """;

    private readonly DbContextOptions<OVDBDatabaseContext> _options = new DbContextOptionsBuilder<OVDBDatabaseContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    [Fact]
    public async Task ARegionImportReportsWhatItAddedAndHowOldTheDataWas()
    {
        using (var context = new OVDBDatabaseContext(_options))
        {
            context.Regions.Add(new Region { Id = 1, Name = "NRW", OsmRelationId = 62761 });
            context.Stations.Add(new Station { Id = 1, OsmId = 101, Name = "Old name" });
            await context.SaveChangesAsync();
        }
        var services = new ServiceCollection()
            .AddScoped(_ => new OVDBDatabaseContext(_options))
            .AddScoped(_ => Mock.Of<IStationRegionsService>())
            .BuildServiceProvider();
        var sent = new List<object[]>();
        var clients = new Mock<IClientProxy>();
        clients.Setup(c => c.SendCoreAsync(MapGenerationHub.RegionStationUpdateMethod, It.IsAny<object[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object[], CancellationToken>((_, args, _) => sent.Add(args)).Returns(Task.CompletedTask);
        var hub = new Mock<IHubContext<MapGenerationHub>>();
        hub.Setup(h => h.Clients.All).Returns(clients.Object);
        using var service = new UpdateRegionService(services, hub.Object, new FakeOverpass { Answer = _ => TwoStations }, NullLogger<UpdateRegionService>.Instance);

        await service.UpdateRegionAsync(1);

        Assert.Equal(100, sent[^1][1]);
        var result = Assert.IsType<StationImportResult>(sent[^1][2]);
        Assert.True(result.Success);
        Assert.Equal(1, result.Added);
        Assert.Equal(1, result.Existing);
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 20, 0, 0, TimeSpan.Zero), result.DataTimestamp);
        using var after = new OVDBDatabaseContext(_options);
        Assert.Equal(["Alsdorf-Annapark", "Alsdorf-Mariagrube"], await after.Stations.OrderBy(s => s.Name).Select(s => s.Name).ToListAsync());
    }

    [Theory]
    [InlineData(TwoStations, 200)]
    [InlineData("""{ "elements": [] }""", 404)]
    public async Task ASingleImportSaysWhenTheStationIsNotThere(string answer, int expected)
    {
        using var context = new OVDBDatabaseContext(_options);
        var controller = new StationImporterController(context, Mock.Of<IStationRegionsService>(), Mock.Of<IHubContext<MapGenerationHub>>(), new FakeOverpass { Answer = _ => answer })
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("admin", "true")], "test")) }
            }
        };

        var result = Assert.IsAssignableFrom<StatusCodeResult>(await controller.CreateStation(100));

        Assert.Equal(expected, result.StatusCode);
    }
}

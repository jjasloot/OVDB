#nullable disable
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Moq;
using NetTopologySuite.Geometries;
using OV_DB.Controllers;
using OV_DB.Mcp;
using OV_DB.Mcp.Changes;
using OV_DB.Mcp.Tools;
using OV_DB.Models;
using OV_DB.Services;
using OVDB_database.Database;
using OVDB_database.Enums;
using OVDB_database.Models;
using static OV_DB.Tests.McpTestData;
using Rig = OV_DB.Tests.ChangeRig;

namespace OV_DB.Tests;

/// <summary>
/// Writes through the MCP server: nothing is saved before apply_change, what is saved goes through
/// the app's own services, and an undo takes back exactly what the change did — or refuses.
/// </summary>
public class McpChangeTests
{
    private static Task<Rig> SetUpAsync() => ChangeRig.SetUpAsync();

    private static Task<PreparedChange> PrepareAsync(Rig rig, int route = ArnhemOberhausen, string date = "2026-01-10", string start = "10:31", string end = "11:15",
        TripPropertyInput[] properties = null, int[] extraMaps = null, int user = Me) =>
        rig.Tools.PrepareAddTrip(As(user), route, date, start, end, properties: properties, extra_maps: extraMaps);

    private static Task<AppliedChange> ApplyAsync(Rig rig, string changeId, string stationVisits = null, int[] stationIds = null, int user = Me) =>
        rig.Tools.ApplyChange(As(user), null, null, changeId, stationVisits, stationIds);

    private static Task<int> TripsAsync(Rig rig) => rig.Context.RouteInstances.CountAsync();

    // ---- prepare ---------------------------------------------------------------------------------

    [Fact]
    public async Task PreparingSavesNothingButTheChangeItself()
    {
        var rig = await SetUpAsync();
        var before = await TripsAsync(rig);

        var prepared = await PrepareAsync(rig, properties: [new TripPropertyInput { Key = "Materieel", Value = " ICE 3 " }, new TripPropertyInput { Key = "Raamplaats", Bool = true }]);

        Assert.Equal(before, await TripsAsync(rig));
        var stored = await rig.Context.McpChanges.SingleAsync();
        Assert.Equal(prepared.ChangeId, stored.Id.ToString());
        Assert.Equal(McpChangeStatus.Prepared, stored.Status);
        Assert.Equal(Me, stored.UserId);
        Assert.Equal("add_trip", prepared.Kind);
        Assert.Equal("Add a trip on Arnhem – Oberhausen on 2026-01-10, 10:31–11:15.", prepared.Summary);
        Assert.Equal("Arnhem – Oberhausen (route 4)", prepared.Details["route"]);
        Assert.Equal("2026-01-10T10:31", prepared.Details["start"]);
        Assert.Equal("Materieel: ICE 3; Raamplaats: yes", prepared.Details["properties"]);
        Assert.Equal("2026-11-29T12:30Z", prepared.ExpiresAtUtc);
        Assert.Contains("ask", prepared.Next);
        Assert.Contains("7 days", prepared.Undo);
    }

    [Fact]
    public async Task ARideThatLooksAlreadyRecordedIsWarnedAbout()
    {
        var rig = await SetUpAsync();
        // The same route already has a trip that day; another route has an imported trip at that hour.
        // (Check-ins waiting in the inbox: McpCheckInImportTests.)
        var sameRoute = await PrepareAsync(rig, ZutphenWinterswijk, "2025-05-03", "12:00", "12:40");
        var sameTime = await PrepareAsync(rig, UtrechtArnhem, "2025-05-03", "09:55", "10:10");
        var quietDay = await PrepareAsync(rig, UtrechtArnhem, "2022-02-02", "09:55", "10:10");

        Assert.Contains(sameRoute.Warnings, w => w.Contains("already has a trip on 2025-05-03 (trip 4 at 10:31)"));
        Assert.Contains(sameTime.Warnings, w => w.Contains("Trip 3 on Arnhem – Zutphen (09:51–10:20, imported from Träwelling)"));
        // Trip 1 on the same route that day is the "already has a trip" case, not the "same time" one.
        Assert.DoesNotContain(sameTime.Warnings, w => w.Contains("Trip 1 on"));
        Assert.Null(quietDay.Warnings);
    }

    [Fact]
    public async Task AFutureDateAndAnOvernightArrivalAreSaidOutLoud()
    {
        var rig = await SetUpAsync();

        var future = await PrepareAsync(rig, date: "2027-03-01");
        var overnight = await PrepareAsync(rig, date: "2026-01-10", start: "23:50", end: "00:20");

        Assert.Contains(future.Warnings, w => w.Contains("in the future"));
        Assert.Equal("2026-01-11T00:20", overnight.Details["end"]);
        Assert.Contains(overnight.Warnings, w => w.Contains("next day (2026-01-11)"));
    }

    [Fact]
    public async Task WhatCannotBeSavedIsRefusedBeforeAChangeExists()
    {
        var rig = await SetUpAsync();

        var unknown = await Assert.ThrowsAsync<McpException>(() => PrepareAsync(rig, route: 424242));
        // Someone else's route is reported exactly like one that does not exist.
        var theirs = await Assert.ThrowsAsync<McpException>(() => PrepareAsync(rig, route: TheirRoute));
        var date = await Assert.ThrowsAsync<McpException>(() => PrepareAsync(rig, date: "last Saturday"));
        var time = await Assert.ThrowsAsync<McpException>(() => PrepareAsync(rig, start: "half past ten"));
        var backwards = await Assert.ThrowsAsync<McpException>(() => PrepareAsync(rig, start: "2026-01-10T10:00", end: "2026-01-10T09:00"));
        var map = await Assert.ThrowsAsync<McpException>(() => PrepareAsync(rig, extraMaps: [TramMap, TheirMap]));
        var property = await Assert.ThrowsAsync<McpException>(() => PrepareAsync(rig, properties: [new TripPropertyInput { Key = "Materieel" }]));

        Assert.Contains("not one of the user's routes", unknown.Message);
        Assert.Equal(unknown.Message.Replace("424242", "9"), theirs.Message);
        Assert.Contains("YYYY-MM-DD", date.Message);
        Assert.Contains("clock time", time.Message);
        Assert.Contains("before start_time", backwards.Message);
        Assert.Contains($"Not maps of this user: {TheirMap}", map.Message);
        Assert.Contains("value (text) or a bool", property.Message);
        Assert.Empty(rig.Context.McpChanges);
    }

    [Fact]
    public async Task OnlyTheRoutesEndsAreProposedAsVisits_AndOnlyWhereThatAddsSomething()
    {
        var rig = await SetUpAsync();

        // Arnhem is marked got on/off since 2024; Oberhausen is not marked at all.
        var later = await PrepareAsync(rig, ArnhemOberhausen, "2026-01-10");
        var earlier = await PrepareAsync(rig, ArnhemOberhausen, "2020-01-10");
        // Utrecht Centraal is marked without any date; the tram's other end is no station.
        var tram = await PrepareAsync(rig, UtrechtTram, "2026-01-10");
        // Dieren lies on Arnhem–Zutphen; a line passing a station is never a reason to mark it.
        var through = await PrepareAsync(rig, ArnhemZutphen, "2020-01-10");

        var onlyOberhausen = Assert.Single(later.StationVisits);
        Assert.Equal("Oberhausen Hbf", onlyOberhausen.Name);
        Assert.Equal("new", onlyOberhausen.Effect);
        Assert.Equal("got_on_off", onlyOberhausen.Level);
        Assert.Equal(["earlier_first_date", "new"], earlier.StationVisits.OrderBy(s => s.Name).Select(s => s.Effect));
        Assert.Contains("2024-03-10", earlier.StationVisits.Single(s => s.StationId == Arnhem).Why);
        Assert.Equal("earlier_first_date", Assert.Single(tram.StationVisits).Effect);
        Assert.Equal(["Arnhem Centraal", "Zutphen"], through.StationVisits.Select(s => s.Name).Order());
        Assert.DoesNotContain(through.StationVisits, s => s.StationId == Dieren);
    }

    // ---- apply -----------------------------------------------------------------------------------

    [Fact]
    public async Task ApplyingSavesTheTripAsTheAppWould_AndMarksNoStationUnasked()
    {
        var rig = await SetUpAsync();
        var prepared = await PrepareAsync(rig, extraMaps: [TramMap], properties: [new TripPropertyInput { Key = "Materieel", Value = "ICE 3" }]);
        var visitsBefore = await rig.Context.StationVisits.CountAsync();

        var applied = await ApplyAsync(rig, prepared.ChangeId);

        var trip = await rig.Context.RouteInstances
            .Include(ri => ri.RouteInstanceProperties).Include(ri => ri.RouteInstanceMaps)
            .SingleAsync(ri => ri.RouteInstanceId == applied.TripId);
        Assert.Equal("applied", applied.Status);
        Assert.Equal(ArnhemOberhausen, trip.RouteId);
        Assert.Equal(new DateTime(2026, 1, 10), trip.Date);
        Assert.Equal(new DateTime(2026, 1, 10, 10, 31, 0), trip.StartTime);
        Assert.Equal(new DateTime(2026, 1, 10, 11, 15, 0), trip.EndTime);
        // The duration comes from the app's own calculation, not from subtracting clock times here.
        Assert.Equal(0.75, trip.DurationHours);
        Assert.Equal("ICE 3", Assert.Single(trip.RouteInstanceProperties).Value);
        Assert.Equal(TramMap, Assert.Single(trip.RouteInstanceMaps).MapId);
        Assert.Equal(visitsBefore, await rig.Context.StationVisits.CountAsync());
        Assert.Null(applied.StationsMarked);
        Assert.Equal("https://ovdb.example/admin/routes/instances/4", applied.Link);
        Assert.Contains("yes in the chat", applied.Confirmation);
        Assert.Equal("2026-12-06T12:00Z", applied.UndoUntilUtc);

        var stored = await rig.Context.McpChanges.SingleAsync();
        Assert.Equal(McpChangeStatus.Applied, stored.Status);
        Assert.Contains($"\"TripId\":{applied.TripId}", stored.Result);
    }

    [Fact]
    public async Task AChangeIsAppliedOnce_InTime_AndOnlyByItsOwner()
    {
        var rig = await SetUpAsync();
        var first = await PrepareAsync(rig);
        var late = await PrepareAsync(rig, date: "2026-01-11");
        await ApplyAsync(rig, first.ChangeId);
        var trips = await TripsAsync(rig);

        var again = await Assert.ThrowsAsync<McpException>(() => ApplyAsync(rig, first.ChangeId));
        var theirs = await Assert.ThrowsAsync<McpException>(() => ApplyAsync(rig, late.ChangeId, user: Someone));
        var nonsense = await Assert.ThrowsAsync<McpException>(() => ApplyAsync(rig, "not-an-id"));
        rig.Clock.Now += TimeSpan.FromMinutes(31);
        var expired = await Assert.ThrowsAsync<McpException>(() => ApplyAsync(rig, late.ChangeId));

        Assert.Contains("already applied", again.Message);
        Assert.Contains("There is no change", theirs.Message);
        Assert.Contains("There is no change", nonsense.Message);
        Assert.Contains("expired", expired.Message);
        Assert.Equal(trips, await TripsAsync(rig));
    }

    [Fact]
    public async Task StationsAreMarkedOnlyWhenTold_ThroughTheVisitService_DatedFromTheTrip()
    {
        var rig = await SetUpAsync();
        var prepared = await PrepareAsync(rig, ArnhemOberhausen, "2020-01-10");

        var notProposed = await Assert.ThrowsAsync<McpException>(() => ApplyAsync(rig, prepared.ChangeId, stationIds: [Dieren]));
        var nothingSaved = await TripsAsync(rig);
        var applied = await ApplyAsync(rig, prepared.ChangeId, stationVisits: "all");

        Assert.Contains("Not among the stations this change proposed: 6", notProposed.Message);
        Assert.Equal(9, nothingSaved);
        Assert.Equal(["Arnhem Centraal", "Oberhausen Hbf"], applied.StationsMarked.Order());
        var oberhausen = await rig.Context.StationVisits.SingleAsync(v => v.UserId == Me && v.StationId == 7);
        Assert.Equal(StationVisitSource.Assistant, oberhausen.Source);
        Assert.Equal(new DateTime(2020, 1, 10), oberhausen.FirstEntryExitDate);
        Assert.Equal(applied.TripId, oberhausen.FirstEntryExitRouteInstanceId);
        // Arnhem was already marked from a 2024 trip; the 2020 ride becomes its first.
        var arnhem = await rig.Context.StationVisits.SingleAsync(v => v.UserId == Me && v.StationId == Arnhem);
        Assert.Equal(new DateTime(2020, 1, 10), arnhem.FirstEntryExitDate);
        Assert.Equal(applied.TripId, arnhem.FirstStoppedRouteInstanceId);
    }

    [Fact]
    public async Task IfTheRouteWentAwaySincePreparing_NothingIsAdded()
    {
        var rig = await SetUpAsync();
        var prepared = await PrepareAsync(rig);
        rig.Context.RoutesMaps.RemoveRange(rig.Context.RoutesMaps.Where(rm => rm.RouteId == ArnhemOberhausen));
        await rig.Context.SaveChangesAsync();
        var trips = await TripsAsync(rig);

        var gone = await Assert.ThrowsAsync<McpException>(() => ApplyAsync(rig, prepared.ChangeId));

        Assert.Contains("no longer one of the user's routes", gone.Message);
        Assert.Equal(trips, await TripsAsync(rig));
        Assert.Equal(McpChangeStatus.Prepared, (await rig.Context.McpChanges.SingleAsync()).Status);
    }

    // ---- undo ------------------------------------------------------------------------------------

    [Fact]
    public async Task UndoDeletesTheTripAndPutsEveryVisitBackAsItWas()
    {
        var rig = await SetUpAsync();
        var prepared = await PrepareAsync(rig, ArnhemOberhausen, "2020-01-10");
        var applied = await ApplyAsync(rig, prepared.ChangeId, stationVisits: "all");

        var undone = await rig.Tools.UndoChange(As(Me), prepared.ChangeId);

        Assert.Equal("undone", undone.Status);
        Assert.Contains($"Trip {applied.TripId} was deleted. 2 station visits put back", undone.Message);
        Assert.False(await rig.Context.RouteInstances.AnyAsync(ri => ri.RouteInstanceId == applied.TripId));
        // Oberhausen had no visit before: it has none again.
        Assert.False(await rig.Context.StationVisits.AnyAsync(v => v.UserId == Me && v.StationId == 7));
        // Arnhem is back to the 2024 trip it was dated from.
        var arnhem = await rig.Context.StationVisits.AsNoTracking().SingleAsync(v => v.UserId == Me && v.StationId == Arnhem);
        Assert.Equal(new DateTime(2024, 3, 10), arnhem.FirstEntryExitDate);
        Assert.Equal(2, arnhem.FirstEntryExitRouteInstanceId);
        Assert.Equal(new DateTime(2024, 3, 10), arnhem.FirstStoppedDate);
        Assert.Equal(2, arnhem.FirstStoppedRouteInstanceId);
        Assert.Equal(McpChangeStatus.Undone, (await rig.Context.McpChanges.AsNoTracking().SingleAsync()).Status);

        var twice = await Assert.ThrowsAsync<McpException>(() => rig.Tools.UndoChange(As(Me), prepared.ChangeId));
        Assert.Contains("already undone", twice.Message);
    }

    [Fact]
    public async Task UndoRefusesWhenTheTripWasEditedSince()
    {
        var rig = await SetUpAsync();
        var prepared = await PrepareAsync(rig);
        var applied = await ApplyAsync(rig, prepared.ChangeId);
        var trip = await rig.Context.RouteInstances.SingleAsync(ri => ri.RouteInstanceId == applied.TripId);
        trip.EndTime = trip.EndTime.Value.AddMinutes(5);
        await rig.Context.SaveChangesAsync();

        var refused = await Assert.ThrowsAsync<McpException>(() => rig.Tools.UndoChange(As(Me), prepared.ChangeId));

        Assert.Contains("was edited after it was added", refused.Message);
        Assert.True(await rig.Context.RouteInstances.AnyAsync(ri => ri.RouteInstanceId == applied.TripId));
        Assert.Equal(McpChangeStatus.Applied, (await rig.Context.McpChanges.SingleAsync()).Status);
    }

    [Fact]
    public async Task UndoRefusesWhenAVisitItMarkedWasChanged_OrAnotherWasDatedFromTheTrip()
    {
        var rig = await SetUpAsync();
        var timezone = Mock.Of<ITimezoneService>();
        var visits = new StationVisitService(rig.Context, timezone);

        var first = await PrepareAsync(rig, ArnhemOberhausen, "2020-01-10");
        var firstApplied = await ApplyAsync(rig, first.ChangeId, stationIds: [7]);
        // The user corrects the visit in the app afterwards.
        await visits.SetDatesAsync(Me, 7, new StationVisitDates { FirstEntryExitDate = new DateTime(2019, 6, 1) });
        var changed = await Assert.ThrowsAsync<McpException>(() => rig.Tools.UndoChange(As(Me), first.ChangeId));

        var second = await PrepareAsync(rig, ArnhemZutphen, "2021-04-04");
        var secondApplied = await ApplyAsync(rig, second.ChangeId);
        // In the app, the user dates Dieren from the trip the assistant added.
        await visits.MarkFromTripAsync(Me, Dieren, StationVisitLevel.Stopped, secondApplied.TripId.Value, StationVisitSource.Backfill);
        var dated = await Assert.ThrowsAsync<McpException>(() => rig.Tools.UndoChange(As(Me), second.ChangeId));

        Assert.Contains("station visit for Oberhausen Hbf was changed", changed.Message);
        Assert.Contains("dated from this trip in the app since (Dieren)", dated.Message);
        Assert.True(await rig.Context.RouteInstances.AnyAsync(ri => ri.RouteInstanceId == firstApplied.TripId));
        Assert.True(await rig.Context.RouteInstances.AnyAsync(ri => ri.RouteInstanceId == secondApplied.TripId));
    }

    [Fact]
    public async Task UndoHasAWindow_AndNeedsSomethingToUndo()
    {
        var rig = await SetUpAsync();
        var neverApplied = await PrepareAsync(rig);
        var deleted = await PrepareAsync(rig, date: "2026-01-11");
        var old = await PrepareAsync(rig, date: "2026-01-12");
        var deletedTrip = await ApplyAsync(rig, deleted.ChangeId);
        await ApplyAsync(rig, old.ChangeId);
        rig.Context.RouteInstances.Remove(await rig.Context.RouteInstances.SingleAsync(ri => ri.RouteInstanceId == deletedTrip.TripId));
        await rig.Context.SaveChangesAsync();

        var prepared = await Assert.ThrowsAsync<McpException>(() => rig.Tools.UndoChange(As(Me), neverApplied.ChangeId));
        var gone = await Assert.ThrowsAsync<McpException>(() => rig.Tools.UndoChange(As(Me), deleted.ChangeId));
        var theirs = await Assert.ThrowsAsync<McpException>(() => rig.Tools.UndoChange(As(Someone), old.ChangeId));
        rig.Clock.Now += TimeSpan.FromDays(8);
        var tooLate = await Assert.ThrowsAsync<McpException>(() => rig.Tools.UndoChange(As(Me), old.ChangeId));

        Assert.Contains("never applied", prepared.Message);
        Assert.Contains("no longer exists", gone.Message);
        Assert.Contains("There is no change", theirs.Message);
        Assert.Contains("more than 7 days ago", tooLate.Message);
    }

    // ---- the log ---------------------------------------------------------------------------------

    [Fact]
    public async Task TheLogShowsWhereEachChangeStands_ToItsOwnerOnly()
    {
        var rig = await SetUpAsync();
        var undone = await PrepareAsync(rig, date: "2026-01-10");
        await ApplyAsync(rig, undone.ChangeId);
        await rig.Tools.UndoChange(As(Me), undone.ChangeId);
        rig.Clock.Now += TimeSpan.FromMinutes(1);
        var applied = await PrepareAsync(rig, date: "2026-01-11");
        await ApplyAsync(rig, applied.ChangeId);
        rig.Clock.Now += TimeSpan.FromMinutes(1);
        var waiting = await PrepareAsync(rig, date: "2026-01-12");
        rig.Clock.Now += TimeSpan.FromMinutes(29);
        await PrepareAsync(rig, date: "2026-01-13");
        rig.Clock.Now += TimeSpan.FromMinutes(2);

        var mine = await rig.Tools.ListChanges(As(Me));
        var theirs = await rig.Tools.ListChanges(As(Someone));

        Assert.Equal(["prepared", "expired", "applied", "undone"], mine.Changes.Select(c => c.Status));
        Assert.Equal(waiting.ChangeId, mine.Changes[1].ChangeId);
        Assert.Equal("Add a trip on Arnhem – Oberhausen on 2026-01-11, 10:31–11:15.", mine.Changes[2].Summary);
        Assert.NotNull(mine.Changes[2].CanUndoUntilUtc);
        Assert.Null(mine.Changes[3].CanUndoUntilUtc);
        Assert.NotNull(mine.Changes[3].UndoneUtc);
        Assert.Empty(theirs.Changes);
        Assert.Contains(theirs.Notes, note => note.Contains("Nothing has been prepared"));
    }

    // ---- asking the user ---------------------------------------------------------------------------

    [Fact]
    public void TheUserIsAskedWhereTheClientCanAsk_AndOnlyAnExplicitYesCounts()
    {
        static IDictionary<string, InputResponse> Answer(string action) =>
            new Dictionary<string, InputResponse> { [ChangeConfirmation.Key] = InputResponse.FromElicitResult(new ElicitResult { Action = action }) };

        Assert.Equal(Confirmation.NotAsked, ChangeConfirmation.Decide(clientCanBeAsked: false, null));
        Assert.Equal(Confirmation.Ask, ChangeConfirmation.Decide(clientCanBeAsked: true, null));
        Assert.Equal(Confirmation.Ask, ChangeConfirmation.Decide(clientCanBeAsked: true, new Dictionary<string, InputResponse>()));
        Assert.Equal(Confirmation.Confirmed, ChangeConfirmation.Decide(clientCanBeAsked: true, Answer("accept")));
        Assert.Equal(Confirmation.Declined, ChangeConfirmation.Decide(clientCanBeAsked: true, Answer("decline")));
        Assert.Equal(Confirmation.Declined, ChangeConfirmation.Decide(clientCanBeAsked: true, Answer("cancel")));
    }

    [Fact]
    public void TheQuestionCarriesTheSummaryTheDetailsAndEveryWarning()
    {
        var question = ChangeConfirmation.Question(new ChangePreview
        {
            Summary = "Add a trip on Arnhem – Oberhausen on 2026-01-10.",
            Diff = new Dictionary<string, string> { ["date"] = "2026-01-10" },
            Warnings = ["This route already has a trip on 2026-01-10 (trip 6)."]
        }, stationsToMark: 2);

        Assert.StartsWith("Add a trip on Arnhem – Oberhausen on 2026-01-10.", question.Message);
        Assert.Contains("date: 2026-01-10", question.Message);
        Assert.Contains("Also marks 2 stations as visited", question.Message);
        Assert.Contains("Warning: This route already has a trip", question.Message);
        Assert.EndsWith("Save this to OVDB?", question.Message);
    }
}

/// <summary>What step 4 changed in the app itself, outside the MCP server.</summary>
public class RouteLastMapTests
{
    private static RoutesController Controller(OVDBDatabaseContext context, int user) =>
        new(context, Mock.Of<IRouteRegionsService>(), Mock.Of<ITimezoneService>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = As(user) } }
        };

    private static UpdateRoute Update(params int[] maps) => new() { RouteId = UtrechtTram, Name = "Utrecht tram 22", RouteTypeId = Tram, Maps = maps.ToList() };

    [Fact]
    public async Task ARouteCannotBeTakenOffItsLastMap()
    {
        var context = await SeedAsync();
        var controller = Controller(context, Me);

        // The tram is on two of the user's maps: one may go, the last may not.
        var one = await controller.PutRoute(UtrechtTram, Update(MainMap));
        var none = await controller.PutRoute(UtrechtTram, Update());
        // Someone else's map in the list does not count as one of theirs.
        var onlyTheirs = await controller.PutRoute(UtrechtTram, Update(TheirMap));

        Assert.IsType<NoContentResult>(one);
        Assert.Contains("at least one of your maps", Assert.IsType<BadRequestObjectResult>(none).Value.ToString());
        Assert.IsType<BadRequestObjectResult>(onlyTheirs);
        Assert.Equal([MainMap], await context.RoutesMaps.AsNoTracking().Where(rm => rm.RouteId == UtrechtTram).Select(rm => rm.MapId).ToListAsync());
    }

    [Fact]
    public async Task DeletingATripIsStillOnlyForItsOwner()
    {
        var context = await SeedAsync();
        var service = new RouteInstanceService(context, Mock.Of<ITimezoneService>());

        Assert.IsType<NotFoundResult>(await Controller(context, Someone).DeleteInstance(1, service));
        Assert.IsType<OkResult>(await Controller(context, Me).DeleteInstance(1, service));
        Assert.False(await context.RouteInstances.AnyAsync(ri => ri.RouteInstanceId == 1));
    }
}

/// <summary>The write tools over the seeded data, with OpenStreetMap, the clock and the drawing under the test's control.</summary>
internal sealed record ChangeRig(ChangeTools Tools, OVDBDatabaseContext Context, ManualClock Clock, FakeOverpass Overpass)
{
    private sealed class BlankPicture : OV_DB.Mcp.Rendering.IDiagramRenderer
    {
        public OV_DB.Mcp.Rendering.DiagramResult Render(OV_DB.Mcp.Rendering.DiagramRequest request) =>
            new([0x89, 0x50, 0x4E, 0x47], 800, 400, [], request.Stations.Count);
    }

    /// <summary>The real service over the stored inbox, with an API client that fails the test if it is touched.</summary>
    public static TrawellingService Traewelling(OVDBDatabaseContext context) => new(
        new Mock<ITraewellingApiClient>(MockBehavior.Strict).Object,
        new TraewellingTripMapper(new TimezoneService(), Microsoft.Extensions.Logging.Abstractions.NullLogger<TraewellingTripMapper>.Instance),
        new TimezoneService(),
        context,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<TrawellingService>.Instance,
        new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
        new Mock<Microsoft.AspNetCore.SignalR.IHubContext<OV_DB.Hubs.TraewellingHub>>().Object);

    public static async Task<ChangeRig> SetUpAsync()
    {
        var context = await SeedAsync();
        var matcher = await MatcherAsync(context);
        var timezone = Mock.Of<ITimezoneService>(t => t.CalculateDurationInHours(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<LineString>()) == 0.75);
        var clock = new ManualClock();
        var lookups = Lookups(context);
        var overpass = OsmTestData.Overpass();
        var reader = new OsmLineReader(OsmTestData.Service(overpass, clock), matcher);
        var changes = new McpChangeService(context, clock);
        var addTrip = new AddTripChange(context, new RouteInstanceService(context, timezone), new StationVisitService(context, timezone), matcher, Traewelling(context), lookups);
        var importRoute = new ImportRouteChange(context, reader, new RouteImportService(context, Mock.Of<IRouteRegionsService>()), addTrip, lookups);
        var markVisit = new MarkVisitChange(context, new StationVisitService(context, timezone), matcher, new MatcherWarmupQueue(), addTrip, lookups);
        var editTrips = new EditTripsChange(context, new RouteInstanceService(context, timezone), addTrip, lookups);
        var traewellingAction = new TraewellingActionChange(context, Traewelling(context), addTrip, lookups);
        var diagrams = new OV_DB.Mcp.Rendering.DiagramDataService(context, new TripQueryService(context, matcher, new MatcherWarmupQueue()), matcher, new MatcherWarmupQueue(), reader);
        return new ChangeRig(new ChangeTools(changes, addTrip, importRoute, markVisit, editTrips, traewellingAction, diagrams, new BlankPicture(), lookups), context, clock, overpass);
    }
}

/// <summary>
/// Importing a route from OpenStreetMap as one change: the route through the app's own importer,
/// the first trip with it, and an undo that removes both — unless something else has come to
/// depend on them.
/// </summary>
public class McpImportRouteTests
{
    private static Task<Rig> SetUpAsync() => ChangeRig.SetUpAsync();

    private static async Task<(PreparedChange Prepared, CallToolResult Raw)> PrepareAsync(Rig rig, string tripDate = null, long relation = OsmTestData.Relation,
        long? from = OsmTestData.ZutphenStop, long? to = OsmTestData.WinterswijkStop, int type = Train, int[] maps = null, int user = Me)
    {
        var raw = await rig.Tools.PrepareImportRoute(As(user), relation, type, from, to, maps,
            then_add_trip: tripDate == null ? null : new TripInput { Date = tripDate, StartTime = "10:31", EndTime = "11:15" });
        var text = raw.Content.OfType<TextContentBlock>().Single().Text;
        return (System.Text.Json.JsonSerializer.Deserialize<PreparedChange>(text, McpSetup.JsonOptions), raw);
    }

    private static Task<AppliedChange> ApplyAsync(Rig rig, string changeId, string stationVisits = null) =>
        rig.Tools.ApplyChange(As(Me), null, null, changeId, stationVisits);

    [Fact]
    public async Task PreparingAnImportSavesNothing_AndComesWithAPicture()
    {
        var rig = await SetUpAsync();

        var (prepared, raw) = await PrepareAsync(rig);

        Assert.Equal(6, await rig.Context.Routes.CountAsync());
        Assert.IsType<ImageContentBlock>(raw.Content[0]);
        Assert.Contains("Dashed", prepared.Picture);
        Assert.Equal("import_route", prepared.Kind);
        Assert.StartsWith("Import the route \"RE 99: Zutphen => Winterswijk\" (", prepared.Summary);
        Assert.EndsWith("km, 4 stops) from OpenStreetMap.", prepared.Summary);
        Assert.Equal("Zutphen", prepared.Details["from"]);
        Assert.Equal("Winterswijk", prepared.Details["to"]);
        Assert.Equal("RE 99", prepared.Details["line_number"]);
        Assert.Equal("Arriva, linked to OVDB's Arriva", prepared.Details["operator"]);
        Assert.Equal("Zutphen – Vorden, Station – Lichtenvoorde-Groenlo – Winterswijk", prepared.Details["stops"]);
        Assert.Equal("Train", prepared.Details["type"]);
        // No map was chosen: the default one, as the app's importer does.
        Assert.Equal("Kaart", prepared.Details["on_maps"]);
        Assert.InRange(double.Parse(prepared.Details["length_km"], System.Globalization.CultureInfo.InvariantCulture), 40, 60);
        Assert.Contains("openstreetmap.org/relation/4242", prepared.Details["source"]);
        // The user has ridden between these two stations before, on a route of their own.
        Assert.Contains(prepared.Warnings, w => w.Contains("already has a route between these ends, the same way: \"Zutphen – Winterswijk\" (route 3, line RS 31, 2 trips)"));
        // Without a trip there is nothing to date a station visit from.
        Assert.Null(prepared.StationVisits);
    }

    [Fact]
    public async Task ARouteOfTheSameLineWithoutEndsIsNamed_AndOneTheOtherWayIsSaidToBe()
    {
        var rig = await SetUpAsync();
        var line = new NetTopologySuite.Geometries.LineString([new(6.194, 52.145), new(6.716, 51.968)]);
        rig.Context.Routes.AddRange(
            new Route { RouteId = 60, Name = "RE 99 Zutphen - Winterswijk", NameNL = "RE 99 Zutphen - Winterswijk", OperatingCompany = "Arriva", CalculatedDistance = 44, Share = Guid.NewGuid(), LineString = line },
            // The same number elsewhere, by another operator: not this line.
            new Route { RouteId = 62, Name = "Lijn RE 99 Somewhere", NameNL = "Lijn RE 99 Somewhere", LineNumber = "RE 99", OperatingCompany = "Keolis", CalculatedDistance = 12, Share = Guid.NewGuid(), LineString = line },
            new Route { RouteId = 61, Name = "Winterswijk – Zutphen", NameNL = "Winterswijk – Zutphen", From = "Winterswijk", To = "Zutphen", CalculatedDistance = 44, Share = Guid.NewGuid(), LineString = line });
        rig.Context.RoutesMaps.AddRange(
            new RouteMap { RouteMapId = 60, RouteId = 60, MapId = MainMap },
            new RouteMap { RouteMapId = 61, RouteId = 61, MapId = MainMap },
            new RouteMap { RouteMapId = 62, RouteId = 62, MapId = MainMap });
        await rig.Context.SaveChangesAsync();

        var (prepared, _) = await PrepareAsync(rig);

        Assert.Contains(prepared.Warnings, w => w.StartsWith("The user has a route of line RE 99 with no start and end set: \"RE 99 Zutphen - Winterswijk\" (route 60"));
        Assert.Contains(prepared.Warnings, w => w.StartsWith("The user has a route between these ends that runs the other way: \"Winterswijk – Zutphen\" (route 61"));
        Assert.DoesNotContain(prepared.Warnings, w => w.Contains("(route 61") && w.Contains("the same way"));
        Assert.DoesNotContain(prepared.Warnings, w => w.Contains("(route 62"));
    }

    [Theory]
    [InlineData("train", "S1: Bern => Thun", "Bern", "Thun")]
    [InlineData("tram", "S1: Rotes Quartier, Bern => Thun, Bahnhof", "Rotes Quartier, Bern", "Thun, Bahnhof")]
    public void ATrainLinesEndsTakeTheirOvdbNames_OtherLinesKeepTheImportersNames(string route, string name, string from, string to)
    {
        var line = new OSMLineDTO { Ref = "S1", Name = "S1: Rotes Quartier, Bern => Thun, Bahnhof", From = "Rotes Quartier, Bern", To = "Thun, Bahnhof" };
        var relation = new OsmRelationData { Tags = new Dictionary<string, string> { ["route"] = route } };

        ImportRouteChange.UseStationNames(line, relation,
            [new StationCandidate(1, "Bern", VisitEvidence.Stopover, 40), null, new StationCandidate(2, "Thun", VisitEvidence.Stopover, 60)]);

        Assert.Equal((name, from, to), (line.Name, line.From, line.To));
    }

    [Fact]
    public async Task WithATrip_TheSectionsStopsAreProposed_EndsAsGotOnOff_BetweenAsStopped()
    {
        var rig = await SetUpAsync();

        var (early, _) = await PrepareAsync(rig, tripDate: "2020-02-02");
        var (late, _) = await PrepareAsync(rig, tripDate: "2026-01-10");

        StationProposal Of(PreparedChange change, int station) => change.StationVisits.SingleOrDefault(s => s.StationId == station);
        // Both ends are marked from later rides: this one would become the first.
        Assert.Equal(("got_on_off", "earlier_first_date"), (Of(early, Zutphen).Level, Of(early, Zutphen).Effect));
        Assert.Equal(("got_on_off", "earlier_first_date"), (Of(early, Winterswijk).Level, Of(early, Winterswijk).Effect));
        // In between, OpenStreetMap says the line calls there; the user has no record of it.
        Assert.Equal(("stopped", "new"), (Of(early, Lichtenvoorde).Level, Of(early, Lichtenvoorde).Effect));
        Assert.Equal(3, early.StationVisits.Count);
        // A ride after the ones already recorded adds nothing at the ends.
        Assert.Equal(Lichtenvoorde, Assert.Single(late.StationVisits).StationId);
        Assert.Contains("add a trip on it on 2026-01-10", late.Summary);
    }

    [Fact]
    public async Task WhatCannotBeImportedIsRefused_TheUsersOwnDataBeforeAnyLookup()
    {
        var rig = await SetUpAsync();

        var type = await Assert.ThrowsAsync<McpException>(() => PrepareAsync(rig, type: 424242));
        var map = await Assert.ThrowsAsync<McpException>(() => PrepareAsync(rig, maps: [TheirMap]));
        var date = await Assert.ThrowsAsync<McpException>(() => PrepareAsync(rig, tripDate: "soon"));
        Assert.Empty(rig.Overpass.Queries);
        var stop = await Assert.ThrowsAsync<McpException>(() => PrepareAsync(rig, to: 999));
        var trackless = await Assert.ThrowsAsync<McpException>(() => PrepareAsync(rig, relation: OsmTestData.TracklessRelation));
        var missing = await Assert.ThrowsAsync<McpException>(() => PrepareAsync(rig, relation: 7, from: null, to: null));

        Assert.Contains("not one of the user's", type.Message);
        Assert.Contains("Not maps of this user", map.Message);
        Assert.Contains("YYYY-MM-DD", date.Message);
        Assert.Contains("999 is not a stop of this line", stop.Message);
        // OpenStreetMap is the only source of a route's track: no straight lines between stops.
        Assert.Contains("has no track", trackless.Message);
        Assert.Contains("no relation 7", missing.Message);
        Assert.Empty(rig.Context.McpChanges);
        Assert.Equal(6, await rig.Context.Routes.CountAsync());
    }

    [Fact]
    public async Task ApplyingCreatesTheRouteAsTheImporterWould_WithItsTripAndTheChosenVisits()
    {
        var rig = await SetUpAsync();
        var (prepared, _) = await PrepareAsync(rig, tripDate: "2020-02-02", maps: [TramMap]);

        var applied = await ApplyAsync(rig, prepared.ChangeId, stationVisits: "all");

        var route = await rig.Context.Routes.Include(r => r.RouteMaps).Include(r => r.Operators).AsNoTracking().SingleAsync(r => r.RouteId == applied.RouteId);
        Assert.Equal("RE 99: Zutphen => Winterswijk", route.Name);
        // Linked to OVDB's Arriva, as the app's "connect routes" would, not only named.
        Assert.Equal(2, Assert.Single(route.Operators).Id);
        Assert.Equal(("Zutphen", "Winterswijk", "RE 99", "Arriva"), (route.From, route.To, route.LineNumber, route.OperatingCompany));
        Assert.Equal(Train, route.RouteTypeId);
        Assert.Equal("#00a0e0", route.OverrideColour);
        Assert.Equal(TramMap, Assert.Single(route.RouteMaps).MapId);
        Assert.InRange(route.CalculatedDistance, 40, 60);
        Assert.Equal(6.194, route.LineString.Coordinates[0].X, 6);
        Assert.Equal(6.716, route.LineString.Coordinates[^1].X, 6);

        var trip = await rig.Context.RouteInstances.AsNoTracking().SingleAsync(ri => ri.RouteInstanceId == applied.TripId);
        Assert.Equal(route.RouteId, trip.RouteId);
        Assert.Equal(new DateTime(2020, 2, 2, 10, 31, 0), trip.StartTime);
        Assert.Equal($"https://ovdb.example/admin/routes/{route.RouteId}", applied.Link);
        Assert.StartsWith("Imported the route", applied.Message);
        Assert.EndsWith("and added a trip on it on 2020-02-02.", applied.Message);
        Assert.Equal(3, applied.StationsMarked.Count);
        // Between the ends the train stopped; nothing says the user got on or off there.
        var between = await rig.Context.StationVisits.AsNoTracking().SingleAsync(v => v.UserId == Me && v.StationId == Lichtenvoorde);
        Assert.Equal(new DateTime(2020, 2, 2), between.FirstStoppedDate);
        Assert.Null(between.FirstEntryExitDate);
        Assert.Equal(StationVisitSource.Assistant, between.Source);
        var end = await rig.Context.StationVisits.AsNoTracking().SingleAsync(v => v.UserId == Me && v.StationId == Zutphen);
        Assert.Equal(new DateTime(2020, 2, 2), end.FirstEntryExitDate);
        Assert.Equal(applied.TripId, end.FirstEntryExitRouteInstanceId);
    }

    [Fact]
    public async Task UndoRemovesTheTripAndTheRoute_AndPutsTheVisitsBack()
    {
        var rig = await SetUpAsync();
        var (prepared, _) = await PrepareAsync(rig, tripDate: "2020-02-02");
        var applied = await ApplyAsync(rig, prepared.ChangeId, stationVisits: "all");

        var undone = await rig.Tools.UndoChange(As(Me), prepared.ChangeId);

        Assert.Contains($"Trip {applied.TripId} and route {applied.RouteId} were deleted. 3 station visits put back", undone.Message);
        Assert.Equal(6, await rig.Context.Routes.CountAsync());
        Assert.Equal(9, await rig.Context.RouteInstances.CountAsync());
        Assert.False(await rig.Context.StationVisits.AnyAsync(v => v.UserId == Me && v.StationId == Lichtenvoorde));
        var zutphen = await rig.Context.StationVisits.AsNoTracking().SingleAsync(v => v.UserId == Me && v.StationId == Zutphen);
        Assert.Equal(new DateTime(2025, 5, 3), zutphen.FirstEntryExitDate);
        Assert.Equal(3, zutphen.FirstEntryExitRouteInstanceId);
    }

    [Fact]
    public async Task UndoRefusesOnceTheRouteIsInUse_OrWasEdited()
    {
        var rig = await SetUpAsync();
        var (used, _) = await PrepareAsync(rig);
        var usedRoute = await ApplyAsync(rig, used.ChangeId);
        rig.Context.RouteInstances.Add(new RouteInstance { RouteId = usedRoute.RouteId.Value, Date = new DateTime(2026, 3, 3) });
        var (edited, _) = await PrepareAsync(rig, from: OsmTestData.DierenStop, to: OsmTestData.ZutphenStop);
        var editedRoute = await ApplyAsync(rig, edited.ChangeId);
        (await rig.Context.Routes.SingleAsync(r => r.RouteId == editedRoute.RouteId)).Name = "My own name for it";
        await rig.Context.SaveChangesAsync();

        var inUse = await Assert.ThrowsAsync<McpException>(() => rig.Tools.UndoChange(As(Me), used.ChangeId));
        var changed = await Assert.ThrowsAsync<McpException>(() => rig.Tools.UndoChange(As(Me), edited.ChangeId));

        Assert.Contains("has 1 other trip on it by now", inUse.Message);
        Assert.Contains("was edited after it was imported", changed.Message);
        Assert.Equal(8, await rig.Context.Routes.CountAsync());
    }

    [Fact]
    public async Task ThePictureDoesNotWaitForTheStationIndex()
    {
        var rig = await SetUpAsync();
        var (first, _) = await PrepareAsync(rig, from: null, to: null);
        // A new route: the index of routes by station is out of date until it is rebuilt.
        await ApplyAsync(rig, first.ChangeId);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var (second, raw) = await PrepareAsync(rig);

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), "The preview waited for the index.");
        Assert.IsType<ImageContentBlock>(raw.Content[0]);
        Assert.Contains("rebuilding its station index", second.Picture);
    }

    [Fact]
    public async Task ARouteAloneIsImportedAndUndoneToo()
    {
        var rig = await SetUpAsync();
        var (prepared, _) = await PrepareAsync(rig, from: null, to: null);

        var applied = await ApplyAsync(rig, prepared.ChangeId);
        var route = await rig.Context.Routes.AsNoTracking().SingleAsync(r => r.RouteId == applied.RouteId);
        var undone = await rig.Tools.UndoChange(As(Me), prepared.ChangeId);

        // The whole line, under the name its tags give it.
        Assert.Equal("RE 99: Dieren => Hengelo", route.Name);
        Assert.Equal(OsmTestData.TrackPoints, route.LineString.NumPoints);
        Assert.Null(applied.TripId);
        Assert.Equal($"Route {applied.RouteId} was deleted.", undone.Message);
        Assert.Equal(6, await rig.Context.Routes.CountAsync());
    }
}

/// <summary>Importing a Träwelling check-in through prepare_add_trip, as the app's own import does.</summary>
public class McpCheckInImportTests
{
    private const string CheckIn = """
        {
            "id": 777001,
            "uuid": "6c1b8a52-1f0e-4a4e-9c34-111111111111",
            "body": "",
            "createdAt": "2026-08-01T10:00:00+02:00",
            "checkin": {
                "category": "nationalExpress",
                "number": "ICE 121",
                "lineName": "ICE 121",
                "distance": 95000,
                "duration": 68,
                "operator": { "id": 1, "name": "DB Fernverkehr AG" },
                "origin": {
                    "station": { "id": 1, "name": "Arnhem Centraal", "latitude": 51.985, "longitude": 5.899 },
                    "departurePlanned": "2026-08-01T10:05:00+02:00",
                    "departureReal": "2026-08-01T10:12:00+02:00"
                },
                "destination": {
                    "station": { "id": 2, "name": "Oberhausen Hbf", "latitude": 51.474, "longitude": 6.852 },
                    "arrivalPlanned": "2026-08-01T11:13:00+02:00",
                    "arrivalReal": "2026-08-01T11:20:00+02:00"
                }
            }
        }
        """;

    private static async Task<Rig> SetUpWithCheckInAsync()
    {
        var rig = await ChangeRig.SetUpAsync();
        rig.Context.TrawellingInboxStatuses.Add(new TrawellingInboxStatus
        {
            UserId = Me, TrawellingStatusId = 777001, TrawellingStatusUuid = "6c1b8a52-1f0e-4a4e-9c34-111111111111",
            PayloadJson = CheckIn, State = TrawellingInboxState.Pending,
            DepartureAt = new DateTime(2026, 8, 1, 8, 12, 0), ReceivedAt = new DateTime(2026, 8, 1, 8, 20, 0), LastEventAt = new DateTime(2026, 8, 1, 8, 20, 0)
        });
        await rig.Context.SaveChangesAsync();
        return rig;
    }

    [Fact]
    public async Task AHandAddedRideNamesTheCheckInThatIsProbablyTheSame()
    {
        var rig = await SetUpWithCheckInAsync();

        var prepared = await rig.Tools.PrepareAddTrip(As(Me), ArnhemOberhausen, "2026-08-01", "10:10", "11:20");

        Assert.Contains(prepared.Warnings, w => w.Contains("at nearly the same time") && w.Contains("6c1b8a52-1f0e-4a4e-9c34-111111111111") && w.Contains("Arnhem Centraal → Oberhausen Hbf at 10:12"));
        Assert.Contains(prepared.Warnings, w => w.Contains("traewelling_status_id"));
    }

    [Fact]
    public async Task ACheckInIsImportedWithItsOwnTimes_AndLeavesTheInbox()
    {
        var rig = await SetUpWithCheckInAsync();

        var prepared = await rig.Tools.PrepareAddTrip(As(Me), ArnhemOberhausen, traewelling_status_id: "777001");
        var applied = await rig.Tools.ApplyChange(As(Me), null, null, prepared.ChangeId);

        Assert.StartsWith("Import Träwelling check-in 6c1b8a52-1f0e-4a4e-9c34-111111111111 as a trip", prepared.Summary);
        Assert.Equal("2026-08-01T10:12", prepared.Details["start"]);
        Assert.Equal("2026-08-01T10:05", prepared.Details["scheduled_start"]);
        Assert.Equal("2026-08-01T11:20", prepared.Details["end"]);
        Assert.DoesNotContain(prepared.Warnings ?? [], w => w.Contains("at nearly the same time"));
        var trip = await rig.Context.RouteInstances.AsNoTracking().SingleAsync(ri => ri.RouteInstanceId == applied.TripId);
        Assert.Equal("6c1b8a52-1f0e-4a4e-9c34-111111111111", trip.TrawellingStatusUuid);
        Assert.Equal(777001, trip.TrawellingStatusId);
        Assert.False(await rig.Context.TrawellingInboxStatuses.AnyAsync());

        var again = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => rig.Tools.PrepareAddTrip(As(Me), ArnhemOberhausen, traewelling_status_id: "777001"));
        Assert.Contains("not waiting in the Träwelling inbox", again.Message);
    }

    [Fact]
    public async Task UndoingAnImportPutsTheCheckInBackInTheInbox()
    {
        var rig = await SetUpWithCheckInAsync();
        var prepared = await rig.Tools.PrepareAddTrip(As(Me), ArnhemOberhausen, traewelling_status_id: "6c1b8a52-1f0e-4a4e-9c34-111111111111");
        var applied = await rig.Tools.ApplyChange(As(Me), null, null, prepared.ChangeId);

        var undone = await rig.Tools.UndoChange(As(Me), prepared.ChangeId);

        Assert.Contains("back in the Träwelling inbox", undone.Message);
        Assert.False(await rig.Context.RouteInstances.AnyAsync(ri => ri.RouteInstanceId == applied.TripId));
        var row = await rig.Context.TrawellingInboxStatuses.AsNoTracking().SingleAsync();
        Assert.Equal(777001, row.TrawellingStatusId);
        Assert.Equal(TrawellingInboxState.Pending, row.State);
        Assert.Equal(CheckIn, row.PayloadJson);
    }

    [Fact]
    public async Task AnImportedRouteWithARideIsCheckedAgainstTheDay()
    {
        var rig = await ChangeRig.SetUpAsync();

        // Trip 1 runs Utrecht–Arnhem 09:02–09:38 on 2025-05-03; a ride on the new route at 09:10 overlaps it.
        var raw = await rig.Tools.PrepareImportRoute(As(Me), OsmTestData.Relation, Train, OsmTestData.ZutphenStop, OsmTestData.WinterswijkStop,
            then_add_trip: new TripInput { Date = "2025-05-03", StartTime = "09:10", EndTime = "09:30" });
        var prepared = System.Text.Json.JsonSerializer.Deserialize<PreparedChange>(raw.Content.OfType<TextContentBlock>().Single().Text, McpSetup.JsonOptions);

        Assert.Contains(prepared.Warnings, w => w.StartsWith("Trip 1 on Utrecht – Arnhem (09:02–09:38"));
        // OVDB's own station names in the stop list.
        Assert.Contains("Lichtenvoorde-Groenlo", prepared.Details["stops"]);
    }
}

public class McpCheckInFitTests
{
    /// <summary>A check-in on the line the test relation maps, RE 99 Zutphen → Winterswijk, about the section's length.</summary>
    private const string Re99CheckIn = """
        {
            "id": 777002,
            "uuid": "6c1b8a52-1f0e-4a4e-9c34-222222222222",
            "body": "",
            "createdAt": "2020-02-02T10:00:00+01:00",
            "checkin": {
                "category": "regional",
                "number": "RE 99",
                "lineName": "RE 99",
                "distance": 50000,
                "duration": 44,
                "operator": { "id": 1, "name": "Arriva" },
                "origin": {
                    "station": { "id": 1, "name": "Zutphen", "latitude": 52.145, "longitude": 6.194 },
                    "departurePlanned": "2020-02-02T10:31:00+01:00",
                    "departureReal": "2020-02-02T10:33:00+01:00"
                },
                "destination": {
                    "station": { "id": 2, "name": "Winterswijk", "latitude": 51.968, "longitude": 6.716 },
                    "arrivalPlanned": "2020-02-02T11:15:00+01:00",
                    "arrivalReal": "2020-02-02T11:15:00+01:00"
                }
            }
        }
        """;

    private static async Task<Rig> SetUpAsync(string payload, int statusId, string uuid, DateTime departureUtc)
    {
        var rig = await ChangeRig.SetUpAsync();
        rig.Context.TrawellingInboxStatuses.Add(new TrawellingInboxStatus
        {
            UserId = Me, TrawellingStatusId = statusId, TrawellingStatusUuid = uuid, PayloadJson = payload, State = TrawellingInboxState.Pending,
            DepartureAt = departureUtc, ReceivedAt = departureUtc, LastEventAt = departureUtc
        });
        await rig.Context.SaveChangesAsync();
        return rig;
    }

    [Theory]
    [InlineData("RE 5", "RE5", true)]
    [InlineData("Bus 12", "12", true)]
    [InlineData("IC", "IC 3500", true)]
    [InlineData("S 1", "s1", true)]
    [InlineData("ICE 240", "IC 77", false)]
    [InlineData("IC", "ICE 240", false)]
    [InlineData("RE 5", "RE 50", false)]
    public void LineNamesAreComparedLoosely(string a, string b, bool same)
    {
        Assert.Equal(same, AddTripChange.SameLine(a, b));
        Assert.Equal(same, AddTripChange.SameLine(b, a));
    }

    [Fact]
    public async Task ACheckInPutOnAnotherLinesRoute_IsWarnedAboutItsLineAndKm()
    {
        // The ICE 121 check-in from Arnhem to Oberhausen, 95 km.
        var rig = await SetUpAsync(CheckInJson("ICE 121", 95000), 777001, "6c1b8a52-1f0e-4a4e-9c34-111111111111", new DateTime(2026, 8, 1, 8, 12, 0));

        var right = await rig.Tools.PrepareAddTrip(As(Me), ArnhemOberhausen, traewelling_status_id: "777001");
        var wrong = await rig.Tools.PrepareAddTrip(As(Me), ArnhemZutphen, traewelling_status_id: "777001");

        Assert.DoesNotContain(right.Warnings ?? [], w => w.Contains("line number") || w.Contains("km, which is what"));
        Assert.Contains(wrong.Warnings, w => w.Contains("The check-in is on ICE 121, and the route's line number is RE 7500"));
        Assert.Contains(wrong.Warnings, w => w.Contains("The check-in covers 95 km and the route is 30.1 km") && w.Contains("shorter than the ride"));
    }

    [Fact]
    public void AKindOfTrainIsNoLine_AndARideTheOtherWayIsNamed()
    {
        static TrawellingTripDto Ride(string line, string from, string to) => new()
        {
            Transport = new TrawellingTransportDto
            {
                LineName = line, Distance = 20900,
                Origin = new TrawellingStopoverDto { Name = from }, Destination = new TrawellingStopoverDto { Name = to }
            }
        };

        // Träwelling's "line" for most NS rides is only the kind of train.
        Assert.Empty(AddTripChange.CheckInWarnings(Ride("Intercity", "Utrecht Centraal", "Amersfoort Centraal"), "600", 21));
        Assert.Empty(AddTripChange.CheckInWarnings(Ride("Sprinter", "Utrecht Centraal", "Amersfoort Centraal"), "SPR 5600", 21));
        Assert.Single(AddTripChange.CheckInWarnings(Ride("ICE 240", "Hengelo", "Utrecht Centraal"), "1700", 21));

        Assert.True(AddTripChange.RunsTheOtherWay("Amsterdam, Zuid", "Amsterdam, Centraal Station", Ride("52", "Amsterdam, Centraal Station", "Amsterdam Zuid")));
        Assert.False(AddTripChange.RunsTheOtherWay("Amsterdam, Zuid", "Amsterdam, Centraal Station", Ride("52", "Amsterdam Zuid", "Amsterdam, Centraal Station")));
        // A loop starts and ends at the same station: either way is its own way.
        Assert.False(AddTripChange.RunsTheOtherWay("Zutphen", "Zutphen", Ride("RS 31", "Zutphen", "Zutphen")));
    }

    [Fact]
    public async Task ARideTheOtherWayIsWarnedAbout_InThePreview()
    {
        // Arnhem → Oberhausen route, the check-in from Oberhausen to Arnhem.
        var rig = await SetUpAsync(CheckInJson("ICE 121", 95000).Replace("Arnhem Centraal", "@").Replace("Oberhausen Hbf", "Arnhem Centraal").Replace("@", "Oberhausen Hbf"),
            777001, "6c1b8a52-1f0e-4a4e-9c34-111111111111", new DateTime(2026, 8, 1, 8, 12, 0));

        var prepared = await rig.Tools.PrepareAddTrip(As(Me), ArnhemOberhausen, traewelling_status_id: "777001");

        Assert.Contains(prepared.Warnings, w => w.StartsWith("The route runs Arnhem Centraal → Oberhausen Hbf, and the check-in the other way"));
    }

    [Fact]
    public async Task ACheckInsNoteIsShown_AndSaidNotToBeKept()
    {
        var rig = await SetUpAsync(CheckInJson("ICE 121", 95000).Replace("\"body\": \"\"", "\"body\": \"maar wel ICM\""), 777001, "6c1b8a52-1f0e-4a4e-9c34-111111111111", new DateTime(2026, 8, 1, 8, 12, 0));

        var prepared = await rig.Tools.PrepareAddTrip(As(Me), ArnhemOberhausen, traewelling_status_id: "777001");

        Assert.StartsWith("\"maar wel ICM\" — not saved with the trip", prepared.Details["check_in_note"]);
    }

    [Theory]
    [InlineData("#FCFB05", false)]
    [InlineData("#FFFFFF", false)]
    [InlineData("#8E24AA", true)]
    [InlineData("#00A0E0", true)]
    [InlineData("#FF6600", true)]
    public void ALinesOwnColourIsUsedOnlyWhereItShows(string colour, bool visible) =>
        Assert.Equal(visible, OV_DB.Mcp.Rendering.DiagramDataService.Visible(colour));

    [Fact]
    public async Task ARouteWithoutEndsSaysSo_InsteadOfComparingNothing()
    {
        var rig = await SetUpAsync(CheckInJson("ICE 121", 95000), 777001, "6c1b8a52-1f0e-4a4e-9c34-111111111111", new DateTime(2026, 8, 1, 8, 12, 0));
        var route = await rig.Context.Routes.SingleAsync(r => r.RouteId == ArnhemOberhausen);
        (route.From, route.To) = (null, null);
        await rig.Context.SaveChangesAsync();

        var prepared = await rig.Tools.PrepareAddTrip(As(Me), ArnhemOberhausen, traewelling_status_id: "777001");

        Assert.Contains(prepared.Warnings, w => w.Contains("the route has no start and end set"));
        Assert.DoesNotContain(prepared.Warnings, w => w.Contains("route's ends are"));
    }

    [Fact]
    public async Task ARouteThatRunsFurtherThanTheRideIsWarnedAbout()
    {
        // A 20 km ride booked onto the 95.5 km route would count 75 km too many.
        var rig = await SetUpAsync(CheckInJson("ICE 121", 20000), 777001, "6c1b8a52-1f0e-4a4e-9c34-111111111111", new DateTime(2026, 8, 1, 8, 12, 0));

        var prepared = await rig.Tools.PrepareAddTrip(As(Me), ArnhemOberhausen, traewelling_status_id: "777001");

        Assert.Contains(prepared.Warnings, w => w.Contains("covers 20 km and the route is 95.5 km") && w.Contains("runs further than the ride"));
    }

    [Fact]
    public async Task ANewRouteCanImportACheckInInTheSameChange_AndUndoPutsItBack()
    {
        var rig = await SetUpAsync(Re99CheckIn, 777002, "6c1b8a52-1f0e-4a4e-9c34-222222222222", new DateTime(2020, 2, 2, 9, 33, 0));

        var raw = await rig.Tools.PrepareImportRoute(As(Me), OsmTestData.Relation, Train, OsmTestData.ZutphenStop, OsmTestData.WinterswijkStop,
            then_add_trip: new TripInput { TraewellingStatusId = "777002" });
        var prepared = System.Text.Json.JsonSerializer.Deserialize<PreparedChange>(raw.Content.OfType<TextContentBlock>().Single().Text, McpSetup.JsonOptions);

        // Date and times from the check-in; it matches the section, so no warning about the ride's fit.
        Assert.Equal("2020-02-02", prepared.Details["trip_date"]);
        Assert.Equal("2020-02-02T10:33", prepared.Details["trip_start"]);
        Assert.Equal("2020-02-02T10:31", prepared.Details["trip_scheduled_start"]);
        Assert.StartsWith("6c1b8a52-1f0e-4a4e-9c34-222222222222: RE 99 Zutphen → Winterswijk", prepared.Details["imports_check_in"]);
        Assert.DoesNotContain(prepared.Warnings ?? [], w => w.Contains("The check-in"));
        Assert.Contains("back to the Träwelling inbox", prepared.Undo);

        var applied = await rig.Tools.ApplyChange(As(Me), null, null, prepared.ChangeId, "none");

        var trip = await rig.Context.RouteInstances.AsNoTracking().SingleAsync(ri => ri.RouteInstanceId == applied.TripId);
        Assert.Equal(777002, trip.TrawellingStatusId);
        Assert.Equal("6c1b8a52-1f0e-4a4e-9c34-222222222222", trip.TrawellingStatusUuid);
        Assert.False(await rig.Context.TrawellingInboxStatuses.AnyAsync());

        await rig.Tools.UndoChange(As(Me), prepared.ChangeId);

        Assert.False(await rig.Context.Routes.AnyAsync(r => r.RouteId == applied.RouteId));
        var row = await rig.Context.TrawellingInboxStatuses.AsNoTracking().SingleAsync();
        Assert.Equal((777002, TrawellingInboxState.Pending), (row.TrawellingStatusId, row.State));
    }

    [Fact]
    public async Task ACheckInOnASectionWithOtherEndsIsWarnedAbout()
    {
        // The Arnhem–Oberhausen check-in on the Zutphen–Winterswijk section.
        var rig = await SetUpAsync(CheckInJson("ICE 121", 95000), 777001, "6c1b8a52-1f0e-4a4e-9c34-111111111111", new DateTime(2026, 8, 1, 8, 12, 0));

        var raw = await rig.Tools.PrepareImportRoute(As(Me), OsmTestData.Relation, Train, OsmTestData.ZutphenStop, OsmTestData.WinterswijkStop,
            then_add_trip: new TripInput { TraewellingStatusId = "777001" });
        var prepared = System.Text.Json.JsonSerializer.Deserialize<PreparedChange>(raw.Content.OfType<TextContentBlock>().Single().Text, McpSetup.JsonOptions);

        Assert.Contains(prepared.Warnings, w => w.Contains("this section runs Zutphen – Winterswijk") && w.Contains("from_stop and to_stop"));
        Assert.Contains(prepared.Warnings, w => w.Contains("The check-in is on ICE 121, and the route's line number is RE 99"));
        Assert.Empty(rig.Context.McpChanges.Where(c => c.AppliedAt != null));
    }

    [Fact]
    public async Task ImportingACheckIn_TheLegBeforeAChangeOfTrainsIsNotADuplicate_ARideCheckedIntoTwiceIs()
    {
        // 10:12–11:20, then the next leg at 11:35, and the same ride checked into again at 10:40.
        var rig = await SetUpAsync(CheckInJson("ICE 121", 95000), 777001, "6c1b8a52-1f0e-4a4e-9c34-111111111111", new DateTime(2026, 8, 1, 8, 12, 0));
        rig.Context.TrawellingInboxStatuses.AddRange(
            Waiting(CheckInJson("RE 19", 30000, 777003, "33333333", "11:35", "12:10"), 777003, new DateTime(2026, 8, 1, 9, 35, 0)),
            Waiting(CheckInJson("ICE 121", 95000, 777004, "44444444", "10:40", "11:20"), 777004, new DateTime(2026, 8, 1, 8, 40, 0)));
        await rig.Context.SaveChangesAsync();

        var prepared = await rig.Tools.PrepareAddTrip(As(Me), ArnhemOberhausen, traewelling_status_id: "777001");

        var duplicate = Assert.Single(prepared.Warnings, w => w.Contains("at nearly the same time"));
        Assert.Contains("777004", duplicate);
        Assert.DoesNotContain("777003", duplicate);
    }

    private static TrawellingInboxStatus Waiting(string payload, int statusId, DateTime departureUtc) => new()
    {
        UserId = Me, TrawellingStatusId = statusId, PayloadJson = payload, State = TrawellingInboxState.Pending,
        DepartureAt = departureUtc, ReceivedAt = departureUtc, LastEventAt = departureUtc
    };

    private static string CheckInJson(string line, int metres, int id = 777001, string uuid = "111111111111", string departs = "10:12", string arrives = "11:20") => $$"""
        {
            "id": {{id}},
            "uuid": "6c1b8a52-1f0e-4a4e-9c34-{{uuid.PadLeft(12, '0')}}",
            "body": "",
            "createdAt": "2026-08-01T10:00:00+02:00",
            "checkin": {
                "category": "nationalExpress",
                "number": "{{line}}",
                "lineName": "{{line}}",
                "distance": {{metres}},
                "duration": 68,
                "operator": { "id": 1, "name": "DB Fernverkehr AG" },
                "origin": {
                    "station": { "id": 1, "name": "Arnhem Centraal", "latitude": 51.985, "longitude": 5.899 },
                    "departurePlanned": "2026-08-01T{{departs}}:00+02:00",
                    "departureReal": "2026-08-01T{{departs}}:00+02:00"
                },
                "destination": {
                    "station": { "id": 2, "name": "Oberhausen Hbf", "latitude": 51.474, "longitude": 6.852 },
                    "arrivalPlanned": "2026-08-01T{{arrives}}:00+02:00",
                    "arrivalReal": "2026-08-01T{{arrives}}:00+02:00"
                }
            }
        }
        """;
}

/// <summary>Marking a station visited without a trip, and changing the properties of trips the user has.</summary>
public class McpMarkVisitAndEditTests
{
    private static Task<PreparedChange> MarkAsync(Rig rig, int station, string level, int? trip = null, string date = null) =>
        rig.Tools.PrepareMarkVisit(As(Me), station, level, trip, date);

    private static Task<AppliedChange> ApplyAsync(Rig rig, string changeId) => rig.Tools.ApplyChange(As(Me), null, null, changeId);

    private static Task<OVDB_database.Models.StationVisit> VisitAsync(Rig rig, int station) =>
        rig.Context.StationVisits.AsNoTracking().SingleOrDefaultAsync(v => v.UserId == Me && v.StationId == station);

    [Fact]
    public async Task AStationIsMarkedFromATrip_ThroughTheVisitService_AndUndoRemovesIt()
    {
        var rig = await ChangeRig.SetUpAsync();

        var prepared = await MarkAsync(rig, 7, "got_on_off", trip: 6);
        Assert.Null(await VisitAsync(rig, 7));
        await ApplyAsync(rig, prepared.ChangeId);
        var marked = await VisitAsync(rig, 7);
        var undone = await rig.Tools.UndoChange(As(Me), prepared.ChangeId);

        Assert.Equal("Mark Oberhausen Hbf as got on or off, first on 2025-06-14.", prepared.Summary);
        Assert.Equal("new visit", prepared.Details["effect"]);
        Assert.Contains("trip 6", prepared.Details["dated_from"]);
        Assert.Equal(new DateTime(2025, 6, 14), marked.FirstEntryExitDate);
        Assert.Equal(6, marked.FirstEntryExitRouteInstanceId);
        Assert.Equal(StationVisitSource.Assistant, marked.Source);
        Assert.Contains("removed again", undone.Message);
        Assert.Null(await VisitAsync(rig, 7));
    }

    [Fact]
    public async Task MarkingRaisesALevelOrAnEarlierDate_AndUndoPutsTheOldOneBack()
    {
        var rig = await ChangeRig.SetUpAsync();

        // Dieren: a train stopped there on 2025-05-03; now the user says they got off there.
        var prepared = await MarkAsync(rig, Dieren, "got_on_off");
        await ApplyAsync(rig, prepared.ChangeId);
        var raised = await VisitAsync(rig, Dieren);
        await rig.Tools.UndoChange(As(Me), prepared.ChangeId);
        var back = await VisitAsync(rig, Dieren);

        Assert.Contains("raises the visit from stopped to got_on_off", prepared.Details["effect"]);
        Assert.Equal(new DateTime(2025, 5, 3), raised.FirstEntryExitDate);
        Assert.Null(back.FirstEntryExitDate);
        Assert.Equal(new DateTime(2025, 5, 3), back.FirstStoppedDate);
    }

    [Fact]
    public async Task MarkingNeverLowersOrMovesLater_AndSaysSoBeforeAnythingIsStored()
    {
        var rig = await ChangeRig.SetUpAsync();

        var later = await Assert.ThrowsAsync<McpException>(() => MarkAsync(rig, Arnhem, "stopped", date: "2026-01-01"));
        // Utrecht Centraal is marked but undated: without a date there is nothing to add.
        var undated = await Assert.ThrowsAsync<McpException>(() => MarkAsync(rig, 5, "got_on_off"));
        var badLevel = await Assert.ThrowsAsync<McpException>(() => MarkAsync(rig, 7, "visited"));
        var both = await Assert.ThrowsAsync<McpException>(() => MarkAsync(rig, 7, "stopped", trip: 6, date: "2025-06-14"));
        var theirs = await Assert.ThrowsAsync<McpException>(() => MarkAsync(rig, 7, "stopped", trip: 90));

        Assert.Contains("Nothing would change", later.Message);
        Assert.Contains("Nothing would change", undated.Message);
        Assert.Contains("got_on_off", badLevel.Message);
        Assert.Contains("not both", both.Message);
        Assert.Contains("not one of the user's trips", theirs.Message);
        Assert.Empty(rig.Context.McpChanges);
    }

    [Fact]
    public async Task WithoutADateItNamesATripThatCouldDateIt_AndWarnsAboutATripThatDoesNotReachTheStation()
    {
        var rig = await ChangeRig.SetUpAsync();

        var undated = await MarkAsync(rig, 7, "got_on_off");
        var wrongTrip = await MarkAsync(rig, Hengelo, "stopped", trip: 1);

        Assert.Contains(undated.Warnings, w => w.Contains("trip 6 on 2025-06-14"));
        Assert.EndsWith(", undated.", undated.Summary);
        Assert.Contains(wrongTrip.Warnings, w => w.Contains("does not start, end or pass within 300 m of Hengelo"));
    }

    [Fact]
    public async Task PropertiesAreSetOnSeveralTrips_PerTripPreview_AndUndone()
    {
        var rig = await ChangeRig.SetUpAsync();

        var prepared = await rig.Tools.PrepareEditTrips(As(Me), [4, 5, 1], [new TripPropertyInput { Key = "Materieel", Value = "LINT" }]);
        await ApplyAsync(rig, prepared.ChangeId);
        string Value(int trip) => rig.Context.RouteInstanceProperties.AsNoTracking().Single(p => p.RouteInstanceId == trip && p.Key == "Materieel").Value;
        var afterApply = (Value(1), Value(4), Value(5));
        var undone = await rig.Tools.UndoChange(As(Me), prepared.ChangeId);

        Assert.Equal("Change the properties of 3 trips: set Materieel = LINT.", prepared.Summary);
        Assert.Contains(prepared.Details.Values, line => line.StartsWith("trip 1 ") && line.Contains("Materieel: VIRM → LINT"));
        Assert.Contains(prepared.Details.Values, line => line.StartsWith("trip 4 ") && line.Contains("+Materieel: LINT"));
        Assert.Equal(("LINT", "LINT", "LINT"), afterApply);
        // The other property of trip 1 and its maps are untouched.
        Assert.True(rig.Context.RouteInstanceProperties.AsNoTracking().Single(p => p.RouteInstanceId == 1 && p.Key == "Raamplaats").Bool);
        Assert.Contains("back as they were", undone.Message);
        Assert.Equal("VIRM", Value(1));
        Assert.False(rig.Context.RouteInstanceProperties.Any(p => p.RouteInstanceId == 4 && p.Key == "Materieel"));
    }

    [Fact]
    public async Task EditsWarnAboutNewKeys_RefuseNoChange_AndUndoRefusesAfterAnAppEdit()
    {
        var rig = await ChangeRig.SetUpAsync();

        var newKey = await rig.Tools.PrepareEditTrips(As(Me), [4], [new TripPropertyInput { Key = "materieel", Value = "LINT" }]);
        var nothing = await Assert.ThrowsAsync<McpException>(() => rig.Tools.PrepareEditTrips(As(Me), [1], [new TripPropertyInput { Key = "Materieel", Value = "VIRM" }]));
        var foreign = await Assert.ThrowsAsync<McpException>(() => rig.Tools.PrepareEditTrips(As(Me), [90], null, ["Materieel"]));

        var removal = await rig.Tools.PrepareEditTrips(As(Me), [1], null, ["Raamplaats"]);
        await ApplyAsync(rig, removal.ChangeId);
        var trip = await rig.Context.RouteInstances.SingleAsync(ri => ri.RouteInstanceId == 1);
        trip.EndTime = trip.EndTime!.Value.AddMinutes(2);
        await rig.Context.SaveChangesAsync();
        var refused = await Assert.ThrowsAsync<McpException>(() => rig.Tools.UndoChange(As(Me), removal.ChangeId));

        Assert.Contains(newKey.Warnings, w => w.Contains("'materieel' is a new property key") && w.Contains("they already use 'Materieel'"));
        Assert.Contains("Nothing would change", nothing.Message);
        Assert.Contains("Not trips of this user: 90", foreign.Message);
        Assert.Equal("Change the properties of 1 trip: remove Raamplaats.", removal.Summary);
        Assert.Contains("edited after this change", refused.Message);
    }
}
